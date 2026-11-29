import type { TaskStep, TaskView } from '@shared/types'
import { useMemo } from 'react'
import { IconCheck, IconCross } from './Icons'

/**
 * 任务管理 — modelled on PCL2's task page: a stats column on the left
 * (总进度 / 下载速度 / 剩余文件) and one card per job on the right with its
 * step list, so it is obvious *which* stage is still running.
 */

interface Props {
  tasks: TaskView[]
  onClear: () => void
  onCancel: (id: string) => void
  onClose: () => void
}

export function TaskCenter({ tasks, onClear, onCancel, onClose }: Props): React.JSX.Element {
  const active = tasks.filter((task) => task.status === 'running')
  const stats = useMemo(() => overall(tasks), [tasks])

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <div className="mb-3 flex items-center justify-between">
        <h2 className="text-sm font-semibold text-slate-200">任务管理</h2>
        <div className="flex items-center gap-2">
          <button
            className="rounded-lg border border-ink-600 px-2.5 py-1 text-[11px] text-slate-400 transition hover:border-ink-500 hover:text-slate-200"
            onClick={onClear}
          >
            清除已完成
          </button>
          <button
            className="rounded-lg border border-ink-600 px-2.5 py-1 text-[11px] text-slate-400 transition hover:border-ink-500 hover:text-slate-200"
            onClick={onClose}
          >
            返回
          </button>
        </div>
      </div>

      <div className="grid min-h-0 flex-1 grid-cols-[minmax(150px,0.42fr)_minmax(0,1fr)] gap-3">
        <div className="flex flex-col gap-2">
          <StatCard label="总进度" value={`${stats.percent.toFixed(2)} %`} />
          <StatCard label="任务数" value={`${active.length}`} />
          <StatCard label="下载速度" value={formatSpeed(stats.speedBps)} />
          <StatCard label="磁盘速度" value={formatSpeed(stats.diskBps)} />
          <StatCard label="剩余文件" value={`${stats.remaining}`} />
          <StatCard label="已下载" value={`${stats.filesDone} / ${stats.filesTotal} 个文件`} />
          <p className="px-1 text-[10.5px] leading-relaxed text-slate-500">
            {active.length > 0
              ? `${active.length} 个任务进行中，关闭启动器会中断下载。`
              : '当前没有运行中的任务。'}
          </p>
        </div>

        <div className="flex min-h-0 flex-col gap-3 overflow-y-auto pr-1">
          {tasks.length === 0 && (
            <div className="rounded-xl border border-ink-700 bg-ink-900 p-4 text-xs text-slate-500">
              还没有任务。去「下载」页装一个版本，这里会显示每个阶段的进度。
            </div>
          )}
          {tasks.map((task) => (
            <TaskCard key={task.id} task={task} onCancel={onCancel} />
          ))}
        </div>
      </div>
    </div>
  )
}

function StatCard({ label, value }: { label: string; value: string }): React.JSX.Element {
  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 px-3 py-2.5">
      <div className="text-[11px] text-slate-500">{label}</div>
      <div className="mt-1 truncate text-lg font-semibold text-accent">{value}</div>
    </div>
  )
}

function TaskCard({ task, onCancel }: { task: TaskView; onCancel: (id: string) => void }): React.JSX.Element {
  const percent = taskPercent(task)
  const doneSteps = task.steps.filter((step) => step.status === 'done').length
  const running = task.status === 'running'

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-3.5">
      <div className="mb-2 flex items-start justify-between gap-3">
        <div className="min-w-0">
          <div className="truncate text-sm font-semibold text-slate-100">{task.title}</div>
          <div className="mt-0.5 text-[11px] text-slate-500">
            {statusLabel(task)}
            {task.message ? ` · ${task.message}` : ''}
          </div>
        </div>
        <div className="flex shrink-0 items-start gap-2">
          <div className="text-right">
            <div className="text-base font-semibold text-accent">
              {running ? `${percent.toFixed(1)}%` : task.status === 'done' ? '完成' : '失败'}
            </div>
            <div className="text-[10.5px] text-slate-500">
              {doneSteps}/{task.steps.length} 个阶段
            </div>
          </div>
          {running && (
            <button
              className="rounded-lg border border-rose-800 bg-rose-950/40 px-2 py-1 text-[11px] text-rose-300 transition hover:border-rose-500 hover:text-rose-200"
              onClick={() => onCancel(task.id)}
              title="取消这个任务的全部操作"
            >
              取消
            </button>
          )}
        </div>
      </div>

      <div className="mb-3 h-1.5 overflow-hidden rounded-full bg-ink-800">
        <div
          className={`h-full rounded-full transition-[width] duration-300 ${
            task.status === 'failed' ? 'bg-rose-400' : task.status === 'done' ? 'bg-emerald-400' : 'bg-accent'
          }`}
          style={{ width: `${task.status === 'done' ? 100 : percent}%` }}
        />
      </div>

      <ul className="flex flex-col gap-1">
        {task.steps.map((step) => (
          <StepRow key={step.id} step={step} />
        ))}
      </ul>
    </div>
  )
}

