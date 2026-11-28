import { useCallback, useEffect, useMemo, useState } from 'react'
import * as cmc from '../lib/api'
import type { Settings, SystemMemoryView } from '../lib/api'

/**
 * "内存分配" card, modelled on PCL.
 *
 * It shows three numbers the way PCL does — how much the whole machine uses,
 * how much the launcher will hand to the game, and how much is left — as one
 * segmented bar, and refreshes them while the card is on screen (memory is a
 * moving target: the number only means something if it is current).
 */

const STEP_MB = 512
const MIN_MB = 512

/** `9216` → `9.0 GB`. */
function formatGB(mb: number): string {
  return `${(Math.max(0, mb) / 1024).toFixed(1)} GB`
}

/** Slider upper bound: never offer more than the machine has, minus 1 GB. */
function sliderMax(view: SystemMemoryView | null): number {
  const total = view?.totalMB ?? 16384
  return Math.max(MIN_MB + STEP_MB * 4, Math.floor((total - 1024) / STEP_MB) * STEP_MB)
}

export interface MemoryCardProps {
  settings: Settings | null
  /** Selected version; auto sizing depends on its mod count. */
  versionId?: string
  onChange: (next: Settings) => void
  onError: (message: string) => void
}

export function MemoryCard({ settings, versionId, onChange, onError }: MemoryCardProps): React.JSX.Element {
  const [view, setView] = useState<SystemMemoryView | null>(null)
  const [busy, setBusy] = useState(false)
  const [hint, setHint] = useState<string | null>(null)

  const refresh = useCallback(async () => {
    try {
      setView(await cmc.systemMemory(versionId))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }, [versionId, onError])

  useEffect(() => {
    void refresh()
    // Memory figures drift constantly; 2 s keeps the bar honest without churn.
    const timer = setInterval(() => void refresh(), 2000)
    return () => clearInterval(timer)
  }, [refresh])

  const mode = settings?.memoryMode ?? 'auto'
  const customMB = settings?.memoryMB ?? 4096
  const max = useMemo(() => sliderMax(view), [view])
  const followsGlobal = view?.followsGlobal ?? true
  /** What the selected version would actually receive. */
  const effectiveMB = followsGlobal
    ? mode === 'custom'
      ? customMB
      : (view?.autoMB ?? customMB)
    : (view?.gameMB ?? customMB)

  const segments = useMemo(() => {
    const total = Math.max(1, view?.totalMB ?? 1)
    const used = Math.min(total, Math.max(0, view?.usedMB ?? 0))
    const game = Math.min(Math.max(0, total - used), Math.max(0, view?.gameMB ?? 0))
    const free = Math.max(0, total - used - game)
    return {
      used: (used / total) * 100,
      game: (game / total) * 100,
      free: (free / total) * 100,
      gameMB: game
    }
  }, [view])

  const patch = useCallback(
    async (next: Partial<Settings>) => {
      if (!settings) return
      const merged = { ...settings, ...next }
      onChange(merged)
      try {
        onChange(await cmc.settings.set(merged))
        void refresh()
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      }
    },
    [settings, onChange, onError, refresh]
  )

  const optimizeNow = useCallback(async () => {
    setBusy(true)
    setHint(null)
    try {
      const result = await cmc.optimizeMemory()
      setHint(result.message)
      if (!result.ok) onError(result.message)
      await refresh()
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(false)
    }
  }, [onError, refresh])

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex items-center justify-between">
        <h2 className="text-sm font-semibold text-slate-200">内存分配</h2>
        <span className="text-[11px] text-slate-500">
          {view ? `共 ${formatGB(view.totalMB)}` : '读取中…'}
        </span>
      </div>

      <div className="flex flex-col gap-2 text-xs text-slate-300">
        <label className="flex items-start gap-2">
          <input
            type="radio"
            name="memory-mode"
            className="mt-0.5 accent-emerald-400"
            checked={mode === 'auto'}
            onChange={() => void patch({ memoryMode: 'auto' })}
          />
          <span>
            自动配置
            <span className="ml-2 text-[11px] text-slate-500">
              按剩余内存与已装 Mod 数量动态分配（当前会分配 {formatGB(view?.autoMB ?? 0)}）
            </span>
          </span>
        </label>

        <label className="flex items-center gap-2">
          <input
            type="radio"
            name="memory-mode"
            className="accent-emerald-400"
            checked={mode === 'custom'}
            onChange={() =>
              // Seed the slider with what auto sizing would pick, so switching to
              // custom never drops the heap to a stale tiny value.
              void patch({ memoryMode: 'custom', memoryMB: view?.autoMB ?? customMB })
            }
          />
          <span>自定义</span>
        </label>

        <div className="flex items-center gap-3 pl-6">
          <input
            type="range"
            min={MIN_MB}
            max={max}
            step={STEP_MB}
            value={Math.min(mode === 'custom' && followsGlobal ? customMB : effectiveMB, max)}
            disabled={mode !== 'custom' || !followsGlobal}
            onChange={(e) => void patch({ memoryMB: Number(e.target.value) })}
            className="flex-1 accent-emerald-400 disabled:opacity-40"
          />
          <span className="w-20 text-right text-slate-200">{formatGB(effectiveMB)}</span>
        </div>

        {!followsGlobal && (
          <p className="pl-6 text-[11px] text-amber-300/90">
            当前选中的版本单独指定了 {formatGB(effectiveMB)}，不受这里影响；可在「版本设置」里改回跟随全局。
          </p>
        )}

        <label className="flex items-center gap-2 pt-1">
          <input
            type="checkbox"
            className="accent-emerald-400"
            checked={settings?.memoryOptimize ?? false}
            onChange={(e) => void patch({ memoryOptimize: e.target.checked })}
          />
          <span>
            启动游戏前进行内存优化
            <span className="ml-2 text-[11px] text-slate-500">回收后台程序占用的内存（无需管理员，不清理系统缓存）</span>
          </span>
        </label>
        <div className="flex items-center gap-3 pl-6">
          <button
            className="rounded-md border border-ink-700 px-2 py-1 text-[11px] text-slate-300 hover:border-accent hover:text-accent disabled:opacity-50"
            disabled={busy}
            onClick={() => void optimizeNow()}
          >
            {busy ? '优化中…' : '立即优化'}
          </button>
          {hint && <span className="text-[11px] text-slate-500">{hint}</span>}
        </div>
      </div>

      {/* PCL-style segmented bar: used | game | free */}
      <div className="mt-4">
        <div className="flex items-baseline justify-between text-[11px] text-slate-400">
          <span>已使用内存</span>
          <span>游戏分配</span>
        </div>
        <div className="mt-1 flex h-2.5 w-full overflow-hidden rounded-full bg-ink-800">
          <div className="h-full bg-slate-500/70" style={{ width: `${segments.used}%` }} />
          <div className="h-full bg-accent/80" style={{ width: `${segments.game}%` }} />
          <div className="h-full bg-ink-700" style={{ width: `${segments.free}%` }} />
        </div>
        <div className="mt-1 flex items-baseline justify-between text-sm text-slate-200">
          <span>
            {formatGB(view?.usedMB ?? 0)}
            <span className="text-slate-500"> / {formatGB(view?.totalMB ?? 0)}</span>
          </span>
          <span>
            {formatGB(segments.gameMB)}
            {view && view.modCount > 0 && (
              <span className="ml-2 text-[11px] text-slate-500">{view.modCount} 个启用 Mod</span>
            )}
          </span>
        </div>
        {view && view.gameMB > view.availableMB && (
          <p className="mt-1 text-[11px] text-amber-300">
            当前可用内存不足，实际只会分配 {formatGB(view.availableMB)}；建议先关闭一些程序。
          </p>
        )}
      </div>
    </div>
  )
}
