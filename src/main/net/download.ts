import { createWriteStream } from 'node:fs'
import { promises as fsp } from 'node:fs'
import { dirname } from 'node:path'
import { Readable, Transform } from 'node:stream'
import { pipeline } from 'node:stream/promises'
import { ensureDir, fileSize, removeIfExists, sha1File, sleep } from '../util/fsx'

export interface DownloadTask {
  /** Ordered candidate URLs; the next one is used when a candidate fails. */
  urls: string[]
  dest: string
  sha1?: string
  size?: number
  /** Human readable label used in progress reporting. */
  label: string
}

/**
 * Global speed cap in bytes per second (0 = unlimited), fed by 设置 → 下载.
 * Kept module-level because every call site would otherwise have to thread it.
 */
let speedLimitBps = 0

export function setDownloadSpeedLimit(kbPerSecond: number): void {
  speedLimitBps = Math.max(0, Math.round(kbPerSecond)) * 1024
}

/** Token-bucket-ish limiter: delays each chunk just enough to stay under the cap. */
class RateLimiter extends Transform {
  private started = Date.now()
  private bytes = 0

  override _transform(chunk: Buffer, _enc: string, done: () => void): void {
    this.bytes += chunk.length
    const elapsed = Date.now() - this.started
    const targetMs = (this.bytes / speedLimitBps) * 1000
    const wait = targetMs - elapsed
    const flush = (): void => {
      this.push(chunk)
      done()
    }
    if (wait <= 0) flush()
    else setTimeout(flush, wait)
  }
}

export interface DownloadOptions {
  concurrency?: number
  timeoutMs?: number
  retries?: number
  onProgress?: (done: number, total: number, bytesDone: number, bytesTotal: number, label: string) => void
  signal?: AbortSignal
}

export class DownloadError extends Error {
  readonly code: 'NETWORK' | 'HASH_MISMATCH'
  constructor(code: 'NETWORK' | 'HASH_MISMATCH', message: string) {
    super(message)
    this.code = code
  }
}

async function fetchWithTimeout(url: string, init: RequestInit, timeoutMs: number): Promise<Response> {
  const controller = new AbortController()
  const timer = setTimeout(() => controller.abort(), timeoutMs)
  try {
    return await fetch(url, { ...init, signal: controller.signal })
  } finally {
    clearTimeout(timer)
  }
}

/**
 * Download a single file with resume support.
 * A `<dest>.part` file holds partial bytes; an existing one is continued with a Range request.
 */
export async function downloadOne(
  task: DownloadTask,
  opts: Required<Pick<DownloadOptions, 'timeoutMs' | 'retries'>> & { onBytes?: (n: number) => void }
): Promise<void> {
  const part = `${task.dest}.part`
  await ensureDir(dirname(task.dest))

  // Already complete? verify by size/sha1 and skip.
  if (task.sha1) {
    const existing = await fileSize(task.dest)
    if (existing > 0 && (!task.size || existing === task.size) && (await sha1File(task.dest)) === task.sha1) {
      return
    }
  }

  let lastError: Error | null = null
  for (let attempt = 0; attempt < opts.retries; attempt++) {
    const url = task.urls[Math.min(attempt, task.urls.length - 1)]
    try {
      const start = await fileSize(part)
      const headers: Record<string, string> = { 'user-agent': 'CMC-Launcher/0.1' }
      if (start > 0) headers.range = `bytes=${start}-`
      const res = await fetchWithTimeout(url, { headers }, opts.timeoutMs)
      if (!res.ok && res.status !== 206) {
        throw new DownloadError('NETWORK', `HTTP ${res.status} for ${url}`)
      }
      if (start > 0 && res.status !== 206) {
        // Server ignored the range request; restart from zero.
        await removeIfExists(part)
      }
      const body = Readable.fromWeb(res.body as never)
      let written = res.status === 206 ? start : 0
      body.on('data', (chunk: Buffer) => {
        written += chunk.length
        opts.onBytes?.(chunk.length)
      })
      // Always append: a resumed (206) response carries only the tail of the
      // file, so the new bytes must land after what is already on disk. When we
      // restart from zero the part file was just removed above.
      const sink = createWriteStream(part, { flags: 'a' })
      if (speedLimitBps > 0) await pipeline(body, new RateLimiter(), sink)
      else await pipeline(body, sink)

      const total = await fileSize(part)
      if (task.size && total !== task.size) {
        throw new DownloadError('NETWORK', `size mismatch for ${task.label}: got ${total}, want ${task.size}`)
      }
      if (task.sha1) {
        const got = await sha1File(part)
        if (got !== task.sha1) {
          throw new DownloadError('HASH_MISMATCH', `sha1 mismatch for ${task.label}`)
        }
      }
      await fsp.rename(part, task.dest)
      return
    } catch (error) {
      lastError = error as Error
      // A partially written or corrupted file would make every later attempt
      // resume from bad bytes; start clean on the next try.
      const kind = error instanceof DownloadError ? error.code : 'NETWORK'
      if (kind === 'HASH_MISMATCH' || kind === 'NETWORK') await removeIfExists(part)
      await sleep(500 * Math.pow(2, attempt))
    }
  }
  throw lastError ?? new DownloadError('NETWORK', `failed to download ${task.label}`)
}

/** Run tasks with bounded concurrency; individual failures are collected, not thrown. */
export async function downloadMany(
  tasks: DownloadTask[],
  opts: DownloadOptions = {}
): Promise<{ failed: { task: DownloadTask; error: Error }[] }> {
  const concurrency = Math.max(1, opts.concurrency ?? 12)
  const timeoutMs = opts.timeoutMs ?? 20000
  const retries = opts.retries ?? 3
  const total = tasks.length
  let done = 0
  const failed: { task: DownloadTask; error: Error }[] = []
  let bytesDone = 0
  const bytesTotal = tasks.reduce((sum, t) => sum + (t.size ?? 0), 0)
  let cursor = 0

  const report = (label: string): void => {
    opts.onProgress?.(done, total, bytesDone, bytesTotal, label)
  }

  const worker = async (): Promise<void> => {
    for (;;) {
      const index = cursor++
      if (index >= tasks.length) return
      if (opts.signal?.aborted) return
      const task = tasks[index]
      report(task.label)
      try {
        await downloadOne(task, {
          timeoutMs,
          retries,
          onBytes: (n) => {
            bytesDone += n
            report(task.label)
          }
        })
      } catch (error) {
        failed.push({ task, error: error as Error })
      } finally {
        done++
        report(task.label)
      }
    }
  }

  await Promise.all(Array.from({ length: Math.min(concurrency, tasks.length || 1) }, () => worker()))
  return { failed }
}

/** Small JSON/text GET with mirror fallback. */
export async function fetchText(urls: string[], timeoutMs = 20000): Promise<string> {
  let lastError: Error | null = null
  for (const url of urls) {
    try {
      const res = await fetchWithTimeout(url, { headers: { 'user-agent': 'CMC-Launcher/0.1' } }, timeoutMs)
      if (!res.ok) throw new Error(`HTTP ${res.status} for ${url}`)
      return await res.text()
    } catch (error) {
      lastError = error as Error
    }
  }
  throw new DownloadError('NETWORK', lastError?.message ?? 'network request failed')
}

export async function fetchJson<T>(urls: string[], timeoutMs = 20000): Promise<T> {
  const text = await fetchText(urls, timeoutMs)
  return JSON.parse(text) as T
}
