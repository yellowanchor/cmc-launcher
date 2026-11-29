import { promises as fsp } from 'node:fs'
import { join } from 'node:path'
import { cpus, totalmem, arch as osArch, release as osRelease, type as osType } from 'node:os'
import type { AiConfig, CrashContext, CrashExit, CrashJavaInfo } from '@shared/ai'
import { contextBytes, truncateLines } from '@shared/ai'
import { crashHint } from '../core/launch'
import { electronApp } from '../electron'
import { readVersionDetail } from '../store/versionDetail'
import { getPaths } from '../paths'
import { exists } from '../util/fsx'
import { log } from '../util/log'

/**
 * `electron.app` only exists inside the Electron runtime; the AI smoke and unit
 * tests import this module from plain Node, so fall back to a placeholder.
 */
function launcherVersion(): string {
  try {
    return electronApp()?.getVersion() ?? '0.0.0'
  } catch {
    return '0.0.0'
  }
}

/** What the launcher knows at exit time. */
export interface CrashExitInput {
  code: number | null
  error?: string
  uptimeMs: number
  /** The player clicked 结束游戏, or the launcher itself is shutting down. */
  stoppedByUser: boolean
  /** The game printed `Stopping!` / `Stopping server`. */
  sawStopping: boolean
}

export interface CrashCollectInput {
  versionId: string
  gameDir: string
  startedAt: number
  exit: CrashExit
  java: CrashJavaInfo | null
  config: AiConfig
}

/** Per-section line budgets before the overall KB cap is applied. */
const LINE_BUDGET = {
  launcherLog: 400,
  gameStdout: 600,
  gameStderr: 200,
  latestLog: 400
} as const

const CRASH_REPORT_BYTES = 32 * 1024
/** Never read more than this from the tail of a log file (latest.log can be huge). */
const TAIL_READ_BYTES = 512 * 1024

/**
 * A crash is anything the player did not ask for:
 * - the child failed to start at all (`error`),
 * - a non-zero exit code,
 * - a zero exit that never reached the shutdown log and died within 15s
 *   (that is the classic "window flashes and closes").
 */
export function classifyExit(input: CrashExitInput): CrashExit {
  const base = {
    code: input.code,
    error: input.error,
    uptimeMs: Math.max(0, Math.round(input.uptimeMs)),
    stoppedByUser: input.stoppedByUser,
    sawStopping: input.sawStopping
  }
  if (input.stoppedByUser) return { ...base, classified: 'graceful' }
  if (input.error) {
    return { ...base, classified: 'crash', hint: '游戏进程没能启动，先看下面的启动器日志。' }
  }
  if (input.code !== null && input.code !== 0) {
    return { ...base, classified: 'crash', hint: undefined }
  }
  if (input.code === 0 && !input.sawStopping && input.uptimeMs < 15000) {
    return {
      ...base,
      classified: 'crash',
      hint: '游戏启动后很快退出，且没有打印正常的关闭日志，通常是 Java / 参数 / 模组问题。'
    }
  }
  return { ...base, classified: 'graceful' }
}

/** Read at most the tail of a file, then keep the last `maxLines` lines. */
async function readTail(file: string, maxLines: number): Promise<string> {
  try {
    const stat = await fsp.stat(file)
    if (!stat.isFile() || stat.size === 0) return ''
    const start = Math.max(0, stat.size - TAIL_READ_BYTES)
    const handle = await fsp.open(file, 'r')
    try {
      const length = stat.size - start
      const buffer = Buffer.alloc(length)
      await handle.read(buffer, 0, length, start)
      const text = buffer.toString('utf8')
      // Reading from the middle of a multi-byte character only affects the very
      // first line, which is dropped by the line cap anyway.
      return truncateLines(text, maxLines).text
    } finally {
      await handle.close()
    }
  } catch {
    return ''
  }
}

/** Newest `crash-reports/crash-*.txt` created after the launch started. */
async function latestCrashReport(gameDir: string, since: number): Promise<{ path: string; text: string } | null> {
  const dir = join(gameDir, 'crash-reports')
  if (!exists(dir)) return null
  let best: { path: string; mtime: number } | null = null
  const names = await fsp.readdir(dir).catch(() => [] as string[])
  for (const name of names) {
    if (!/^crash-.*\.txt$/i.test(name)) continue
    const file = join(dir, name)
    try {
      const stat = await fsp.stat(file)
      // `since - 2000` tolerates clock skew between writing the report and the
      // launcher recording the launch time.
      if (stat.mtimeMs < since - 2000) continue
      if (!best || stat.mtimeMs > best.mtime) best = { path: file, mtime: stat.mtimeMs }
    } catch {
      // A report being written right now is retried on the next crash.
    }
  }
  if (!best) return null
  try {
    const handle = await fsp.open(best.path, 'r')
    try {
      const buffer = Buffer.alloc(CRASH_REPORT_BYTES)
      const { bytesRead } = await handle.read(buffer, 0, CRASH_REPORT_BYTES, 0)
      return { path: best.path, text: buffer.subarray(0, bytesRead).toString('utf8') }
    } finally {
      await handle.close()
    }
  } catch {
    return null
  }
}

