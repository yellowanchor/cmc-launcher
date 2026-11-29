import type { Progress, ProgressPhase, TaskStep, TaskView } from '@shared/types'
import { log } from '../util/log'

/**
 * In-memory job registry behind the 任务管理 page.
 *
 * The main process owns the numbers (PCL2 works the same way), so the renderer
 * only renders snapshots pushed over `cmc:tasks` — closing the window or
 * switching tabs never loses a running download.
 */

export interface StepSeed {
  id: string
  label: string
}

interface Sample {
  at: number
  bytes: number
}

/** Finished jobs are dropped from the list after this long. */
const DONE_TTL_MS = 30 * 60 * 1000
const SPEED_WINDOW_MS = 4000
const MAX_SAMPLES = 40

const tasks = new Map<string, TaskView>()
const samples = new Map<string, Sample[]>()
const diskSamples = new Map<string, Sample[]>()
const aborters = new Map<string, () => void>()
let seq = 0
let listener: ((tasks: TaskView[]) => void) | null = null

export function onTasksChanged(fn: ((tasks: TaskView[]) => void) | null): void {
  listener = fn
}

function snapshot(): TaskView[] {
  const now = Date.now()
  for (const [id, task] of tasks) {
    if (task.status !== 'running' && now - task.updatedAt > DONE_TTL_MS) {
      tasks.delete(id)
      samples.delete(id)
    }
  }
  return [...tasks.values()].sort((a, b) => b.startedAt - a.startedAt)
}

function emit(): void {
  listener?.(snapshot())
}

export function listTasks(): TaskView[] {
  return snapshot()
}

export function clearTasks(): TaskView[] {
  for (const [id, task] of tasks) {
    if (task.status === 'running') continue
    tasks.delete(id)
    samples.delete(id)
  }
  emit()
  return snapshot()
}

export function beginTask(title: string, kind: TaskView['kind'], steps: StepSeed[]): string {
  seq += 1
  const id = `t${seq}`
  const now = Date.now()
  tasks.set(id, {
    id,
    title,
    kind,
    status: 'running',
    steps: steps.map((seed) => ({
      id: seed.id,
      label: seed.label,
      status: 'pending',
      done: 0,
      total: 0
    })),
    bytesDone: 0,
    bytesTotal: 0,
    speedBps: 0,
    diskBps: 0,
    remaining: 0,
    startedAt: now,
    updatedAt: now
  })
  samples.set(id, [])
  diskSamples.set(id, [])
  log('task', `begin ${title}`)
  emit()
  return id
}

/** Let a task be cancelled from the UI (`取消` in 任务管理). */
export function bindTaskAbort(taskId: string, abort: () => void): void {
  aborters.set(taskId, abort)
}

export function cancelTask(taskId: string): TaskView[] {
  const task = tasks.get(taskId)
  if (!task || task.status !== 'running') return snapshot()
  log('task', `cancel ${task.title}`)
  const abort = aborters.get(taskId)
  aborters.delete(taskId)
  abort?.()
  finishTask(taskId, 'failed', '已取消')
  return snapshot()
}

function stepOf(task: TaskView, id: string): TaskStep | undefined {
  return task.steps.find((step) => step.id === id)
}

export function markStep(taskId: string, stepId: string, status: TaskStep['status']): void {
  const task = tasks.get(taskId)
  if (!task) return
  const target = stepOf(task, stepId)
  if (!target || target.status === status) return
  target.status = status
  // Starting a step means every earlier pending step is done by definition.
  if (status === 'running' || status === 'done') {
    for (const step of task.steps) {
      if (step === target) break
      if (step.status === 'pending') step.status = 'done'
    }
  }
  task.updatedAt = Date.now()
  emit()
}

const PHASE_STEP: Partial<Record<ProgressPhase, string>> = {
  prepare: 'prepare',
  manifest: 'manifest',
  version: 'version',
  installer: 'installer',
  client: 'client',
  libraries: 'libraries',
  natives: 'natives',
  assets: 'assets',
  modpack: 'modpack',
  modpackDownload: 'modpackFiles'
}

/**
 * Apply one progress callback to the task.
 *
 * Bytes are accumulated monotonically: phases report their own totals, so the
 * overall bar would jump backwards if we simply replaced the value.
 */
export function updateTaskProgress(taskId: string, progress: Progress): void {
  const task = tasks.get(taskId)
  if (!task) return

  const stepId = PHASE_STEP[progress.phase]
  if (stepId) {
    const target = stepOf(task, stepId)
    if (target) {
      if (progress.done >= progress.total && progress.total > 0) {
        target.status = 'done'
      } else if (target.status === 'pending') {
        target.status = 'running'
        // Phases run in order, so anything still marked running before this one
        // has already finished — otherwise the header keeps naming a stale step.
        for (const step of task.steps) {
          if (step === target) break
          if (step.status === 'running') step.status = 'done'
        }
      }
      target.done = progress.done
      target.total = progress.total
    }
  }

  // Files still missing in the phase that is running right now (PCL2's 剩余文件).
  task.remaining = Math.max(0, progress.total - progress.done)

  const now = Date.now()
  // Disk-heavy phases (modpack extraction, installer patching) write far more
  // bytes than they download, so they get their own meter — otherwise the
  // 下载速度 card shows 5 KB/s while 1.5 GB is being written to disk.
  const diskPhase = progress.phase === 'modpack'
  const list = (diskPhase ? diskSamples.get(taskId) : samples.get(taskId)) ?? []
  const bytes = diskPhase
    ? Math.max(task.diskBytesDone ?? 0, progress.bytesDone)
    : Math.max(task.bytesDone, progress.bytesDone)
  if (bytes > (diskPhase ? (task.diskBytesDone ?? 0) : task.bytesDone) || list.length === 0) {
    list.push({ at: now, bytes })
    if (list.length > MAX_SAMPLES) list.splice(0, list.length - MAX_SAMPLES)
    if (diskPhase) diskSamples.set(taskId, list)
    else samples.set(taskId, list)
  }

  const oldest = list.find((sample) => now - sample.at <= SPEED_WINDOW_MS)
  const latest = list[list.length - 1]
  const bps = oldest && latest && latest.at > oldest.at ? Math.max(0, ((latest.bytes - oldest.bytes) * 1000) / (latest.at - oldest.at)) : 0
  if (diskPhase) {
    task.diskBps = bps
    task.diskBytesDone = bytes
    // A finished extraction leaves the disk idle again.
    if (progress.done >= progress.total && progress.total > 0) task.diskBps = 0
  } else if (bps > 0) {
    task.speedBps = bps
  }

  if (!diskPhase) task.bytesDone = bytes
  task.bytesTotal = Math.max(task.bytesTotal, progress.bytesTotal)
  task.updatedAt = now
  emit()
}

export function finishTask(taskId: string, status: 'done' | 'failed', message?: string): void {
  const task = tasks.get(taskId)
  if (!task) return
  task.status = status
  task.message = message
  task.remaining = 0
  task.speedBps = 0
  task.diskBps = 0
  aborters.delete(taskId)
  task.updatedAt = Date.now()
  if (status === 'done') {
    for (const step of task.steps) if (step.status !== 'failed') step.status = 'done'
  } else {
    for (const step of task.steps) if (step.status === 'running') step.status = 'failed'
  }
  log('task', `${status} ${task.title}${message ? `: ${message}` : ''}`)
  emit()
}

export function hasRunningTask(): boolean {
  return [...tasks.values()].some((task) => task.status === 'running')
}
