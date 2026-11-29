import { promises as fsp } from 'node:fs'
import { join } from 'node:path'
import type { AiProviderKind, AiReportMeta, CrashContext } from '@shared/ai'
import {
  buildFixedPrompt,
  hasAllReportSections,
  renderContextMarkdown
} from '@shared/ai'
import { aiReportsDir, ensureAiDirs, reportIdFor } from './config'
import { readJson, writeJson } from '../util/fsx'
import { log } from '../util/log'

export interface StoredReport extends AiReportMeta {
  dir: string
}

function reportDir(id: string): string {
  return join(aiReportsDir(), id)
}

export function latestReportFile(): string {
  return join(aiReportsDir(), 'latest.md')
}

export function latestContextFile(): string {
  return join(aiReportsDir(), 'latest.context.json')
}

/**
 * Write the collected context for one crash: `<id>/context.json` + `context.md`
 * plus easy-to-find `latest.*` copies that a local agent (or the DSH skill) can
 * pick up without parsing the report list.
 */
export async function saveCrashContext(
  ctx: CrashContext,
  bytes: number
): Promise<{ id: string; dir: string }> {
  await ensureAiDirs()
  const id = reportIdFor(new Date(ctx.createdAt), ctx.version.id || 'version')
  const dir = reportDir(id)
  await fsp.mkdir(dir, { recursive: true })
  const json = JSON.stringify(ctx, null, 2)
  await fsp.writeFile(join(dir, 'context.json'), json, 'utf8')
  await fsp.writeFile(join(dir, 'context.md'), renderContextMarkdown(ctx), 'utf8')
  await fsp.writeFile(latestContextFile(), json, 'utf8')
  log('ai', `context saved: ${id} (${Math.round(bytes / 1024)} KB)`)
  return { id, dir }
}

export interface WriteReportInput {
  id: string
  ctx: CrashContext
  provider: AiProviderKind
  text: string
  ok: boolean
  message?: string
  usage?: { inputTokens?: number; outputTokens?: number }
}

/** Header + model output + the fixed prompt, written as `report.md`. */
export function composeReportMarkdown(input: WriteReportInput): string {
  const { ctx } = input
  const loader = ctx.version.loader
    ? `${ctx.version.loader.type}${ctx.version.loader.version ? ` ${ctx.version.loader.version}` : ''}`
    : '原版'
  const complete = input.ok && hasAllReportSections(input.text)
  const lines = [
    `# CMC 崩溃分析报告`,
    '',
    '| 项 | 值 |',
    '| --- | --- |',
    `| 版本 | ${escapeCell(ctx.version.name || ctx.version.id)} |`,
    `| Minecraft | ${escapeCell(ctx.version.mcVersion)} |`,
    `| 加载器 | ${escapeCell(loader)} |`,
    `| Java | ${escapeCell(ctx.java ? `${ctx.java.version} (${ctx.java.vendor}, ${ctx.java.arch})` : '未知')} |`,
    `| 退出码 | ${ctx.exit.code === null ? 'null' : ctx.exit.code} |`,
    `| 判定 | ${ctx.exit.classified} |`,
    `| 提供方 | ${input.provider} |`,
    `| 生成时间 | ${ctx.createdAt} |`,
    `| 小节完整 | ${complete ? '是' : '否'} |`,
    '',
    '## AI 分析',
    '',
    input.ok ? input.text.trim() : `分析失败：${input.message ?? '未知错误'}`,
    '',
    complete ? '' : '> 模型输出没有完全按六个小节返回，下面附上原始输出方便人工补看。',
    '',
    input.ok ? '' : `原始错误：${input.message ?? ''}`,
    '',
    '## 固定提示词',
    '',
    '```text',
    buildFixedPrompt(ctx),
    '```',
    '',
    '## 本次上下文',
    '',
    `- context.json：\`${join(reportDir(input.id), 'context.json')}\``,
    `- context.md：\`${join(reportDir(input.id), 'context.md')}\``,
    ctx.notes.length > 0 ? `- 采集说明：${ctx.notes.join('；')}` : '- 采集说明：无',
    ''
  ]
  return lines.filter((line) => line !== undefined).join('\n')
}

