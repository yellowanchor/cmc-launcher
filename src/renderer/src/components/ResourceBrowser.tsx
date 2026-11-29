import { useCallback, useEffect, useMemo, useState } from 'react'
import * as cmc from '../lib/api'
import type {
  ContentHit,
  ContentInstallResult,
  ContentKind,
  ContentProject,
  ContentTarget,
  ContentVersion,
  LocalVersionInfo
} from '../lib/api'

const KIND_LABEL: Record<ContentKind, string> = {
  mod: 'Mod',
  modpack: '整合包',
  resourcepack: '资源包',
  shader: '光影包',
  datapack: '数据包'
}

const KIND_TARGET: Record<ContentKind, ContentTarget> = {
  mod: 'mods',
  modpack: 'mods',
  resourcepack: 'resourcepacks',
  shader: 'shaderpacks',
  datapack: 'datapacks'
}

const SORTS: { id: string; label: string }[] = [
  { id: 'relevance', label: '相关度' },
  { id: 'downloads', label: '下载量' },
  { id: 'newest', label: '最新发布' },
  { id: 'updated', label: '最近更新' }
]

function formatCount(value: number): string {
  if (value >= 1_000_000) return `${(value / 1_000_000).toFixed(1)}M`
  if (value >= 1_000) return `${(value / 1_000).toFixed(1)}K`
  return String(value)
}

function formatSize(bytes: number): string {
  if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  return `${Math.max(1, Math.round(bytes / 1024))} KB`
}

interface ResourceBrowserProps {
  kind: ContentKind
  /** Local version the download will be installed into. */
  target: LocalVersionInfo | null
  onError: (message: string | null) => void
}

/**
 * Modrinth browser used by the download page's community categories.
 * Only Modrinth is queried here (no API key needed); CurseForge comes later.
 */
