import type { AiEvent, CrashJavaInfo } from '@shared/ai'
import { loadAiConfig } from './config'
import { classifyExit, collectCrashContext } from './context'
import { analyzeStoredReport, prepareCrashReport } from './index'
import { log } from '../util/log'

/** Everything the launcher knows about the run that just ended. */
export interface GameSessionSnapshot {
  versionId: string
  instanceId: string
  gameDir: string
  startedAt: number
  java: CrashJavaInfo | null
  sawStopping: boolean
  stoppedByUser: boolean
  /** Last lines the launcher forwarded, used when the log file is unavailable. */
  tail: string[]
}

/** Never auto-analyze more than once per two minutes (a crash loop must not spam). */
const AUTO_COOLDOWN_MS = 2 * 60 * 1000
let lastAutoAt = 0

export interface ExitInfo {
  code: number | null
  error?: Error
}

/**
 * Decide whether the exit was a crash; when it was, package the context and tell
 * the renderer. Auto-analysis only runs when the player enabled it.
 */
export async function handleGameExit(
  session: GameSessionSnapshot,
  exit: ExitInfo,
  emit: (event: AiEvent) => void
): Promise<void> {
  const config = await loadAiConfig()
  const classified = classifyExit({
    code: exit.code,
    error: exit.error?.message,
    uptimeMs: Date.now() - session.startedAt,
    stoppedByUser: session.stoppedByUser,
    sawStopping: session.sawStopping
  })
  log(
    'ai',
    `exit classified as ${classified.classified} (code=${exit.code ?? 'null'}, up=${Math.round(
      classified.uptimeMs / 1000
    )}s${classified.hint ? `, ${classified.hint}` : ''})`
  )
  if (classified.classified !== 'crash') return
  if (!config.enabled) {
    log('ai', 'crash detected but AI analysis is disabled')
    return
  }

  try {
    const { ctx, bytes } = await collectCrashContext({
      versionId: session.versionId,
      gameDir: session.gameDir,
      startedAt: session.startedAt,
      exit: classified,
      java: session.java,
      config
    })
    // The in-memory tail is the freshest source: the file may still be buffered.
    if (session.tail.length > 0) {
      ctx.logs.launcherLog = session.tail.slice(-400).join('\n')
    }
    const saved = await prepareCrashReport(ctx, bytes)
    emit({
      phase: 'context-ready',
      message: classified.hint ?? '检测到游戏异常退出，已经收集好日志。',
      reportId: saved.id
    })

    if (!config.autoAnalyze) return
    if (Date.now() - lastAutoAt < AUTO_COOLDOWN_MS) {
      log('ai', 'auto analyze skipped (cooldown)')
      return
    }
    lastAutoAt = Date.now()
    await analyzeStoredReport(saved.id, emit)
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    log('ai', `context collection failed: ${message}`)
    emit({ phase: 'failed', message })
  }
}

export interface PreviewInput {
  versionId: string
  gameDir: string
  startedAt: number
  java: CrashJavaInfo | null
}

/** "预览将要发送的内容": collect now with a synthetic exit and return the JSON. */
export async function previewContext(input: PreviewInput): Promise<{
  json: string
  bytes: number
  notes: string[]
}> {
  const config = await loadAiConfig()
  const synthetic = classifyExit({
    code: null,
    uptimeMs: Date.now() - input.startedAt,
    stoppedByUser: false,
    sawStopping: false
  })
  const { ctx, bytes } = await collectCrashContext({
    versionId: input.versionId,
    gameDir: input.gameDir,
    startedAt: input.startedAt,
    exit: { ...synthetic, classified: 'crash', hint: '预览（尚未崩溃）' },
    java: input.java,
    config
  })
  return { json: JSON.stringify(ctx, null, 2), bytes, notes: ctx.notes }
}
