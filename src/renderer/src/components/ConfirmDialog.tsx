import { IconWarning } from './Icons'

interface Props {
  title: string
  /** Main sentence; keep it short — the detail goes below in monospace. */
  message: React.ReactNode
  /** Extra red-tinted detail block (paths, counts, what gets lost). */
  detail?: React.ReactNode
  confirmText: string
  cancelText?: string
  busy?: boolean
  onConfirm: () => void
  onCancel: () => void
}

/**
 * Destructive confirmation. Deliberately loud: red frame, red header, warning
 * icon, and the confirm button is the only red element on screen — deleting a
 * version wipes saves/mods/config along with it, so it should never happen by a
 * stray click.
 */
export function ConfirmDialog({
  title,
  message,
  detail,
  confirmText,
  cancelText = '取消',
  busy = false,
  onConfirm,
  onCancel
}: Props): React.JSX.Element {
  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-6 backdrop-blur-sm">
      <div
        role="dialog"
        aria-modal="true"
        className="w-full max-w-md overflow-hidden rounded-xl border-2 border-red-700 bg-ink-900 shadow-2xl shadow-red-950/50"
      >
        <div className="flex items-center gap-3 border-b border-red-900/70 bg-red-950/40 px-4 py-3">
          <span className="flex h-9 w-9 shrink-0 items-center justify-center rounded-full bg-red-900/60 text-red-300">
            <IconWarning className="h-5 w-5" />
          </span>
          <h3 className="text-sm font-semibold text-red-200">{title}</h3>
        </div>
        <div className="px-4 py-4">
          <p className="text-[13px] leading-relaxed text-slate-200">{message}</p>
          {detail && (
            <div className="mt-3 break-all whitespace-pre-line rounded-lg border border-red-900/60 bg-red-950/20 px-3 py-2 text-[11.5px] leading-relaxed text-red-200/90">
              {detail}
            </div>
          )}
        </div>
        <div className="flex items-center justify-end gap-2 border-t border-ink-700 bg-ink-950/40 px-4 py-3">
          <button
            type="button"
            onClick={onCancel}
            className="rounded-lg border border-ink-600 px-3 py-1.5 text-[12.5px] text-slate-300 transition hover:border-ink-500 hover:text-slate-100"
          >
            {cancelText}
          </button>
          <button
            type="button"
            disabled={busy}
            onClick={onConfirm}
            className="rounded-lg bg-red-700 px-3.5 py-1.5 text-[12.5px] font-medium text-white transition hover:bg-red-600 disabled:opacity-50"
          >
            {busy ? '正在删除…' : confirmText}
          </button>
        </div>
      </div>
    </div>
  )
}