export default function ResourceBrowser({ kind, target, onError }: ResourceBrowserProps): React.JSX.Element {
  const [query, setQuery] = useState('')
  const [sort, setSort] = useState('relevance')
  const [hits, setHits] = useState<ContentHit[]>([])
  const [total, setTotal] = useState(0)
  const [loading, setLoading] = useState(false)
  const [selected, setSelected] = useState<ContentProject | null>(null)
  const [versions, setVersions] = useState<ContentVersion[]>([])
  const [versionId, setVersionId] = useState('')
  const [manualVersion, setManualVersion] = useState('')
  const [installing, setInstalling] = useState(false)
  const [result, setResult] = useState<ContentInstallResult | null>(null)

  const mcVersion = manualVersion || target?.mcVersion || ''
  const loader = target?.loader?.type && target.loader.type !== 'vanilla' ? target.loader.type : ''

  const search = useCallback(
    async (term: string, sortBy: string) => {
      setLoading(true)
      try {
        const found = await cmc.searchContent({
          kind,
          query: term,
          mcVersion,
          loader: loader || undefined,
          sortBy: sortBy as 'relevance' | 'downloads' | 'newest' | 'updated'
        })
        setHits(found.hits)
        setTotal(found.total)
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      } finally {
        setLoading(false)
      }
    },
    [kind, loader, mcVersion, onError]
  )

  useEffect(() => {
    setQuery('')
    setSort('relevance')
    setSelected(null)
    setResult(null)
    void search('', 'relevance')
  }, [kind, mcVersion, loader]) // eslint-disable-line react-hooks/exhaustive-deps

  const openProject = useCallback(
    async (hit: ContentHit) => {
      onError(null)
      setResult(null)
      try {
        const [project, list] = await Promise.all([
          cmc.contentProject(hit.slug || hit.id),
          cmc.contentVersions(hit.id, { mcVersion, loader: loader || undefined })
        ])
        setSelected(project)
        setVersions(list)
        setVersionId(list[0]?.id ?? '')
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      }
    },
    [loader, mcVersion, onError]
  )

  const install = useCallback(async () => {
    if (!selected || !versionId || !target) return
    setInstalling(true)
    setResult(null)
    try {
      const installed = await cmc.contentInstall({
        versionId: target.id,
        projectVersionId: versionId,
        target: KIND_TARGET[kind]
      })
      setResult(installed)
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setInstalling(false)
    }
  }, [kind, onError, selected, target, versionId])

  const currentVersion = useMemo(
    () => versions.find((version) => version.id === versionId) ?? null,
    [versionId, versions]
  )

  return (
    <div className="flex min-h-0 flex-1 gap-4">
      <div className="flex min-h-0 w-[46%] flex-col">
        <div className="flex w-full items-center gap-2">
          <input
            className="min-w-0 flex-1 rounded-lg border border-ink-700 bg-ink-850 px-2 py-1.5 text-xs text-slate-200 placeholder:text-slate-600 focus:border-accent-dim focus:outline-none"
            placeholder={`搜索${KIND_LABEL[kind]}…`}
            value={query}
            onChange={(event) => setQuery(event.target.value)}
            onKeyDown={(event) => {
              if (event.key === 'Enter') void search(query, sort)
            }}
          />
          <div className="w-28 shrink-0">
            <select
              className="input h-8 w-full"
              value={sort}
              onChange={(event) => {
                setSort(event.target.value)
                void search(query, event.target.value)
              }}
            >
              {SORTS.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.label}
                </option>
              ))}
            </select>
          </div>
        </div>

        <div className="mt-2 flex w-full items-center gap-2 text-[11px] text-slate-500">
          <span className="shrink-0">
            {loading ? '搜索中…' : `${total} 个结果`}
          </span>
          <span className="shrink-0 text-slate-600">|</span>
          <span className="min-w-0 flex-1 truncate">
            {target ? `目标：${target.name} · ${target.mcVersion}${loader ? ` · ${loader}` : ''}` : '未选择版本'}
          </span>
          <div className="w-24 shrink-0">
            <input
              className="input h-8 w-full"
              placeholder={target?.mcVersion ?? 'MC 版本'}
              value={manualVersion}
              onChange={(event) => setManualVersion(event.target.value)}
              title="留空则跟随启动页选中的版本"
            />
          </div>
        </div>

        <ul className="mt-2 min-h-0 flex-1 space-y-1 overflow-y-auto pr-1">
          {hits.map((hit) => (
            <li key={hit.id}>
              <button
                className={`flex w-full items-start gap-3 rounded-lg border px-3 py-2 text-left ${
                  selected?.id === hit.id
                    ? 'border-accent-dim bg-ink-800'
                    : 'border-ink-700 bg-ink-900 hover:border-ink-600'
                }`}
                onClick={() => void openProject(hit)}
              >
                {hit.iconUrl ? (
                  <img alt="" className="h-9 w-9 shrink-0 rounded" src={hit.iconUrl} />
                ) : (
                  <span className="h-9 w-9 shrink-0 rounded bg-ink-800" />
                )}
                <span className="min-w-0 flex-1">
                  <span className="flex items-baseline gap-2">
                    <span className="truncate text-[13px] font-medium text-slate-200">{hit.title}</span>
                    <span className="shrink-0 text-[10px] text-slate-600">{formatCount(hit.downloads)} 下载</span>
                  </span>
                  <span className="mt-0.5 line-clamp-2 block text-[11px] leading-snug text-slate-500">
                    {hit.description}
                  </span>
                </span>
              </button>
            </li>
          ))}
          {hits.length === 0 && !loading && (
            <li className="rounded-lg border border-ink-700 px-3 py-6 text-center text-[11px] text-slate-500">
              没有找到匹配的{KIND_LABEL[kind]}。
            </li>
          )}
        </ul>
      </div>

      <div className="flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden rounded-lg border border-ink-700 bg-ink-900 p-4">
        {!selected ? (
          <p className="m-auto text-[11px] text-slate-500">从左边挑一个项目查看详情。</p>
        ) : (
          <>
            <div className="flex items-start gap-3">
              {selected.iconUrl ? (
                <img alt="" className="h-12 w-12 rounded" src={selected.iconUrl} />
              ) : (
                <span className="h-12 w-12 rounded bg-ink-800" />
              )}
              <div className="min-w-0">
                <h2 className="truncate text-sm font-semibold text-slate-200">{selected.title}</h2>
                <p className="mt-0.5 text-[11px] text-slate-500">{selected.description}</p>
              </div>
            </div>

            <div className="mt-3 flex items-center gap-2">
              <select className="input flex-1" value={versionId} onChange={(event) => setVersionId(event.target.value)}>
                {versions.length === 0 && <option value="">没有支持 {mcVersion || '该版本'} 的文件</option>}
                {versions.map((version) => (
                  <option key={version.id} value={version.id}>
                    {version.versionNumber} · {version.loaders.join('/') || '通用'} ·{' '}
                    {version.releaseType === 'release' ? '正式版' : version.releaseType}
                  </option>
                ))}
              </select>
              <button
                className="btn btn-primary"
                disabled={!target || !versionId || installing}
                onClick={() => void install()}
              >
                {installing ? '安装中…' : `安装到 ${target?.name ?? '…'}`}
              </button>
            </div>

            {!target && <p className="mt-1 text-[11px] text-amber-400">先在「启动」页选一个本地版本。</p>}

            {currentVersion && (
              <p className="mt-2 text-[11px] text-slate-500">
                {currentVersion.fileName} · {formatSize(currentVersion.fileSize)}
                {currentVersion.dependencies.some((dep) => dep.kind === 'required') &&
                  ` · 需要 ${currentVersion.dependencies.filter((dep) => dep.kind === 'required').length} 个前置（会自动装上）`}
              </p>
            )}

            {result && (
              <div className="mt-2 rounded-lg border border-ink-700 bg-ink-850 px-3 py-2 text-[11px]">
                <div className="text-accent">
                  已安装 {result.installed.length} 个文件到 {result.target}/
                </div>
                {result.installed.length > 0 && (
                  <div className="mt-1 text-slate-500">{result.installed.join('、')}</div>
                )}
                {result.failed.length > 0 && (
                  <div className="mt-1 text-red-400">
                    失败：{result.failed.map((item) => `${item.file}（${item.reason}）`).join('；')}
                  </div>
                )}
              </div>
            )}

            <div className="mt-3 min-h-0 flex-1 overflow-y-auto break-words whitespace-pre-wrap rounded-lg border border-ink-800 bg-ink-950 p-3 text-[11px] leading-relaxed text-slate-400 [overflow-wrap:anywhere]">
              {selected.body || '（这个项目没有提供说明）'}
            </div>
          </>
        )}
      </div>
    </div>
  )
}
