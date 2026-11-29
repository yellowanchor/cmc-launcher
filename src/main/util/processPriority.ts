import { join } from 'node:path'
import type { ProcessPriority } from '@shared/types'
import { getPaths } from '../paths'
import { ensureDir } from './fsx'
import { log } from './log'
import { runCapture } from './proc'

/**
 * Windows priority class for the game process.
 *
 * PCL exposes three levels and maps them to `AboveNormal` / `Normal` /
 * `BelowNormal` (`ModLaunch.vb:2111-2123`), so the same mapping is used here to
 * keep behaviour predictable for anyone switching launchers. Node has no API for
 * this, so a short PowerShell one-liner does the job.
 */
export function priorityClassFor(priority: ProcessPriority): 'AboveNormal' | 'Normal' | 'BelowNormal' {
  if (priority === 'high') return 'AboveNormal'
  if (priority === 'low') return 'BelowNormal'
  return 'Normal'
}

/**
 * Best-effort: apply `priority` to an already-started process.
 *
 * The game must never fail to launch because of this, so every error is logged
 * and swallowed — worst case the game simply runs at normal priority.
 */
export async function applyProcessPriority(
  pid: number,
  priority: ProcessPriority
): Promise<boolean> {
  if (process.platform !== 'win32' || !Number.isFinite(pid) || pid <= 0) return false
  const scratch = join(getPaths().dataDir, 'tmp', 'proc')
  await ensureDir(scratch)
  const klass = priorityClassFor(priority)
  // `PriorityBoostEnabled` mirrors PCL; setting it also keeps foreground boosts
  // working when the window regains focus. The trailing read-back is the real
  // assertion: PowerShell exits 0 for non-terminating errors, so a silent
  // "access denied" would otherwise look like success.
  const script =
    `$ErrorActionPreference = 'Stop'; ` +
    `$p = Get-Process -Id ${pid} -ErrorAction Stop; ` +
    `$p.PriorityClass = '${klass}'; ` +
    `try { $p.PriorityBoostEnabled = $true } catch { }; ` +
    `(Get-Process -Id ${pid} -ErrorAction Stop).PriorityClass`

  const result = await runCapture(
    'powershell.exe',
    ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-Command', script],
    { timeoutMs: 8000, tempDir: scratch, env: { ...process.env, TEMP: scratch, TMP: scratch } }
  )

  const reported = result.text.trim()
  if (result.error || result.timedOut || result.code !== 0 || reported !== klass) {
    const reason = result.error?.message ?? (result.timedOut ? 'timeout' : `exit ${result.code}`)
    log(
      'launch',
      `process priority ${klass} failed: ${reason} (reported "${reported.slice(-120)}")`
    )
    return false
  }
  log('launch', `process priority = ${klass} (pid ${pid})`)
  return true
}
