import { promises as fsp } from 'node:fs'
import { join } from 'node:path'
import { shell } from 'electron'
import type {
  AiConfig,
  AiConfigView,
  AiEvent,
  AiProviderKind,
  AiReportView,
  AiTestResult,
  CrashContext
} from '@shared/ai'
import { hasAllReportSections } from '@shared/ai'
import {
  aiReportsDir,
  ensureAiDirs,
  getApiKey,
  hasApiKey,
  loadAiConfig,
  maskKey,
  saveAiConfig,
  setApiKey
} from './config'
import {
  latestContextFile,
  latestReportFile,
  listReports,
  pruneReports,
  readReport,
  saveCrashContext,
  writeAiReport,
  deleteReport,
  type StoredReport
} from './reports'
import { runAnalysis, testProvider } from './providers'
import { listAgentPresets } from './providers/agent'
import { log } from '../util/log'

export type Emit = (event: AiEvent) => void

export async function aiConfigView(): Promise<AiConfigView> {
  const config = await loadAiConfig()
  const [http, anthropic, reports, presets] = await Promise.all([
    hasApiKey('http').then(async (has) => (has ? maskKey((await getApiKey('http')) ?? '') : null)),
    hasApiKey('anthropic').then(async (has) => (has ? maskKey((await getApiKey('anthropic')) ?? '') : null)),
    listReports().then((rows) => rows.length),
    listAgentPresets().catch(() => [])
  ])
  return {
    config,
    keys: { http, anthropic },
    reports,
    presets: presets.map((row) => ({
      id: row.preset.id,
      label: row.preset.label,
      available: row.available,
      command: row.preset.command,
      notes: row.preset.notes
    }))
  }
}

export interface ConfigPatch {
  config?: Partial<AiConfig>
  keys?: { http?: string; anthropic?: string; allowPlain?: boolean }
}

export async function aiSaveConfig(patch: ConfigPatch): Promise<AiConfigView> {
  if (patch.config) await saveAiConfig(patch.config)
  if (patch.keys) {
    if (typeof patch.keys.http === 'string') {
      const result = await setApiKey('http', patch.keys.http, patch.keys.allowPlain === true)
      if (!result.ok) throw new Error(result.error)
    }
    if (typeof patch.keys.anthropic === 'string') {
      const result = await setApiKey('anthropic', patch.keys.anthropic, patch.keys.allowPlain === true)
      if (!result.ok) throw new Error(result.error)
    }
  }
  return aiConfigView()
}

export async function aiTest(provider?: AiProviderKind): Promise<{ ok: boolean; message: string }> {
  const config = await loadAiConfig()
  return testProvider(config, provider)
}

/**
 * Collect a crash context, persist it next to the reports and tell the renderer
 * it is ready. Analysis itself is a separate step so the player can decide.
 */
export async function prepareCrashReport(
  ctx: CrashContext,
  bytes: number
): Promise<{ id: string; dir: string }> {
  const saved = await saveCrashContext(ctx, bytes)
  return saved
}

export interface AnalyzeOutcome {
  ok: boolean
  message?: string
  report?: StoredReport
  markdown?: string
}

/** Run the configured provider for one already-saved context folder. */
export async function analyzeStoredReport(id: string, emit: Emit): Promise<AnalyzeOutcome> {
  const config = await loadAiConfig()
  const dir = join(aiReportsDir(), id)
  const raw = await fsp.readFile(join(dir, 'context.json'), 'utf8').catch(() => null)
  if (!raw) {
    emit({ phase: 'failed', message: '找不到这次崩溃的上下文（可能已被清理）。' })
    return { ok: false, message: '找不到上下文' }
  }
  const ctx = JSON.parse(raw) as CrashContext

  emit({ phase: 'sending', message: `正在用 ${providerLabel(config.provider)} 分析…` })
  const controller = new AbortController()
  const started = Date.now()
  let streamed = ''
  try {
    const result = await runAnalysis(config, ctx, {
      signal: controller.signal,
      paths: {
        contextJson: join(dir, 'context.json'),
        contextMd: join(dir, 'context.md'),
        reportDir: dir
      },
      onChunk: (chunk) => {
        streamed += chunk
        emit({ phase: 'receiving', chunk })
      }
    })
    const text = result.text || streamed
    const report = await writeAiReport({
      id,
      ctx,
      provider: config.provider,
      text,
      ok: true,
      usage: result.usage
    })
    await pruneReports(config.keepReports)
    const elapsed = Math.round((Date.now() - started) / 1000)
    emit({
      phase: 'done',
      message: `分析完成（${elapsed}s${report.complete ? '' : '，小节不完整'}）`,
      reportId: report.id,
      reportPath: join(report.dir, 'report.md')
    })
    log('ai', `analyze ok: ${id} in ${elapsed}s`)
    return { ok: true, report, markdown: await readMarkdown(report) }
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    log('ai', `analyze failed: ${id}: ${message}`)
    // Keep the failure visible in the report folder so the player can share it.
    await fsp.writeFile(join(dir, 'analysis-error.txt'), message, 'utf8').catch(() => undefined)
    emit({ phase: 'failed', message })
    return { ok: false, message }
  }
}

async function readMarkdown(report: StoredReport): Promise<string> {
  return fsp.readFile(join(report.dir, 'report.md'), 'utf8').catch(() => '')
}

export function providerLabel(provider: AiProviderKind): string {
  if (provider === 'anthropic') return 'Anthropic'
  if (provider === 'agent') return '本地 agent'
  return '自定义接口'
}

export async function aiReportList(): Promise<StoredReport[]> {
  return listReports()
}

export async function aiReportRead(id: string): Promise<AiReportView> {
  const { meta, markdown } = await readReport(id)
  return { meta, markdown, complete: markdown ? hasAllReportSections(markdown) : false }
}

export function aiReportDelete(id: string): Promise<boolean> {
  return deleteReport(id)
}

export async function aiOpenReportsFolder(): Promise<string> {
  await ensureAiDirs()
  const dir = aiReportsDir()
  await shell.openPath(dir).catch(() => undefined)
  return dir
}

/** Paths handed to the UI so it can show exactly what would be uploaded. */
export function aiPaths(): { reports: string; latestReport: string; latestContext: string } {
  return {
    reports: aiReportsDir(),
    latestReport: latestReportFile(),
    latestContext: latestContextFile()
  }
}
