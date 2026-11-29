import { useCallback, useEffect, useState } from 'react'
import type { ScreenshotInfo } from '@shared/types'
import { openInstanceFolder, versionScreenshots } from '../lib/api'

export interface ScreenshotPanelProps {
  versionId: string
  onError: (message: string | null) => void
}

function formatTime(ms: number): string {
  const date = new Date(ms)
  const pad = (value: number): string => String(value).padStart(2, '0')
  return `${date.getFullYear()}/${pad(date.getMonth() + 1)}/${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`
}

function formatSize(bytes: number): string {
  if (bytes > 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
  if (bytes > 1024) return `${Math.round(bytes / 1024)} KB`
  return `${bytes} B`
}

/**
 * Gallery of `<gameDir>/screenshots`.
 *
 * Thumbnails are produced in the main process with `nativeImage` (360px JPEG),
 * so listing 80 screenshots never pushes tens of megabytes into the renderer.
 */
export default function ScreenshotPanel({ versionId, onError }: ScreenshotPanelProps): React.JSX.Element {
  const [shots, setShots] = useState<ScreenshotInfo[]>([])
  const [loading, setLoading] = useState(true)
  const [preview, setPreview] = useState<ScreenshotInfo | null>(null)

  const reload = useCallback(async () => {
    setLoading(true)
    try {
      setShots(await versionScreenshots(versionId))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setLoading(false)
    }
  }, [onError, versionId])

  useEffect(() => {
    void reload()
  }, [reload])

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <h2 className="text-sm font-semibold text-slate-200">
          截图 <span className="text-[11px] text-slate-500">({shots.length})</span>
        </h2>
        <div className="ml-auto flex items-center gap-2">
          <button
            className="rounded-lg border border-ink-600 px-3 py-1 text-[11px] text-slate-300 transition hover:border-accent-dim hover:text-accent"
            onClick={() => void reload()}
          >
            刷新
          </button>
          <button
            className="rounded-lg border border-ink-600 px-3 py-1 text-[11px] text-slate-300 transition hover:border-accent-dim hover:text-accent"
            onClick={() => void openInstanceFolder(versionId, 'screenshots')}
          >
            打开文件夹
          </button>
        </div>
      </div>

      {loading && <p className="text-[11px] text-slate-500">读取截图…</p>}

      {!loading && shots.length === 0 && (
        <p className="text-[11px] text-slate-500">
          这个版本还没有截图。游戏里按 F2 截图，文件会出现在 <code className="text-slate-400">screenshots/</code>。
        </p>
      )}

      {shots.length > 0 && (
        <div className="grid grid-cols-2 gap-2 sm:grid-cols-3">
          {shots.map((shot) => (
            <button
              key={shot.file}
              className="group overflow-hidden rounded-lg border border-ink-700 bg-ink-850 text-left transition hover:border-accent-dim"
              onClick={() => setPreview(shot)}
              title={`${shot.file} · ${formatSize(shot.size)}`}
            >
              {shot.dataUrl ? (
                <img
                  src={shot.dataUrl}
                  alt={shot.file}
                  className="h-28 w-full object-cover transition group-hover:opacity-90"
                />
              ) : (
                <div className="flex h-28 w-full items-center justify-center text-[11px] text-slate-600">
                  无法预览
                </div>
              )}
              <div className="px-2 py-1">
                <p className="truncate text-[11px] text-slate-300">{shot.file}</p>
                <p className="text-[10px] text-slate-500">{formatTime(shot.updatedAt)}</p>
              </div>
            </button>
          ))}
        </div>
      )}

      {preview && (
        <div
          className="fixed inset-0 z-50 flex items-center justify-center bg-black/80 p-6"
          onClick={() => setPreview(null)}
        >
          <div className="max-h-full max-w-full overflow-auto rounded-xl border border-ink-700 bg-ink-900 p-3">
            {preview.dataUrl && (
              <img src={preview.dataUrl} alt={preview.file} className="max-h-[70vh] w-auto rounded-lg" />
            )}
            <div className="mt-2 flex items-center gap-3 text-[11px] text-slate-400">
              <span className="truncate">{preview.file}</span>
              <span className="text-slate-500">
                {formatSize(preview.size)} · {formatTime(preview.updatedAt)}
              </span>
              <button
                className="ml-auto rounded-lg border border-ink-600 px-3 py-1 text-slate-300 transition hover:border-accent-dim hover:text-accent"
                onClick={(event) => {
                  event.stopPropagation()
                  setPreview(null)
                }}
              >
                关闭
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
