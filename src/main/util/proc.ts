import { spawn } from 'node:child_process'
import { closeSync, mkdirSync, openSync, readFileSync, unlinkSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'

export interface CaptureResult {
  code: number | null
  timedOut: boolean
  text: string
  error?: Error
}

let counter = 0

/**
 * Run a process and capture its combined output **through a file** instead of a
 * pipe.
 *
 * Piped stdio requires named pipes, which some hardening tools and sandboxed
 * environments deny outright (`spawn EPERM`); redirecting stdout/stderr to a
 * temp file and reading it afterwards works everywhere. Used for short-lived
 * probes such as `java -XshowSettings:properties -version`.
 */
export function runCapture(
  exe: string,
  args: string[],
  options: { timeoutMs?: number; cwd?: string; env?: NodeJS.ProcessEnv; tempDir?: string } = {}
): Promise<CaptureResult> {
  const timeoutMs = options.timeoutMs ?? 8000
  // Callers pass an app-owned directory: with an activated Electron sandbox the
  // process token can be denied writes under %TEMP% (`EPERM ... open`).
  const dir = options.tempDir ?? join(tmpdir(), 'cmc-proc')
  mkdirSync(dir, { recursive: true })
  const out = join(dir, `capture-${process.pid}-${Date.now()}-${counter++}.log`)

  return new Promise<CaptureResult>((resolve) => {
    let settled = false
    let fd: number | null = null
    let child: ReturnType<typeof spawn>
    let timer: NodeJS.Timeout | null = null

    const finish = (code: number | null, timedOut: boolean, error?: Error): void => {
      if (settled) return
      settled = true
      if (timer) clearTimeout(timer)
      let text = ''
      try {
        text = readFileSync(out, 'utf8')
      } catch {
        /* no output */
      }
      try {
        unlinkSync(out)
      } catch {
        /* best effort */
      }
      resolve({ code, timedOut, text, error })
    }

    try {
      fd = openSync(out, 'a')
      child = spawn(exe, args, {
        cwd: options.cwd,
        env: options.env ?? process.env,
        stdio: ['ignore', fd, fd],
        windowsHide: true
      })
    } catch (error) {
      if (fd !== null) closeSync(fd)
      finish(null, false, error instanceof Error ? error : new Error(String(error)))
      return
    } finally {
      if (fd !== null) {
        try {
          closeSync(fd)
        } catch {
          /* already closed */
        }
      }
    }

    timer = setTimeout(() => {
      try {
        child.kill()
      } catch {
        /* already gone */
      }
      finish(null, true)
    }, timeoutMs)

    child.on('error', (error) => finish(null, false, error))
    child.on('exit', (code) => finish(code, false))
  })
}