/** What the player configured for this version — useful for both humans and models. */
function versionSettingsText(detail: Awaited<ReturnType<typeof readVersionDetail>>): string {
  if (!detail) return ''
  const lines = [
    `id: ${detail.id}`,
    `name: ${detail.name}`,
    `minecraft: ${detail.mcVersion}`,
    `loader: ${detail.loader ? `${detail.loader.type} ${detail.loader.version ?? ''}`.trim() : 'vanilla'}`,
    `requiredJavaMajor: ${detail.requiredJavaMajor ?? 'unknown'}`,
    `memoryMB: ${detail.memoryMB}${detail.memoryFollowsGlobal ? '（跟随全局）' : '（版本单独指定）'}`,
    `window: ${detail.window.mode} ${detail.window.width}x${detail.window.height}`,
    `isolation: ${detail.isolation}`,
    `jvmArgs: ${detail.jvmArgs.length > 0 ? detail.jvmArgs.join(' ') : '(none)'}`,
    `versionDir: ${detail.versionDir}`,
    `gameDir: ${detail.gameDir}`
  ]
  return lines.join('\n')
}

function modsText(detail: Awaited<ReturnType<typeof readVersionDetail>>): string {
  if (!detail || detail.mods.length === 0) return '（没有 Mod）'
  return detail.mods
    .map((mod) => `${mod.enabled ? '[启用]' : '[停用]'} ${mod.name} (${Math.round(mod.size / 1024)} KB)`)
    .join('\n')
}

