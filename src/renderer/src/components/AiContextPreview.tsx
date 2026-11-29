import { useMemo, useState } from 'react'

interface Props {
  json: string
  bytes: number
  notes: string[]
  onClose: () => void
}

/**
 * Shows exactly what would be uploaded. The player can copy it or read it
 * before enabling AI analysis — logs contain their player name.
 */
export function AiContextPreview({ json, bytes, notes, onClose }: Props): React.JSX.Element {
  const [copied, setCopied] = useState(false)
  const lines = useMemo(() => json.split('\n').length, [json])

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-6">
      <div className="flex h-full w-full max-w-3xl flex-col overflow-hidden rounded-xl border border-ink-700 bg-ink-900">
        <div className="flex items-center justify-between border-b border-ink-800 px-4 py-3">
          <div>
            <h3 className="text-sm font-semibold text-ink-100">将要发送的上下文</h3>
            <p className="text-xs text-ink-400">
              {(bytes / 1024).toFixed(1)} KB · {lines} 行 · 已脱敏（玩家名会保留，可在下方确认）
            </p>
          </div>
          <div className="flex gap-2">
            <button
              type="button"
              className="btn"
              onClick={() => {
                void navigator.clipboard.writeText(json).then(() => {
                  setCopied(true)
                  setTimeout(() => setCopied(false), 1500)
                })
              }}
            >
              {copied ? '已复制' : '复制'}
            </button>
            <button type="button" className="btn" onClick={onClose}>
              关闭
            </button>
          </div>
        </div>
        {notes.length > 0 ? (
          <p className="border-b border-ink-800 bg-ink-950/60 px-4 py-2 text-[11px] text-amber-300">
            {notes.join('；')}
          </p>
        ) : null}
        <pre className="flex-1 overflow-auto whitespace-pre-wrap px-4 py-3 font-mono text-[11px] leading-relaxed text-ink-300">
          {json}
        </pre>
      </div>
    </div>
  )
}
