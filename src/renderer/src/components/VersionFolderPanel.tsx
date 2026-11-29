import { useCallback, useEffect, useState } from 'react'
import type { ContentKind, ModFileInfo } from '@shared/types'
import { openInstanceFolder, toggleVersionFile, versionFiles } from '../lib/api'
import { cn } from '../lib/cn'

export interface VersionFolderPanelProps {
  versionId: string
  folder: 'resourcepacks' | 'shaderpacks' | 'datapacks' | 'schematics'
  title: string
  /** Which resource category the “下载” button should open; null hides it. */
  kind: ContentKind | null
  onOpenResource: (kind: ContentKind) => void
  onError: (message: string | null) => void
  /** Bubble up so the parent can refresh counts. */
  onChanged?: () => void
}

/** Human readable size, e.g. `1.8 MB`. */
function formatSize(bytes: number): string {
  if (bytes > 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(1)} MB`
  if (bytes > 1024) return `${Math.round(bytes / 1024)} KB`
  return `${bytes} B`
}

/**
 * One file folder of a version (resource packs / shader packs / datapacks).
 *
 * Mods have their own card because they also get a Modrinth update check; these
 * three only need list / enable-disable / open folder / go download.
 */
export default function VersionFolderPanel({
  versionId,
  folder,
  title,
  kind,
  onOpenResource,
  onError,
  onChanged
}: VersionFolderPanelProps): React.JSX.Element {
  const [files, setFiles] = useState<ModFileInfo[]>([])
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState<string | null>(null)

  const reload = useCallback(async () => {
    setLoading(true)
    try {
      setFiles(await versionFiles(versionId, folder))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setLoading(false)
    }
  }, [folder, onError, versionId])

  useEffect(() => {
    void reload()
  }, [reload])

  const onToggle = useCallback(
    async (file: ModFileInfo) => {
      setBusy(file.file)
      try {
        await toggleVersionFile(versionId, folder, file.file, !file.enabled)
        await reload()
        onChanged?.()
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      } finally {
        setBusy(null)
      }
    },
    [folder, onChanged, onError, reload, versionId]
  )

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex flex-wrap items-center gap-2">
        <h2 className="text-sm font-semibold text-slate-200">
          {title} <span className="text-[11px] text-slate-500">({files.length})</span>
        </h2>
        <div className="ml-auto flex items-center gap-2">
          {kind && (
            <button
              className="rounded-lg bg-accent px-3 py-1 text-[11px] font-medium text-ink-950 transition hover:bg-accent/90"
              onClick={() => onOpenResource(kind)}
            >
              下载{title}
            </button>
          )}
          <button
            className="rounded-lg border border-ink-600 px-3 py-1 text-[11px] text-slate-300 transition hover:border-accent-dim hover:text-accent"
            onClick={() => void openInstanceFolder(versionId, folder)}
          >
            打开文件夹
          </button>
        </div>
      </div>

      {loading && <p className="text-[11px] text-slate-500">读取文件…</p>}

      {!loading && files.length === 0 && (
        <p className="text-[11px] text-slate-500">
          这个版本还没有{title}。
          {kind
            ? `点右上角「下载${title}」去资源中心挑一个。`
            : `把文件放进 ${folder}/ 文件夹即可（点右上角「打开文件夹」）。`}
        </p>
      )}

      {files.length > 0 && (
        <ul className="divide-y divide-ink-800">
          {files.map((file) => (
            <li key={file.file} className="flex items-center gap-2 py-1.5">
              <input
                type="checkbox"
                className="accent-emerald-400"
                checked={file.enabled}
                disabled={busy === file.file}
                onChange={() => void onToggle(file)}
                title={file.enabled ? '停用' : '启用'}
              />
              <span className={cn('min-w-0 flex-1 truncate text-xs', file.enabled ? 'text-slate-200' : 'text-slate-500 line-through')}>
                {file.name}
              </span>
              <span className="shrink-0 text-[11px] text-slate-500">{formatSize(file.size)}</span>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
