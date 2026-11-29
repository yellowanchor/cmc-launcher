import { join } from 'node:path'
import type { BrowserWindow } from 'electron'
import { getPaths } from '../paths'
import { log } from './log'
import { runCapture } from './proc'

/**
 * Windows 11 paints a 1px light border around every window that still carries
 * WS_THICKFRAME (which a frameless, edge-resizable window needs). There is no
 * Electron API for that colour, so the DWM attribute is set through a
 * throw-away PowerShell P/Invoke and painted with the page background.
 *
 * Best effort only — if the call is refused the launcher keeps the default
 * light line but everything else (resizing, dragging) still works.
 */
const DWMWA_BORDER_COLOR = 34
/**
 * The documented "no border" value (0xFFFFFFFE) does not remove the line on
 * Windows 11 build 26300 — the window keeps a near-white 1px frame — so the
 * border is painted with the page background instead, where it is invisible.
 * COLORREF is 0x00BBGGRR: #070b10 (--color-ink-950) → B=0x10, G=0x0b, R=0x07.
 */
const BORDER_BACKGROUND = 0x00100b07
/** Fallback for builds that refuse a custom colour but accept "none". */
const BORDER_NONE = -2

function encodedScript(hwnd: bigint, value: number): string {
  const script = [
    "$ErrorActionPreference = 'Stop'",
    "$ProgressPreference = 'SilentlyContinue'",
    'try {',
    "  Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class CmcDwm { [DllImport(\"dwmapi.dll\")] public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size); }'",
    `  $h = [IntPtr]::new(${hwnd.toString()})`,
    `  $v = ${value}`,
    `  $hr = [CmcDwm]::DwmSetWindowAttribute($h, ${DWMWA_BORDER_COLOR}, [ref]$v, 4)`,
    "  if ($hr -ne 0) { Write-Output ('fail:' + $hr) } else { Write-Output 'ok' }",
    '} catch {',
    "  Write-Output ('error:' + $_.Exception.Message)",
    '}'
  ].join('\n')
  return Buffer.from(script, 'utf16le').toString('base64')
}

function powershellPath(): string {
  const systemRoot = process.env['SystemRoot'] ?? 'C:\\Windows'
  return join(systemRoot, 'System32', 'WindowsPowerShell', 'v1.0', 'powershell.exe')
}

async function setBorder(win: BrowserWindow, value: number): Promise<string> {
  const raw = win.getNativeWindowHandle()
  const hwnd = raw.length >= 8 ? raw.readBigUInt64LE(0) : BigInt(raw.readUInt32LE(0))
  // `Add-Type` compiles C# through a temp file and this launcher runs under a
  // restricted token where %TEMP% is denied — point the child at our own dir.
  const tempDir = join(getPaths().dataDir, 'tmp', 'proc')
  const result = await runCapture(
    powershellPath(),
    ['-NoProfile', '-NonInteractive', '-WindowStyle', 'Hidden', '-EncodedCommand', encodedScript(hwnd, value)],
    { timeoutMs: 8000, tempDir, env: { ...process.env, TEMP: tempDir, TMP: tempDir } }
  )
  return result.text.trim()
}

export function tintWindowsBorder(win: BrowserWindow): void {
  if (process.platform !== 'win32') return
  // stderr is merged into the capture file and PowerShell may prepend CLIXML
  // progress records, so look for the marker line instead of the whole string.
  const succeeded = (text: string): boolean => /^ok$/m.test(text)
  void (async () => {
    try {
      const first = await setBorder(win, BORDER_BACKGROUND)
      if (succeeded(first)) return
      // Windows 10 builds refuse DWMWA_BORDER_COLOR entirely, so this rarely
      // helps there — but it is the only other value worth trying.
      const second = await setBorder(win, BORDER_NONE)
      if (!succeeded(second)) {
        log('system', `窗口边框着色失败（无影响）：${first || second || 'no output'}`)
      }
    } catch (error) {
      log('system', `窗口边框着色异常（无影响）：${String(error)}`)
    }
  })()
}
