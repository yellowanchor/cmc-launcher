import { describe, expect, it, beforeEach } from 'vitest'
import {
  beginTask,
  bindTaskAbort,
  cancelTask,
  clearTasks,
  finishTask,
  listTasks,
  updateTaskProgress
} from './tasks'
import type { Progress } from '@shared/types'

function progress(overrides: Partial<Progress>): Progress {
  return {
    phase: 'modpack',
    done: 0,
    total: 0,
    bytesDone: 0,
    bytesTotal: 0,
    current: '',
    ...overrides
  }
}

describe('tasks store', () => {
  beforeEach(() => {
    clearTasks()
  })

  it('keeps network and disk throughput apart', () => {
    const id = beginTask('导入', 'install', [{ id: 'modpack', label: '解压整合包' }])

    // Network phase: 10 MB downloaded.
    updateTaskProgress(id, progress({ phase: 'modpackDownload', done: 1, total: 2, bytesDone: 10_000_000, bytesTotal: 20_000_000 }))
    // Disk phase: 500 MB written by the extractor.
    updateTaskProgress(id, progress({ phase: 'modpack', done: 10, total: 100, bytesDone: 500_000_000, bytesTotal: 1_000_000_000 }))

    const task = listTasks().find((item) => item.id === id)
    expect(task).toBeDefined()
    expect(task?.bytesDone).toBe(10_000_000)
    expect(task?.diskBytesDone).toBe(500_000_000)
    // Same tick means no elapsed time, so the rates stay at zero — what matters
    // is that the two byte series do not overwrite each other.
    expect(task?.speedBps).toBe(0)
    expect(task?.diskBps).toBe(0)
  })

  it('reports a disk rate once samples span some time', async () => {
    const id = beginTask('导入', 'install', [{ id: 'modpack', label: '解压整合包' }])
    updateTaskProgress(id, progress({ phase: 'modpack', done: 0, total: 10, bytesDone: 0, bytesTotal: 10_000_000 }))
    await new Promise((resolve) => setTimeout(resolve, 60))
    updateTaskProgress(id, progress({ phase: 'modpack', done: 5, total: 10, bytesDone: 5_000_000, bytesTotal: 10_000_000 }))

    const task = listTasks().find((item) => item.id === id)
    expect(task?.diskBps ?? 0).toBeGreaterThan(0)
    expect(task?.speedBps).toBe(0)
  })

  it('cancels a running task through its abort hook', () => {
    const id = beginTask('导入', 'install', [{ id: 'modpack', label: '解压整合包' }])
    let aborted = false
    bindTaskAbort(id, () => {
      aborted = true
    })

    cancelTask(id)

    expect(aborted).toBe(true)
    const task = listTasks().find((item) => item.id === id)
    expect(task?.status).toBe('failed')
    expect(task?.message).toBe('已取消')
  })

  it('does not cancel a finished task', () => {
    const id = beginTask('导入', 'install', [{ id: 'modpack', label: '解压整合包' }])
    let aborted = false
    bindTaskAbort(id, () => {
      aborted = true
    })
    finishTask(id, 'done')

    cancelTask(id)

    expect(aborted).toBe(false)
    expect(listTasks().find((item) => item.id === id)?.status).toBe('done')
  })
})
