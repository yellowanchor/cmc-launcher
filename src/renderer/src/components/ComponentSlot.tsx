import { IconCube } from './Icons'

/**
 * The right-hand column is reserved real estate: the log panel occupies it when
 * the user turns logging on, and this placeholder keeps the two-column layout
 * stable the rest of the time. Future widgets (cloud sync status, queue, stats)
 * and user-authored cards are meant to land here, so it stays visible instead of
 * collapsing the layout to a single column.
 */
export function ComponentSlot({ onOpenLog }: { onOpenLog?: () => void }) {
  return (
    <div className="flex min-h-0 flex-1 flex-col p-4">
      <div className="flex min-h-0 flex-1 flex-col items-center justify-center gap-3 rounded-xl border border-dashed border-ink-600/80 bg-ink-850/40 px-6 py-8 text-center shadow-[inset_0_1px_4px_rgba(0,0,0,0.45)]">
        <span className="flex h-11 w-11 items-center justify-center rounded-xl border border-ink-700 bg-ink-900 text-slate-500">
          <IconCube className="h-5 w-5" />
        </span>
        <h2 className="text-sm font-semibold text-slate-200">组件区域</h2>
        {onOpenLog && (
          <button
            type="button"
            onClick={onOpenLog}
            className="rounded-lg border border-ink-600 px-3 py-1.5 text-[11.5px] text-slate-300 transition hover:border-accent-dim hover:text-accent"
          >
            在这里显示运行日志
          </button>
        )}
      </div>
    </div>
  )
}
