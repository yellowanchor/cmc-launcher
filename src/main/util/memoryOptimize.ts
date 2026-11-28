import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { freemem } from 'node:os'
import type { MemoryOptimizeResult } from '@shared/types'
import { getPaths } from '../paths'
import { ensureDir } from './fsx'
import { log } from './log'
import { runCapture } from './proc'

/**
 * "启动游戏前进行内存优化" (memory optimization before launch).
 *
 * PCL does this by calling `NtSetSystemInformation(SystemMemoryListInformation)`
 * from an elevated process, which flushes the standby list. That needs the
 * `SeProfileSingleProcessPrivilege` privilege (administrator), and Node cannot
 * call ntdll directly, so this launcher asks PowerShell to trim the working sets
 * of the processes it is allowed to touch (`EmptyWorkingSet`). It runs
 * unprivileged: it will not squeeze the standby list, but it does return memory
 * used by background apps, needs no elevation prompt, and cannot destabilise the
 * system.
 */

const SCRIPT = `param([string]$Marker)
$ErrorActionPreference = 'Stop'
Add-Type -TypeDefinition @"
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
public static class CmcMemory {
    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);
    public static int Trim() {
        int ok = 0;
        foreach (Process p in Process.GetProcesses()) {
            try {
                if (EmptyWorkingSet(p.Handle)) { ok++; }
            } catch {
                // Access denied for processes owned by other users or protected ones.
            } finally {
                try { p.Dispose(); } catch { }
            }
        }
        return ok;
    }
}
"@
$trimmed = [CmcMemory]::Trim()
Set-Content -Path $Marker -Value $trimmed -Encoding ASCII
Write-Output "trimmed=$trimmed"
`

let cachedScriptPath: string | null = null

async function scriptPath(): Promise<string> {
  if (cachedScriptPath) return cachedScriptPath
  const dir = join(getPaths().dataDir, 'tmp', 'scripts')
  await ensureDir(dir)
  const file = join(dir, 'optimize-memory.ps1')
  await writeFile(file, SCRIPT, 'utf8')
  cachedScriptPath = file
  return file
}

/** Physical memory that is free right now (MB). */
function availableMB(): number {
  return Math.round(freemem() / 1024 ** 2)
}

/**
 * Best-effort memory trim. Never throws: failures are reported in the result so
 * the caller can show a hint instead of blocking a launch.
 */
export async function optimizeSystemMemory(): Promise<MemoryOptimizeResult> {
  const before = availableMB()
  if (process.platform !== 'win32') {
    return { ok: false, beforeMB: before, afterMB: before, freedMB: 0, message: '仅支持 Windows' }
  }

  let script: string
  try {
    script = await scriptPath()
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    return { ok: false, beforeMB: before, afterMB: before, freedMB: 0, message }
  }

  const marker = join(getPaths().dataDir, 'tmp', `memory-trim-${Date.now()}.txt`)
  const scratch = join(getPaths().dataDir, 'tmp', 'proc')
  await ensureDir(scratch)
  const result = await runCapture(
    'powershell.exe',
    ['-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', script, '-Marker', marker],
    {
      timeoutMs: 60000,
      tempDir: scratch,
      // `Add-Type` compiles into %TEMP%; the launcher's token is denied there
      // ("访问被拒绝"), so point the child at our own scratch directory.
      env: { ...process.env, TEMP: scratch, TMP: scratch }
    }
  )

  const after = availableMB()
  const freed = after - before
  const failed = result.error !== undefined || result.timedOut || result.code !== 0

  if (failed) {
    const reason = result.error?.message ?? (result.timedOut ? '执行超时' : `退出码 ${result.code}`)
    // Keep the tail of PowerShell's own diagnostics: without it a bare exit code
    // is impossible to act on.
    const detail = result.text.trim().split(/\r?\n/).slice(-6).join(' | ')
    log('launch', `memory optimize failed: ${reason}${detail ? ` :: ${detail}` : ''}`)
    return {
      ok: false,
      beforeMB: before,
      afterMB: after,
      freedMB: freed,
      message: `内存优化失败：${reason}${detail ? `（${detail}）` : ''}`
    }
  }

  log('launch', `memory optimize: ${result.text.trim()} available ${before}MB -> ${after}MB`)
  return {
    ok: true,
    beforeMB: before,
    afterMB: after,
    freedMB: freed,
    message:
      freed > 0
        ? `内存优化完成，可用内存增加了约 ${freed} MB`
        : '内存优化完成，当前已接近最佳状态'
  }
}