/** Strip secrets and machine-specific paths before anything leaves the launcher. */
export function redactContext(text: string): string {
  const home = process.env['USERPROFILE'] ?? process.env['HOME'] ?? ''
  let out = text
  // CLI / JVM style tokens.
  out = out.replace(/(--accessToken\s+)\S+/g, '$1<redacted>')
  out = out.replace(/(--uuid\s+)\S+/g, '$1<redacted>')
  // JSON style (accounts.json is never included, but logs sometimes echo it).
  out = out.replace(/("?accessToken"?\s*[:=]\s*")[^"]+(")/g, '$1<redacted>$2')
  out = out.replace(/("?refreshToken"?\s*[:=]\s*")[^"]+(")/g, '$1<redacted>$2')
  // Any UUID left in logs (offline player ids, session ids).
  out = out.replace(/\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b/gi, '<uuid>')
  if (home) {
    const escaped = home.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')
    out = out.replace(new RegExp(escaped, 'gi'), '%USERPROFILE%')
  }
  out = out.replace(/[A-Za-z]:\\Users\\[^\\\s"']+/g, '%USERPROFILE%')
  return out
}

/** Drop the oldest 25% of a section until it fits. */
function shrink(text: string): string {
  const lines = text.split(/\r?\n/)
  if (lines.length <= 8) return text
  const keep = Math.max(8, Math.floor(lines.length * 0.75))
  return `…（已省略 ${lines.length - keep} 行）\n${lines.slice(lines.length - keep).join('\n')}`
}

/**
 * Assemble the package: version settings, Java, system info and the tail of
 * every log the player allows. Sections are individually capped, then the whole
 * record is squeezed to `config.maxTotalKB`.
 */
export async function collectCrashContext(
  input: CrashCollectInput
): Promise<{ ctx: CrashContext; bytes: number }> {
  const started = new Date(input.startedAt)
  const paths = getPaths()
  const include = input.config.include
  const detail = await readVersionDetail(input.versionId)
  const notes: string[] = []
  const sources: Record<string, string> = {}

  const detected = await latestCrashReport(input.gameDir, input.startedAt)
  const day = new Date()
  const stamp = [
    day.getFullYear(),
    String(day.getMonth() + 1).padStart(2, '0'),
    String(day.getDate()).padStart(2, '0')
  ].join('')
  const launcherLogFile = join(paths.logsDir, `cmc-${stamp}.log`)

  const logs = {
    launcherLog: include.launcherLog ? await readTail(launcherLogFile, LINE_BUDGET.launcherLog) : '',
    gameStdout: include.gameStdout
      ? await readTail(join(input.gameDir, 'logs', 'game-stdout.log'), LINE_BUDGET.gameStdout)
      : '',
    gameStderr: include.gameStderr
      ? await readTail(join(input.gameDir, 'logs', 'game-stderr.log'), LINE_BUDGET.gameStderr)
      : '',
    latestLog: include.latestLog
      ? await readTail(join(input.gameDir, 'logs', 'latest.log'), LINE_BUDGET.latestLog)
      : '',
    crashReport: include.crashReport && detected ? detected.text : ''
  }

  sources['launcherLog'] = launcherLogFile
  sources['gameStdout'] = join(input.gameDir, 'logs', 'game-stdout.log')
  sources['gameStderr'] = join(input.gameDir, 'logs', 'game-stderr.log')
  sources['latestLog'] = join(input.gameDir, 'logs', 'latest.log')
  if (detected) sources['crashReport'] = detected.path
  if (include.versionInfo) sources['versionSettings'] = detail ? versionSettingsText(detail) : ''
  if (include.mods) sources['mods'] = modsText(detail)

  const exit = classifyExit(input.exit)
  if (exit.classified === 'crash' && !exit.hint) {
    const fromLogs = crashHint(`${logs.gameStderr}\n${logs.gameStdout}`)
    if (fromLogs) exit.hint = fromLogs
  }

  if (include.latestLog && !logs.latestLog) notes.push('没有找到 logs/latest.log。')
  if (include.crashReport && !detected) notes.push('这次退出没有生成 crash-report。')
  if (!include.gameStdout) notes.push('按设置未收集游戏标准输出。')

  const ctx: CrashContext = {
    createdAt: started.toISOString(),
    system: include.systemInfo
      ? {
          launcherVersion: launcherVersion(),
          electron: process.versions.electron ?? '',
          node: process.versions.node ?? '',
          os: `${osType()} ${osRelease()} (${cpus().length} cores)`,
          arch: osArch(),
          totalMemMB: Math.round(totalmem() / 1024 / 1024)
        }
      : {
          launcherVersion: launcherVersion(),
          electron: '',
          node: '',
          os: '',
          arch: '',
          totalMemMB: 0
        },
    version: {
      id: input.versionId,
      name: detail?.name ?? input.versionId,
      mcVersion: detail?.mcVersion ?? '',
      loader: detail?.loader ?? null,
      requiredJavaMajor: detail?.requiredJavaMajor ?? null,
      memoryMB: detail?.memoryMB ?? 0,
      windowMode: detail?.window.mode ?? 'unknown',
      isolation: detail?.isolation ?? false,
      jvmArgs: detail?.jvmArgs ?? []
    },
    java: input.java
      ? {
          path: input.java.path,
          version: input.java.version,
          vendor: input.java.vendor,
          arch: input.java.arch
        }
      : null,
    exit,
    logs,
    sources,
    notes
  }

  // Redact everything user-visible at once: the model must never receive tokens.
  ctx.logs.launcherLog = redactContext(ctx.logs.launcherLog)
  ctx.logs.gameStdout = redactContext(ctx.logs.gameStdout)
  ctx.logs.gameStderr = redactContext(ctx.logs.gameStderr)
  ctx.logs.latestLog = redactContext(ctx.logs.latestLog)
  ctx.logs.crashReport = redactContext(ctx.logs.crashReport)
  for (const key of Object.keys(ctx.sources)) {
    ctx.sources[key] = redactContext(ctx.sources[key])
  }

  const budget = Math.max(8, input.config.maxTotalKB) * 1024
  const order: (keyof CrashContext['logs'])[] = [
    'gameStderr',
    'latestLog',
    'gameStdout',
    'launcherLog',
    'crashReport'
  ]
  let guard = 0
  while (contextBytes(ctx) > budget && guard < 80) {
    const key = order[guard % order.length]
    const before = ctx.logs[key]
    ctx.logs[key] = shrink(before)
    if (ctx.logs[key] === before) {
      // That section cannot shrink further; try the next one.
      const next = order.find((k) => ctx.logs[k].length > 200)
      if (!next) break
      ctx.logs[next] = shrink(ctx.logs[next])
    }
    if (guard === order.length - 1) {
      ctx.notes.push(`上下文超过 ${input.config.maxTotalKB} KB，已裁剪日志。`)
    }
    guard += 1
  }

  const bytes = contextBytes(ctx)
  log('ai', `context collected: ${Math.round(bytes / 1024)} KB, exit=${exit.classified}`)
  return { ctx, bytes }
}