function StepRow({ step }: { step: TaskStep }): React.JSX.Element {
  const markClass = 'h-3 w-3'
  const marks: Record<TaskStep['status'], React.JSX.Element> = {
    pending: <span className="text-slate-600">·</span>,
    running: <span className="text-accent">›</span>,
    done: <IconCheck className={markClass} />,
    failed: <IconCross className={markClass} />
  }
  const tone =
    step.status === 'done'
      ? 'text-slate-400'
      : step.status === 'running'
        ? 'text-accent'
        : step.status === 'failed'
          ? 'text-rose-300'
          : 'text-slate-600'

  return (
    <li className={`flex items-center justify-between gap-3 text-[11.5px] ${tone}`}>
      <span className="flex min-w-0 items-center gap-2">
        <span className={`inline-block w-3 text-center ${step.status === 'running' ? 'animate-pulse' : ''}`}>
          {marks[step.status]}
        </span>
        <span className="truncate">{step.label}</span>
      </span>
      <span className="shrink-0 text-[10.5px] text-slate-600">
        {step.total > 0 ? `${step.done}/${step.total}` : ''}
      </span>
    </li>
  )
}

function statusLabel(task: TaskView): string {
  if (task.status === 'done') return '已完成'
  if (task.status === 'failed') return '已失败'
  const running = task.steps.find((step) => step.status === 'running')
  return running ? `正在：${running.label}` : '准备中'
}

function overall(tasks: TaskView[]): {
  percent: number
  speedBps: number
  diskBps: number
  remaining: number
  filesDone: number
  filesTotal: number
} {
  let percent = 0
  let speedBps = 0
  let diskBps = 0
  let remaining = 0
  let filesDone = 0
  let filesTotal = 0
  let count = 0
  for (const task of tasks) {
    if (task.status !== 'running') continue
    count += 1
    percent += taskPercent(task)
    speedBps += task.speedBps
    diskBps += task.diskBps
    remaining += task.remaining
    const files = taskFiles(task)
    filesDone += files.done
    filesTotal += files.total
  }
  return {
    percent: count > 0 ? percent / count : 0,
    speedBps,
    diskBps,
    remaining,
    filesDone,
    filesTotal
  }
}

/**
 * Per-task completion, counted over *steps* rather than bytes: the asset phase
 * reports file counts while the jar phases report bytes, so a byte-only bar
 * would sit at 0% for the whole asset download.
 */
export function taskPercent(task: TaskView): number {
  if (task.status === 'done') return 100
  const steps = task.steps
  if (steps.length === 0) return 0
  const sum = steps.reduce((total, step) => total + stepFraction(step), 0)
  return Math.min(100, (sum / steps.length) * 100)
}

function stepFraction(step: TaskStep): number {
  if (step.status === 'done') return 1
  if (step.total > 0) return Math.min(1, step.done / step.total)
  return step.status === 'running' ? 0.5 : 0
}

/** Aggregated file counters across every step (PCL2's 剩余文件 / 已下载). */
export function taskFiles(task: TaskView): { done: number; total: number } {
  let done = 0
  let total = 0
  for (const step of task.steps) {
    done += step.done
    total += Math.max(step.total, step.done)
  }
  return { done, total }
}

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B'
  const units = ['B', 'KB', 'MB', 'GB']
  let value = bytes
  let unit = 0
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024
    unit += 1
  }
  return `${value.toFixed(value >= 100 || unit === 0 ? 0 : 1)} ${units[unit]}`
}

export function formatSpeed(bytesPerSecond: number): string {
  if (!Number.isFinite(bytesPerSecond) || bytesPerSecond <= 0) return '0 B/s'
  return `${formatBytes(bytesPerSecond)}/s`
}
