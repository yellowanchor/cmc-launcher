import { useCallback, useEffect, useMemo, useState } from 'react'
import type { ContentKind, ModFileInfo } from '@shared/types'
import {
  importVersionFiles,
  openInstanceFolder,
  toggleVersionFile,
  versionFileIcons,
  versionFiles
} from '../lib/api'
import { IconCube, IconMore } from './Icons'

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
 * Uses the same PCL2 layout as the Mod page: search box, action row, count pill,
 * icon + name + file name rows with a switch, and a click-to-expand detail panel
 * (full path / size / enabled state). Icons come from `pack.png` inside the
 * archive via `versionFileIcons`; shader packs have no standard icon.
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
  const [icons, setIcons] = useState<Record<string, string | null>>({})
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState<string | null>(null)
  const [query, setQuery] = useState('')
  const [open, setOpen] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  const reload = useCallback(async () => {
    setLoading(true)
    try {
      const list = await versionFiles(versionId, folder)
      setFiles(list)
      // Icons are best-effort: a slow/locked archive must not block the list.
      if (folder !== 'schematics') {
        void versionFileIcons(versionId, folder)
          .then(setIcons)
          .catch(() => undefined)
      }
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setLoading(false)
    }
  }, [folder, onError, versionId])

  useEffect(() => {
    void reload()
  }, [reload])

  const visible = useMemo(() => {
    const q = query.trim().toLowerCase()
    if (!q) return files
    return files.filter((file) => file.file.toLowerCase().includes(q))
  }, [files, query])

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

  const onImport = useCallback(async () => {
    setBusy('__import__')
    try {
      const result = await importVersionFiles(
        versionId,
        folder as 'resourcepacks' | 'shaderpacks' | 'datapacks'
      )
      setNotice(result.copied > 0 ? `已导入 ${result.copied} 个文件` : '没有新增文件（同名已跳过）')
      setFiles(result.files)
      void versionFileIcons(versionId, folder as 'resourcepacks' | 'shaderpacks' | 'datapacks')
        .then(setIcons)
        .catch(() => undefined)
      onChanged?.()
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(null)
    }
  }, [folder, onChanged, onError, versionId])

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex items-start justify-between gap-3">
        <h2 className="shrink-0 text-sm font-semibold text-slate-200">{title}</h2>
        <span className="min-w-0 truncate text-right text-[11px] text-slate-500">{folder}</span>
      </div>

      <label className="mb-3 flex items-center gap-2 rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 focus-within:border-accent-dim">
        <IconMore className="h-4 w-4 shrink-0 text-slate-500" />
        <input
          value={query}
          onChange={(event) => setQuery(event.target.value)}
          placeholder={`搜索${title}文件名`}
          className="w-full bg-transparent text-[12.5px] text-slate-100 placeholder:text-slate-500 outline-none"
        />
        {query && (
          <button
            onClick={() => setQuery('')}
            className="shrink-0 text-[11px] text-slate-500 hover:text-slate-300"
          >
            清除
          </button>
        )}
      </label>

      <div className="mb-3 flex flex-wrap gap-2">
        <button
          className="rounded-lg border border-ink-600 px-3 py-1.5 text-xs text-slate-200 transition hover:border-accent-dim hover:text-accent"
          onClick={() => void openInstanceFolder(versionId, folder)}
        >
          打开文件夹
        </button>
        {folder !== 'schematics' && (
          <button
            disabled={busy === '__import__'}
            className="rounded-lg border border-ink-600 px-3 py-1.5 text-xs text-slate-200 transition hover:border-accent-dim hover:text-accent disabled:cursor-not-allowed disabled:opacity-50"
            onClick={() => void onImport()}
          >
            从文件安装
          </button>
        )}
        {kind && (
          <button
            className="rounded-lg bg-accent px-3 py-1.5 text-xs font-medium text-ink-950 transition hover:bg-accent/90"
            onClick={() => onOpenResource(kind)}
          >
            下载{title}
          </button>
        )}
      </div>

      {notice && <p className="mb-2 text-[11px] text-emerald-400/90">{notice}</p>}

      {loading && <p className="text-[11px] text-slate-500">读取文件…</p>}

      {!loading && files.length === 0 && (
        <p className="text-[11px] text-slate-500">
          这个版本还没有{title}。{kind ? '点上面「下载」去资源中心挑一个。' : `把文件放进 ${folder}/ 即可。`}
        </p>
      )}

      {!loading && files.length > 0 && visible.length === 0 && (
        <p className="text-[11px] text-slate-500">没有匹配「{query}」的文件。</p>
      )}

      {visible.length > 0 && (
        <>
          <span className="mb-2 inline-block rounded-full bg-accent/15 px-2.5 py-0.5 text-[11px] font-medium text-accent">
            全部 ({files.length})
          </span>
          <ul className="max-h-[26rem] space-y-1 overflow-y-auto pr-2">
            {visible.map((file) => {
              const icon = icons[file.file]
              const expanded = open === file.file
              return (
                <li key={file.file} className="rounded-lg transition hover:bg-ink-850">
                  <div
                    className="flex cursor-pointer items-start gap-3 px-2 py-2"
                    onClick={() => setOpen(expanded ? null : file.file)}
                    title={expanded ? '收起详情' : '点开查看详情'}
                  >
                    {icon ? (
                      <img
                        src={icon}
                        alt=""
                        className="mt-0.5 h-8 w-8 shrink-0 rounded-md border border-ink-700 bg-ink-850 object-cover"
                      />
                    ) : (
                      <IconCube className="mt-0.5 h-8 w-8 shrink-0 rounded-md border border-ink-700 bg-ink-850 p-1.5 text-slate-500" />
                    )}
                    <div className="min-w-0 flex-1">
                      <div
                        className={`truncate text-[12.5px] ${file.enabled ? 'text-slate-200' : 'text-slate-500 line-through'}`}
                      >
                        {file.file}
                      </div>
                      <div className="mt-0.5 flex items-center gap-2 text-[10.5px] text-slate-600">
                        <span>{formatSize(file.size)}</span>
                        <span>·</span>
                        <span className={file.enabled ? 'text-emerald-400/80' : 'text-slate-500'}>
                          {file.enabled ? '已启用' : '已禁用'}
                        </span>
                      </div>
                    </div>
                    <label
                      className="relative mt-1 inline-flex h-5 w-9 shrink-0 cursor-pointer items-center"
                      onClick={(event) => event.stopPropagation()}
                    >
                      <input
                        type="checkbox"
                        className="peer sr-only"
                        checked={file.enabled}
                        disabled={busy === file.file}
                        onChange={() => void onToggle(file)}
                      />
                      <span className="h-5 w-9 rounded-full bg-ink-700 transition peer-checked:bg-accent" />
                      <span className="absolute left-0.5 h-4 w-4 rounded-full bg-slate-100 shadow-sm transition peer-checked:translate-x-4" />
                    </label>
                  </div>
                  {expanded && (
                    <div className="mx-2 mb-2 rounded-lg border border-ink-700 bg-ink-850 px-3 py-2 text-[11px] leading-relaxed text-slate-400">
                      <div className="truncate" title={file.file}>
                        文件：{file.file}
                      </div>
                      <div className="mt-0.5">
                        大小：{formatSize(file.size)} · 状态：{file.enabled ? '已启用' : '已禁用'}
                      </div>
                      <div className="mt-0.5">位置：{folder}/{file.file}</div>
                    </div>
                  )}
                </li>
              )
            })}
          </ul>
        </>
      )}
    </div>
  )
}
