import { useCallback, useEffect, useMemo, useState } from 'react'
import type { AiReportView } from '@shared/ai'
import { REPORT_SECTIONS } from '@shared/ai'
import * as cmc from '../lib/api'
import { ConfirmDialog } from './ConfirmDialog'

interface Props {
  reportId: string
  onClose: () => void
  onError: (message: string | null) => void
  /** Fired after analysis finishes so the caller can refresh counters. */
  onChanged?: () => void
  /** Streaming text produced while the analysis runs. */
  streaming?: string
  running?: boolean
}

interface Section {
  title: string
  body: string
}

const SECTION_RE =
  /^#{1,4}\s*(?:[一二三四五六七八九十]+[、.．]\s*)?(结论|直接原因|证据|修复步骤|还需要的信息|本次上下文清单)\s*$/gm

/** Pull the model output out of the saved report and split it by section. */
export function splitReportSections(markdown: string): Section[] {
  const start = markdown.indexOf('## AI 分析')
  const end = markdown.indexOf('## 固定提示词')
  const ai = start >= 0 ? markdown.slice(start + '## AI 分析'.length, end > start ? end : undefined) : markdown
  const sections: Section[] = []
  const matches = [...ai.matchAll(SECTION_RE)]
  if (matches.length === 0) return ai.trim() ? [{ title: 'AI 输出', body: ai.trim() }] : []
  for (let index = 0; index < matches.length; index += 1) {
    const match = matches[index]
    const from = (match.index ?? 0) + match[0].length
    const to = index + 1 < matches.length ? matches[index + 1].index ?? ai.length : ai.length
    sections.push({ title: match[1], body: ai.slice(from, to).trim() })
  }
  return sections
}

export function AiReportDialog({
  reportId,
  onClose,
  onError,
  onChanged,
  streaming,
  running
}: Props): React.JSX.Element {
  const [view, setView] = useState<AiReportView | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [copied, setCopied] = useState(false)
  const [confirmDelete, setConfirmDelete] = useState(false)

  const load = useCallback(async () => {
    try {
      setView(await cmc.ai.report(reportId))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }, [onError, reportId])

  useEffect(() => {
    void load()
  }, [load, running])

  const sections = useMemo(() => (view?.markdown ? splitReportSections(view.markdown) : []), [view?.markdown])
  const missing = useMemo(
    () => REPORT_SECTIONS.filter((title) => !sections.some((section) => section.title === title)),
    [sections]
  )
  const liveSections = useMemo(() => (streaming ? splitReportSections(streaming) : []), [streaming])

  const reanalyze = useCallback(async () => {
    setBusy('analyze')
    try {
      const result = await cmc.ai.analyze(reportId)
      if (!result.ok) onError(result.message ?? '分析失败')
      await load()
      onChanged?.()
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(null)
    }
  }, [load, onChanged, onError, reportId])

  const copy = useCallback(() => {
    const text = view?.markdown ?? streaming ?? ''
    void navigator.clipboard.writeText(text).then(() => {
      setCopied(true)
      setTimeout(() => setCopied(false), 1500)
    })
  }, [streaming, view?.markdown])

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-6">
      <div className="flex h-full w-full max-w-4xl flex-col overflow-hidden rounded-xl border border-ink-700 bg-ink-900">
        <div className="flex items-start justify-between gap-3 border-b border-ink-800 px-4 py-3">
          <div>
            <h3 className="text-sm font-semibold text-ink-100">崩溃分析报告</h3>
            <p className="text-xs text-ink-400">
              {view?.meta ? `${view.meta.versionName || view.meta.versionId} · ${formatTime(view.meta.createdAt)} · ${view.meta.provider}` : '加载中…'}
              {view?.meta && !view.meta.complete ? ' · 小节不完整' : ''}
            </p>
          </div>
          <div className="flex flex-wrap gap-2">
            <button type="button" className="btn" onClick={copy}>
              {copied ? '已复制' : '复制报告'}
            </button>
            <button
              type="button"
              className="btn"
              disabled={busy === 'analyze' || running}
              onClick={() => void reanalyze()}
            >
              {busy === 'analyze' || running ? '分析中…' : '重新分析'}
            </button>
            <button
              type="button"
              className="btn"
              onClick={() => {
                void cmc.ai.openReports().catch((error: unknown) =>
                  onError(error instanceof Error ? error.message : String(error))
                )
              }}
            >
              打开文件夹
            </button>
            <button type="button" className="btn" onClick={() => setConfirmDelete(true)}>
              删除
            </button>
            <button type="button" className="btn" onClick={onClose}>
              关闭
            </button>
          </div>
        </div>

        <div className="flex-1 space-y-3 overflow-y-auto px-4 py-3">
          {(running && liveSections.length === 0) || (streaming && liveSections.length === 0) ? (
            <p className="text-xs text-ink-400">正在接收分析结果…</p>
          ) : null}

          {(liveSections.length > 0 ? liveSections : sections).map((section) => (
            <section key={section.title} className="rounded-lg border border-ink-800 bg-ink-950/50 p-3">
              <h4 className="mb-1.5 text-xs font-semibold text-accent">{section.title}</h4>
              <pre className="whitespace-pre-wrap break-words font-sans text-xs leading-relaxed text-ink-200">
                {section.body}
              </pre>
            </section>
          ))}

          {!running && !streaming && sections.length === 0 ? (
            <p className="text-xs text-ink-400">这份报告还没有分析结果，点「重新分析」试试。</p>
          ) : null}

          {missing.length > 0 && !running ? (
            <p className="text-[11px] text-amber-300">缺少小节：{missing.join('、')}</p>
          ) : null}

          {running ? <p className="text-[11px] text-ink-500">模型输出会一边生成一边显示在这里。</p> : null}
        </div>
      </div>

      {confirmDelete ? (
        <ConfirmDialog
          title="删除这份分析报告？"
          message="报告与上下文文件会被删除，日志原文不受影响。"
          detail={`报告：${reportId}`}
          confirmText="删除报告"
          onCancel={() => setConfirmDelete(false)}
          onConfirm={() => {
            setConfirmDelete(false)
            setBusy('delete')
            void cmc.ai
              .deleteReport(reportId)
              .then(() => {
                onChanged?.()
                onClose()
              })
              .catch((error: unknown) => onError(error instanceof Error ? error.message : String(error)))
              .finally(() => setBusy(null))
          }}
        />
      ) : null}
    </div>
  )
}

function formatTime(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return iso
  return `${date.getFullYear()}/${String(date.getMonth() + 1).padStart(2, '0')}/${String(date.getDate()).padStart(2, '0')} ${String(date.getHours()).padStart(2, '0')}:${String(date.getMinutes()).padStart(2, '0')}`
}