function escapeCell(value: string): string {
  return value.replace(/\|/g, '\\|').replace(/\r?\n/g, ' ')
}

/** Persist the analysis and refresh `latest.md`. */
export async function writeAiReport(input: WriteReportInput): Promise<StoredReport> {
  const dir = reportDir(input.id)
  await fsp.mkdir(dir, { recursive: true })
  const markdown = composeReportMarkdown(input)
  await fsp.writeFile(join(dir, 'report.md'), markdown, 'utf8')
  await fsp.writeFile(latestReportFile(), markdown, 'utf8')

  const stored = await fsp.stat(join(dir, 'report.md')).catch(() => null)
  const meta: AiReportMeta = {
    id: input.id,
    createdAt: input.ctx.createdAt,
    versionId: input.ctx.version.id,
    versionName: input.ctx.version.name,
    provider: input.provider,
    ok: input.ok,
    bytes: stored?.size ?? Buffer.byteLength(markdown, 'utf8'),
    complete: input.ok && hasAllReportSections(input.text)
  }
  await writeJson(join(dir, 'meta.json'), { ...meta, usage: input.usage ?? null })
  log('ai', `report written: ${input.id} ok=${meta.ok} complete=${meta.complete}`)
  return { ...meta, dir }
}

export async function appendAgentLog(id: string, line: string): Promise<void> {
  const file = join(reportDir(id), 'agent.log')
  await fsp.appendFile(file, `${line}\n`, 'utf8').catch(() => undefined)
}

/** Newest first. Broken folders are ignored instead of failing the whole list. */
export async function listReports(): Promise<StoredReport[]> {
  await ensureAiDirs()
  const names = await fsp.readdir(aiReportsDir()).catch(() => [] as string[])
  const out: StoredReport[] = []
  for (const name of names) {
    if (name.startsWith('latest.')) continue
    const dir = reportDir(name)
    const stat = await fsp.stat(dir).catch(() => null)
    if (!stat?.isDirectory()) continue
    const meta = await readJson<AiReportMeta | null>(join(dir, 'meta.json'), null)
    if (meta) {
      out.push({ ...meta, dir })
      continue
    }
    // Context-only folder (crash detected, analysis never ran / disabled).
    const ctx = await readJson<CrashContext | null>(join(dir, 'context.json'), null)
    if (!ctx) continue
    out.push({
      id: name,
      createdAt: ctx.createdAt,
      versionId: ctx.version.id,
      versionName: ctx.version.name,
      provider: 'http',
      ok: false,
      bytes: stat.size,
      complete: false,
      dir
    })
  }
  return out.sort((a, b) => b.id.localeCompare(a.id))
}

export async function readReport(id: string): Promise<{ meta: StoredReport | null; markdown: string }> {
  const list = await listReports()
  const meta = list.find((report) => report.id === id) ?? null
  const markdown = await fsp.readFile(join(reportDir(id), 'report.md'), 'utf8').catch(() => '')
  return { meta, markdown }
}

export function validateReportId(id: string): boolean {
  return /^[0-9]{8}-[0-9]{6}-[A-Za-z0-9_\u4e00-\u9fa5.-]{1,60}$/.test(id)
}

export async function deleteReport(id: string): Promise<boolean> {
  if (!validateReportId(id)) return false
  await fsp.rm(reportDir(id), { recursive: true, force: true }).catch(() => undefined)
  return true
}

/** Keep the newest `keep` report folders; the rest is deleted. */
export async function pruneReports(keep: number): Promise<number> {
  const list = await listReports()
  const doomed = list.slice(Math.max(1, keep))
  for (const report of doomed) {
    await fsp.rm(report.dir, { recursive: true, force: true }).catch(() => undefined)
  }
  return doomed.length
}
