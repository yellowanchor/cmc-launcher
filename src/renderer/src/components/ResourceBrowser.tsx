import { useCallback, useEffect, useMemo, useState } from 'react'
import { ZombieLoader } from './ZombieLoader'
import { IconClock, IconDownload, IconLayers } from './Icons'
import type {
  ContentHit,
  ContentInstallPlan,
  ContentKind,
  ContentProject,
  ContentTarget,
  ContentVersion,
  LocalVersionInfo,
  ModpackInfo,
  ModpackInstallSummary
} from '@shared/types'
import {
  contentInstall,
  contentPlan,
  contentProject,
  contentVersions,
  installModpack,
  inspectModpack,
  localVersions,
  openUrl,
  pickDirectory,
  pickModpack,
  pickModpackFolder,
  searchContent,
  versions as fetchVersions
} from '../lib/api'

const KIND_LABEL: Record<ContentKind, string> = {
  mod: 'Mod',
  modpack: '整合包',
  resourcepack: '资源包',
  shader: '光影包',
  datapack: '数据包'
}

/** Which folder of the selected version a kind installs into. */
const KIND_TARGET: Record<ContentKind, ContentTarget> = {
  mod: 'mods',
  modpack: 'mods',
  resourcepack: 'resourcepacks',
  shader: 'shaderpacks',
  datapack: 'datapacks'
}

/** `26.3` > `1.21.10`; pre-releases sort after the matching release. */
function compareMcVersions(a: string, b: string): number {
  const numbers = (value: string): number[] =>
    value
      .split('-')[0]
      .split('.')
      .map((part) => Number.parseInt(part, 10))
      .filter((part) => Number.isFinite(part))
  const left = numbers(a)
  const right = numbers(b)
  for (let i = 0; i < Math.max(left.length, right.length); i++) {
    const diff = (right[i] ?? 0) - (left[i] ?? 0)
    if (diff !== 0) return diff
  }
  return (a.includes('-') ? 1 : 0) - (b.includes('-') ? 1 : 0)
}

const LOADER_LABEL: Record<string, string> = {  fabric: 'Fabric',
  quilt: 'Quilt',
  forge: 'Forge',
  neoforge: 'NeoForge',
  liteloader: 'LiteLoader',
  rift: 'Rift',
  modloader: 'ModLoader',
  datapack: '数据包',
  iris: 'Iris'
}

/** Category facets offered in the 类型 dropdown. */
const CATEGORY_OPTIONS: Record<ContentKind, { id: string; label: string }[]> = {
  mod: [
    { id: 'optimization', label: '性能优化' },
    { id: 'technology', label: '科技' },
    { id: 'magic', label: '魔法' },
    { id: 'adventure', label: '冒险' },
    { id: 'decoration', label: '装饰' },
    { id: 'utility', label: '辅助' },
    { id: 'library', label: '前置库' },
    { id: 'worldgen', label: '世界生成' }
  ],
  modpack: [
    { id: 'adventure', label: '冒险' },
    { id: 'technology', label: '科技' },
    { id: 'magic', label: '魔法' },
    { id: 'optimization', label: '优化' },
    { id: 'kitchen-sink', label: '大杂烩' },
    { id: 'quests', label: '任务' }
  ],
  resourcepack: [
    { id: 'realistic', label: '写实' },
    { id: 'simplistic', label: '简约' },
    { id: 'themed', label: '主题' },
    { id: 'tweaks', label: '微调' },
    { id: 'fonts', label: '字体' }
  ],
  shader: [
    { id: 'realistic', label: '写实' },
    { id: 'fantasy', label: '幻想' },
    { id: 'cartoon', label: '卡通' },
    { id: 'semi-realistic', label: '半写实' }
  ],
  datapack: [
    { id: 'adventure', label: '冒险' },
    { id: 'utility', label: '辅助' },
    { id: 'worldgen', label: '世界生成' },
    { id: 'cursed', label: '整活' }
  ]
}

const SORTS = [
  { id: 'relevance', label: '相关度' },
  { id: 'downloads', label: '下载量' },
  { id: 'newest', label: '最新发布' },
  { id: 'updated', label: '最近更新' }
]

/** Results per page; Modrinth caps a single search at 100. */
const PAGE_SIZE = 20

const RELEASE_BADGE: Record<string, { label: string; className: string }> = {
  release: { label: 'R', className: 'bg-emerald-600' },
  beta: { label: 'B', className: 'bg-amber-600' },
  alpha: { label: 'A', className: 'bg-rose-600' }
}

const RELEASE_TEXT: Record<string, string> = {
  release: '正式版',
  beta: '测试版',
  alpha: '早期测试版'
}

/** `258100000` → `2.58 亿`, `5944` → `5944`. */
function formatCount(value: number): string {
  if (value >= 100_000_000) return `${(value / 100_000_000).toFixed(2)} 亿`
  if (value >= 10_000) return `${(value / 10_000).toFixed(1)} 万`
  return String(value)
}

function formatRelative(iso: string): string {
  if (!iso) return '未知'
  const time = Date.parse(iso)
  if (!Number.isFinite(time)) return '未知'
  const minutes = Math.max(0, Math.round((Date.now() - time) / 60000))
  if (minutes < 60) return `${Math.max(1, minutes)} 分钟前`
  const hours = Math.round(minutes / 60)
  if (hours < 24) return `${hours} 小时前`
  const days = Math.round(hours / 24)
  if (days < 30) return `${days} 天前`
  const months = Math.round(days / 30)
  if (months < 12) return `${months} 个月 ${days - months * 30 > 0 ? `${days - months * 30} 天前` : '前'}`
  const years = Math.round(months / 12)
  return `${years} 年前`
}

/** `["fabric","neoforge"]` + `["1.16.3",…]` → `Fabric / NeoForge 1.16+`. */
function loadersSummary(hit: ContentHit): string {
  const loaders = hit.loaders.filter((loader) => loader !== 'datapack').map((loader) => LOADER_LABEL[loader] ?? loader)
  const oldest = hit.mcVersions[hit.mcVersions.length - 1]
  const parts: string[] = []
  if (loaders.length > 0) parts.push(loaders.join(' / '))
  if (oldest) parts.push(loaders.length > 0 ? `${oldest}+` : oldest)
  return parts.join(' ') || '通用'
}

function tagLabel(tag: string): string {
  return LOADER_LABEL[tag] ?? CATEGORY_OPTIONS.mod.find((item) => item.id === tag)?.label ?? tag
}

interface ResourceBrowserProps {
  kind: ContentKind
  target: LocalVersionInfo | null
  /** Prefill the MC version / loader filters from `target` (version-settings entry). */
  prefill?: boolean
  onError: (message: string) => void
  /** Path of a pack archive dropped on the window, inspected on arrival. */
  pendingPack?: string | ModpackInfo | null
  onPendingPackHandled?: () => void
  /** Called after a pack archive is imported so the launcher can refresh versions. */
  onImported?: (versionId: string) => void
}

export default function ResourceBrowser({
  kind,
  target,
  prefill = false,
  onError,
  pendingPack,
  onPendingPackHandled,
  onImported
}: ResourceBrowserProps) {
  const [nameDraft, setNameDraft] = useState('')
  const [query, setQuery] = useState('')
  const [mcDraft, setMcDraft] = useState('')
  const [loaderDraft, setLoaderDraft] = useState('')
  const [category, setCategory] = useState('')
  const [sort, setSort] = useState('relevance')
  const [source, setSource] = useState<'modrinth' | 'curseforge'>('modrinth')

  const [hits, setHits] = useState<ContentHit[]>([])
  const [total, setTotal] = useState(0)
  const [page, setPage] = useState(1)
  const [loading, setLoading] = useState(false)
  const [mcOptions, setMcOptions] = useState<string[]>([])

  const [expanded, setExpanded] = useState<string | null>(null)
  const [versionsByProject, setVersionsByProject] = useState<Record<string, ContentVersion[]>>({})
  const [versionChip, setVersionChip] = useState('')
  const [loadingVersions, setLoadingVersions] = useState(false)
  const [installingId, setInstallingId] = useState<string | null>(null)
  const [installNote, setInstallNote] = useState<Record<string, string>>({})
  const [autoDeps, setAutoDeps] = useState(true)
  const [plans, setPlans] = useState<Record<string, ContentInstallPlan>>({})
  const [projects, setProjects] = useState<Record<string, ContentProject>>({})
  const [depNotes, setDepNotes] = useState<Record<string, string>>({})
  const [packInfo, setPackInfo] = useState<ModpackInfo | null>(null)
  const [packDest, setPackDest] = useState('')
  const [packName, setPackName] = useState('')
  const [packBusy, setPackBusy] = useState(false)
  const [packResult, setPackResult] = useState<ModpackInstallSummary | null>(null)

  // Shown as a row in the import dialog: index packs always land in their own
  // version folder, fat packs unpack into the picked directory (default .minecraft).
  const packVersionName = packInfo ? packName.trim() || packInfo.name : ''
  const installPath = packInfo
    ? packInfo.kind === 'fat'
      ? packDest.trim() || packInfo.suggestedDest
      : `${packInfo.suggestedDest}\\versions\\${packVersionName}`
    : ''

  const activeMc = mcDraft.trim() || target?.mcVersion || ''
  const pageCount = Math.max(1, Math.ceil(total / PAGE_SIZE))
  // Defaults come from the version the user came from (version settings →
  // “下载 Mod”): the matching MC version and loader are preselected, and
  // “重置条件” returns to exactly these instead of to an empty search.
  const defaultMc = prefill ? target?.mcVersion ?? '' : ''
  const defaultLoader =
    prefill && target?.loader && target.loader.type !== 'vanilla' ? target.loader.type : ''
  const loader = loaderDraft

  // Fill the version dropdown from the game's own manifest (same list as the
  // vanilla download page) so users can browse for a version they have not
  // installed yet.
  useEffect(() => {
    let alive = true
    void (async () => {
      try {
        const [remote, local] = await Promise.all([fetchVersions(false), localVersions()])
        if (!alive) return
        const ids = new Set<string>()
        for (const version of local) ids.add(version.mcVersion)
        for (const version of remote) ids.add(version.id)
        setMcOptions([...ids].sort((a, b) => b.localeCompare(a, undefined, { numeric: true })))
      } catch {
        if (alive) setMcOptions([])
      }
    })()
    return () => {
      alive = false
    }
  }, [])

  const runSearch = useCallback(
    async (
      nextQuery: string,
      nextCategory: string,
      nextSort: string,
      nextMc: string,
      nextPage = 1,
      nextSource: 'modrinth' | 'curseforge' = source
    ) => {
      setLoading(true)
      setQuery(nextQuery)
      try {
        const result = await searchContent({
          kind,
          source: nextSource,
          query: nextQuery,
          mcVersion: nextMc.trim(),
          loader,
          category: nextCategory,
          limit: PAGE_SIZE,
          offset: (nextPage - 1) * PAGE_SIZE,
          sortBy: nextSort
        })
        setHits(result.hits)
        setTotal(result.total)
        setPage(nextPage)
        setExpanded(null)
      } catch (error) {
        const message = error instanceof Error ? error.message : String(error)
        onError(`搜索失败：${message}`)
      } finally {
        setLoading(false)
      }
    },
    [kind, loader, onError]
  )

  // First load + whenever the category tab or target version changes: the
  // target's MC version and loader become the preselected filters.
  useEffect(() => {
    setMcDraft(defaultMc)
    setLoaderDraft(defaultLoader)
    void runSearch(nameDraft, category, sort, defaultMc)
    // Intentionally only re-run for kind/target: the search button drives the rest.
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [kind, target?.id, target?.mcVersion, prefill])

  const reset = () => {
    setNameDraft('')
    setCategory('')
    setSort('relevance')
    // Back to the conditions this page was opened with (usually the version the
    // user came from in 版本设置), not to an unrestricted search.
    setMcDraft(defaultMc)
    setLoaderDraft(defaultLoader)
    void runSearch('', '', 'relevance', defaultMc)
  }

  const openHit = async (hit: ContentHit) => {
    if (expanded === hit.id) {
      setExpanded(null)
      return
    }
    setExpanded(hit.id)
    setVersionChip('')
    if (versionsByProject[hit.id]) {
      const cached = versionsByProject[hit.id][0]
      if (cached) void loadPlan(hit, groupKeyOf(cached, ''), cached)
      return
    }
    setLoadingVersions(true)
    try {
      const list = await contentVersions(hit.id)
      setVersionsByProject((prev) => ({ ...prev, [hit.id]: list }))
      const first = list[0]
      if (first) void loadPlan(hit, groupKeyOf(first, ''), first)
    } catch (error) {
      onError(`读取版本列表失败：${String(error)}`)
    } finally {
      setLoadingVersions(false)
    }
  }

  const install = async (hit: ContentHit, version: ContentVersion) => {
    if (!target) {
      onError('请先在启动页选择一个版本，再安装资源。')
      return
    }
    setInstallingId(version.id)
    setInstallNote((prev) => ({ ...prev, [hit.id]: '正在安装…' }))
    try {
      const result = await contentInstall({
        versionId: target.id,
        projectVersionId: version.id,
        target: KIND_TARGET[kind],
        includeDependencies: autoDeps
      })
      const files = [...(result.installed ?? [])]
      setInstallNote((prev) => ({
        ...prev,
        [hit.id]: `已安装 ${files.length} 个文件到 ${KIND_TARGET[kind]}/${
          files.length > 0 ? `：${files.join('、')}` : ''
        }${autoDeps ? '' : '（未自动装前置）'}`
      }))
    } catch (error) {
      setInstallNote((prev) => ({ ...prev, [hit.id]: `安装失败：${String(error)}` }))
    } finally {
      setInstallingId(null)
    }
  }

  /** `Fabric 26.3` — the PCL-style group label for one file. */
  const groupKeyOf = (version: ContentVersion, chip: string): string => {
    const mc = chip || version.gameVersions[0] || '未知版本'
    const loaderName = version.loaders[0]
      ? (LOADER_LABEL[version.loaders[0]] ?? version.loaders[0])
      : '通用'
    return `${loaderName} ${mc}`
  }

  /** Resolve the dependency list of one (loader + MC) group and cache it. */
  const loadPlan = async (hit: ContentHit, group: string, version: ContentVersion) => {
    const key = `${hit.id}::${group}`
    if (plans[key]) return
    const mcVersion = version.gameVersions[0] ?? activeMc
    try {
      const plan = await contentPlan({ projectVersionId: version.id, mcVersion, loader })
      setPlans((prev) => ({ ...prev, [key]: plan }))
      for (const dep of plan.dependencies) {
        if (projects[dep.projectId]) continue
        void contentProject(dep.projectId)
          .then((project) => setProjects((prev) => ({ ...prev, [dep.projectId]: project })))
          .catch(() => undefined)
      }
    } catch {
      // Dependencies are an optional convenience; the version is still installable.
    }
  }

  /** Install one dependency on its own (the user is doing it by hand). */
  const installDependency = async (projectId: string, versionId: string) => {
    if (!target) {
      onError('请先在启动页选择一个版本，再安装资源。')
      return
    }
    const key = `${projectId}::${versionId}`
    setDepNotes((prev) => ({ ...prev, [key]: '正在安装…' }))
    try {
      const result = await contentInstall({
        versionId: target.id,
        projectVersionId: versionId,
        target: KIND_TARGET[kind],
        includeDependencies: false
      })
      const files = [...(result.installed ?? [])]
      setDepNotes((prev) => ({ ...prev, [key]: `已安装${files.length ? `：${files.join('、')}` : ''}` }))
    } catch (error) {
      setDepNotes((prev) => ({ ...prev, [key]: `安装失败：${String(error)}` }))
    }
  }

  const categories = CATEGORY_OPTIONS[kind] ?? []

  /** Pick a pack archive; inspection decides whether it can be imported. */
  async function onPickPack(folder = false): Promise<void> {
    try {
      const info = folder ? await pickModpackFolder() : await pickModpack()
      if (!info) return
      setPackInfo(info)
      setPackResult(null)
      setPackDest(info.suggestedDest)
      setPackName(info.name || info.fileName.replace(/\.(zip|mrpack|7z)$/i, ''))
    } catch (error) {
      onError(`读取整合包失败：${String(error)}`)
    }
  }

  // A pack dropped on the window arrives either as a path or as an already
  // inspected summary (byte fallback, when Electron cannot give us the path).
  useEffect(() => {
    if (!pendingPack) return
    let alive = true
    void (async () => {
      try {
        const info = typeof pendingPack === 'string' ? await inspectModpack(pendingPack) : pendingPack
        if (!alive) return
        setPackInfo(info)
        setPackResult(null)
        setPackDest(info.suggestedDest)
        setPackName(info.name || info.fileName.replace(/\.(zip|mrpack|7z)$/i, ''))
      } catch (error) {
        if (alive) onError(`读取整合包失败：${String(error)}`)
      } finally {
        if (alive) onPendingPackHandled?.()
      }
    })()
    return () => {
      alive = false
    }
  }, [pendingPack, onError, onPendingPackHandled])

  async function choosePackDest(): Promise<void> {
    try {
      const picked = await pickDirectory('选择存放位置', packDest || packInfo?.suggestedDest)
      if (picked) setPackDest(picked)
    } catch (error) {
      onError(`选择目录失败：${String(error)}`)
    }
  }

  async function onImportPack(): Promise<void> {
    if (!packInfo) return
    // Import runs as a background task (progress lives in the task panel), so the
    // dialog closes right away instead of sitting there until everything is done.
    const request = {
      path: packInfo.path,
      ...(packName.trim() ? { name: packName.trim() } : {}),
      ...(packDest.trim() ? { destDir: packDest.trim() } : {})
    }
    setPackInfo(null)
    setPackResult(null)
    setPackBusy(true)
    try {
      const summary = await installModpack(request)
      setPackResult(summary)
      onImported?.(summary.versionId)
    } catch (error) {
      onError(`导入整合包失败：${String(error)}`)
    } finally {
      setPackBusy(false)
    }
  }

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3">
      {kind === 'modpack' && (
        <section className="card flex flex-wrap items-center justify-between gap-3 p-4">
          <div className="min-w-0">
            <h2 className="text-sm font-semibold text-slate-200">导入整合包</h2>
            <p className="mt-1 text-[11px] leading-relaxed text-slate-400">
              支持 Modrinth <code>.mrpack</code>、CurseForge 导出的 <code>.zip</code>、MultiMC / Prism{' '}
              <code>mmc-pack.json</code>、HMCL 与普通 <code>.minecraft</code> 目录打包的压缩包，以及直接拖进来的
              <b className="text-slate-200">懒人包文件夹</b>或 <code>.7z</code>；识别到加载器会自动先装好对应版本，
              懒人包会让你先选存放位置。
            </p>
          </div>
          <div className="flex shrink-0 gap-2">
            <button className="btn btn-primary" onClick={() => void onPickPack(false)} type="button">
              选择整合包…
            </button>
            <button className="btn" onClick={() => void onPickPack(true)} type="button">
              选择懒人包文件夹…
            </button>
          </div>
        </section>
      )}

      <section className="card space-y-3 p-4">
        <h2 className="text-sm font-semibold text-slate-200">搜索 {KIND_LABEL[kind]}</h2>

        <div className="grid grid-cols-2 gap-x-6 gap-y-3">
          <label className="flex items-center gap-3 text-xs text-slate-400">
            <span className="w-10 shrink-0">名称</span>
            <input
              className="input h-8 flex-1"
              placeholder="留空则按热度浏览"
              value={nameDraft}
              onChange={(event) => setNameDraft(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Enter') void runSearch(nameDraft, category, sort, mcDraft)
              }}
            />
          </label>
          <label className="flex items-center gap-3 text-xs text-slate-400">
            <span className="w-10 shrink-0">来源</span>
            <select
              className="input h-8 flex-1"
              value={source}
              onChange={(event) => {
                const value = event.target.value as 'modrinth' | 'curseforge'
                setSource(value)
                setExpanded(null)
                void runSearch(nameDraft, category, sort, mcDraft, 1, value)
              }}
            >
              <option value="modrinth">Modrinth</option>
              <option value="curseforge">CurseForge</option>
            </select>
          </label>
          <label className="flex items-center gap-3 text-xs text-slate-400">
            <span className="w-10 shrink-0">版本</span>
            <select
              className="input h-8 flex-1"
              value={mcDraft}
              onChange={(event) => {
                const value = event.target.value
                setMcDraft(value)
                void runSearch(nameDraft, category, sort, value)
              }}
            >
              <option value="">全部</option>
              {mcOptions.slice(0, 80).map((version) => (
                <option key={version} value={version}>
                  {version}
                </option>
              ))}
            </select>
          </label>
          <label className="flex items-center gap-3 text-xs text-slate-400">
            <span className="w-10 shrink-0">加载器</span>
            <select
              className="input h-8 flex-1"
              value={loaderDraft}
              onChange={(event) => {
                setLoaderDraft(event.target.value)
                void runSearch(nameDraft, category, sort, mcDraft)
              }}
            >
              <option value="">全部</option>
              {(['fabric', 'quilt', 'forge', 'neoforge'] as const).map((id) => (
                <option key={id} value={id}>
                  {LOADER_LABEL[id]}
                </option>
              ))}
            </select>
          </label>
          <label className="flex items-center gap-3 text-xs text-slate-400">
            <span className="w-10 shrink-0">类型</span>
            <select
              className="input h-8 flex-1"
              value={category}
              onChange={(event) => {
                setCategory(event.target.value)
                void runSearch(nameDraft, event.target.value, sort, mcDraft)
              }}
            >
              <option value="">全部</option>
              {categories.map((item) => (
                <option key={item.id} value={item.id}>
                  {item.label}
                </option>
              ))}
            </select>
          </label>
        </div>

        <div className="flex items-center gap-2">
          <button
            className="btn btn-primary h-8 px-6"
            disabled={loading}
            onClick={() => void runSearch(nameDraft, category, sort, mcDraft)}
          >
            {loading ? '搜索中…' : '搜索'}
          </button>
          <button className="btn h-8 px-6" onClick={reset}>
            重置条件
          </button>
          <span className="ml-auto text-[11px] text-slate-500">
            共 {total} 个结果 · 第 {page} / {pageCount} 页
          </span>
          <button
            className="btn h-8 px-3"
            disabled={page <= 1 || loading}
            onClick={() => void runSearch(query, category, sort, mcDraft, page - 1)}
          >
            上一页
          </button>
          <button
            className="btn h-8 px-3"
            disabled={page >= pageCount || loading}
            onClick={() => void runSearch(query, category, sort, mcDraft, page + 1)}
          >
            下一页
          </button>
        </div>
      </section>

      <div className="relative flex min-h-0 flex-1 flex-col">
        {loading && (
          <div className="absolute inset-0 z-10 grid place-items-center rounded-lg bg-ink-950/70 backdrop-blur-[2px]">
            <div className="card-enter rounded-xl border border-ink-700 bg-ink-900/95 px-10 py-6 shadow-2xl">
              <ZombieLoader
                label={`正在搜索 ${KIND_LABEL[kind]}…`}
                hint="可以先填名字或选版本，缩小搜索范围"
              />
            </div>
          </div>
        )}
        <div className="min-h-0 flex-1 space-y-2 overflow-y-auto pr-1">
          {hits.length === 0 && !loading && (
          <div className="rounded-lg border border-ink-800 bg-ink-900 p-6 text-center text-xs text-slate-500">
            没有找到匹配的 {KIND_LABEL[kind]}。
            {source === 'curseforge' && (
              <div className="mt-2 text-[11px] text-slate-500">
                CurseForge 需要先在「设置 → 下载 → 社区资源」填入 API Key，再去搜。
              </div>
            )}
          </div>
        )}

        {hits.map((hit) => {
          const open = expanded === hit.id
          const versions = versionsByProject[hit.id] ?? []
          const chips = hit.mcVersions.filter((version) => !/-/.test(version)).slice(0, 10)
          const chipFiltered = versionChip
            ? versions.filter((version) => version.gameVersions.includes(versionChip))
            : versions
          const groups = chipFiltered.reduce<Record<string, ContentVersion[]>>((acc, version) => {
            const key = groupKeyOf(version, versionChip)
            acc[key] = [...(acc[key] ?? []), version]
            return acc
          }, {})
          const groupKeys = Object.keys(groups).sort((a, b) => {
            const mcOf = (key: string): string => key.split(' ').slice(1).join(' ')
            return compareMcVersions(mcOf(a), mcOf(b)) || a.localeCompare(b)
          })

          return (
            <article
              key={hit.id}
              className={`overflow-hidden rounded-lg border bg-ink-900 ${
                open ? 'border-accent-dim' : 'border-ink-700'
              }`}
            >
              <button
                className="flex w-full items-start gap-3 p-3 text-left transition-colors hover:bg-ink-850"
                onClick={() => void openHit(hit)}
              >
                {hit.iconUrl ? (
                  <img
                    src={hit.iconUrl}
                    alt=""
                    className="h-10 w-10 shrink-0 rounded-md bg-ink-850 object-cover"
                  />
                ) : (
                  <div className="h-10 w-10 shrink-0 rounded-md bg-ink-850" />
                )}
                <div className="min-w-0 flex-1">
                  <div className="flex items-baseline gap-2">
                    <span className="truncate text-sm font-medium text-slate-100">{hit.title}</span>
                    <span className="shrink-0 truncate text-[11px] text-slate-500">| {hit.slug}</span>
                  </div>
                  <div className="truncate text-[11px] text-slate-500">
                    {hit.categories
                      .filter((tag) => !LOADER_LABEL[tag])
                      .slice(0, 5)
                      .map(tagLabel)
                      .join(' ')}
                  </div>
                  <p className="line-clamp-2 text-xs text-slate-400">{hit.description}</p>
                  <div className="mt-1 flex flex-wrap items-center gap-x-4 gap-y-1 text-[11px] text-slate-500">
                    <span className="flex items-center gap-1">
                      <IconLayers className="h-3 w-3" />
                      {loadersSummary(hit)}
                    </span>
                    <span className="flex items-center gap-1">
                      <IconDownload className="h-3 w-3" />
                      {formatCount(hit.downloads)}
                    </span>
                    <span className="flex items-center gap-1">
                      <IconClock className="h-3 w-3" />
                      {formatRelative(hit.updated)}
                    </span>
                    <span>Modrinth</span>
                  </div>
                </div>
              </button>

              {open && (
                <div className="space-y-3 border-t border-ink-800 p-3">
                  <div className="flex flex-wrap items-center gap-2">
                    <button
                      className="btn h-7 px-3 text-[11px]"
                      onClick={() =>
                        void openUrl(`https://modrinth.com/${kind === 'mod' ? 'mod' : kind}/${hit.slug}`)
                      }
                    >
                      转到 Modrinth
                    </button>
                    <button
                      className="btn h-7 px-3 text-[11px]"
                      title="在 MC 百科搜索这个模组的词条"
                      onClick={() =>
                        void openUrl(`https://www.mcmod.cn/s?key=${encodeURIComponent(hit.title)}&site=all&filter=0`)
                      }
                    >
                      转到 MC 百科
                    </button>
                    <button
                      className="btn h-7 px-3 text-[11px]"
                      onClick={() => void navigator.clipboard.writeText(hit.title)}
                    >
                      复制名称
                    </button>
                    <label
                      className="flex items-center gap-1 text-[11px] text-slate-400"
                      title="关掉之后只装本体，前置在下面「前置资源」里自己点安装"
                    >
                      <input
                        type="checkbox"
                        checked={autoDeps}
                        onChange={(event) => setAutoDeps(event.target.checked)}
                      />
                      自动安装前置
                    </label>
                    {installNote[hit.id] && (
                      <span className="text-[11px] text-emerald-400">{installNote[hit.id]}</span>
                    )}
                  </div>

                  <div className="flex flex-wrap items-center gap-1">
                    <button
                      className={`rounded px-2 py-0.5 text-[11px] ${
                        versionChip === ''
                          ? 'bg-accent-dim text-ink-950'
                          : 'border border-ink-700 text-slate-400 hover:text-slate-200'
                      }`}
                      onClick={() => {
                        setVersionChip('')
                        const list = versionsByProject[hit.id] ?? []
                        if (list[0]) void loadPlan(hit, groupKeyOf(list[0], ''), list[0])
                      }}
                    >
                      全部
                    </button>
                    {chips.map((version) => (
                      <button
                        key={version}
                        className={`rounded px-2 py-0.5 text-[11px] ${
                          versionChip === version
                            ? 'bg-accent-dim text-ink-950'
                            : 'border border-ink-700 text-slate-400 hover:text-slate-200'
                        }`}
                        onClick={() => {
                          setVersionChip(version)
                          const first = (versionsByProject[hit.id] ?? []).find((entry) =>
                            entry.gameVersions.includes(version)
                          )
                          if (first) void loadPlan(hit, groupKeyOf(first, version), first)
                        }}
                      >
                        {version}
                      </button>
                    ))}
                  </div>

                  {loadingVersions && <div className="text-[11px] text-slate-500">读取版本列表…</div>}

                  {!loadingVersions &&
                    groupKeys.map((group, groupIndex) => {
                      const groupVersions = groups[group] ?? []
                      const first = groupVersions[0]
                      const plan = plans[`${hit.id}::${group}`]
                      return (
                        <details
                          key={group}
                          open={groupIndex === 0}
                          className="rounded border border-ink-800 bg-ink-950"
                          onToggle={(event) => {
                            if (event.currentTarget.open && first) void loadPlan(hit, group, first)
                          }}
                        >
                          <summary className="cursor-pointer px-3 py-2 text-xs text-slate-300">
                            {group}
                          </summary>

                          {plan && plan.dependencies.length > 0 && (
                            <div className="mx-2 mb-2 rounded border border-ink-800 bg-ink-900 p-2">
                              <div className="mb-1 text-[11px] text-slate-400">前置资源</div>
                              <div className="space-y-1">
                                {plan.dependencies.map((dep) => {
                                  const project = projects[dep.projectId]
                                  const noteKey = `${dep.projectId}::${dep.versionId}`
                                  return (
                                    <div
                                      key={dep.versionId}
                                      className="flex items-center gap-2 rounded border border-ink-800 bg-ink-950 px-2 py-1.5"
                                    >
                                      {project?.iconUrl ? (
                                        <img
                                          src={project.iconUrl}
                                          alt=""
                                          className="h-8 w-8 shrink-0 rounded bg-ink-850 object-cover"
                                        />
                                      ) : (
                                        <div className="h-8 w-8 shrink-0 rounded bg-ink-850" />
                                      )}
                                      <div className="min-w-0 flex-1">
                                        <div className="truncate text-xs text-slate-200">
                                          {project?.title ?? dep.title}
                                          {project?.slug && (
                                            <span className="text-[11px] text-slate-500"> | {project.slug}</span>
                                          )}
                                        </div>
                                        <div className="truncate text-[11px] text-slate-500">
                                          {dep.versionNumber}，{dep.fileName}，{(dep.size / 1024 / 1024).toFixed(1)} MB
                                          {project ? `，下载 ${formatCount(project.downloads)} 次` : ''}
                                          {depNotes[noteKey] ? ` · ${depNotes[noteKey]}` : ''}
                                        </div>
                                      </div>
                                      <button
                                        className="btn h-7 shrink-0 px-3 text-[11px]"
                                        disabled={!target}
                                        onClick={() => void installDependency(dep.projectId, dep.versionId)}
                                        title={target ? '只安装这个前置' : '请先在启动页选择版本'}
                                      >
                                        安装前置
                                      </button>
                                    </div>
                                  )
                                })}
                              </div>
                            </div>
                          )}

                          <div className="space-y-1 px-2 pb-2">
                            {groupVersions.map((version) => {
                              const badge = RELEASE_BADGE[version.releaseType] ?? RELEASE_BADGE.release
                              return (
                                <div
                                  key={version.id}
                                  className="flex items-center gap-2 rounded border border-ink-800 bg-ink-900 px-2 py-1.5"
                                >
                                  <span
                                    className={`flex h-6 w-6 shrink-0 items-center justify-center rounded text-[11px] font-semibold text-white ${badge.className}`}
                                  >
                                    {badge.label}
                                  </span>
                                  <div className="min-w-0 flex-1">
                                    <div className="truncate text-xs text-slate-200">
                                      {hit.title} {version.versionNumber} for {group}
                                    </div>
                                    <div className="truncate text-[11px] text-slate-500">
                                      {(version.loaders[0] &&
                                        (LOADER_LABEL[version.loaders[0]] ?? version.loaders[0])) ||
                                        '通用'}
                                      ，{version.fileName}，下载 {formatCount(version.downloads)} 次，更新于{' '}
                                      {formatRelative(version.datePublished)}
                                      {version.releaseType !== 'release'
                                        ? `，${RELEASE_TEXT[version.releaseType] ?? '测试版'}`
                                        : ''}
                                    </div>
                                  </div>
                                  <button
                                    className="btn btn-primary h-7 shrink-0 px-3 text-[11px]"
                                    disabled={installingId === version.id || !target}
                                    onClick={() => void install(hit, version)}
                                    title={target ? '' : '请先在启动页选择版本'}
                                  >
                                    {installingId === version.id ? '安装中…' : '安装'}
                                  </button>
                                </div>
                              )
                            })}
                          </div>
                        </details>
                      )
                    })}

                  {!loadingVersions && chipFiltered.length === 0 && (
                    <div className="text-[11px] text-slate-500">这个筛选条件下没有版本。</div>
                  )}
                </div>
              )}
            </article>
          )
        })}
        </div>
      </div>

      {packInfo && (
        <div className="fixed inset-0 z-50 flex items-center justify-center bg-black/70 p-6" role="dialog">
          <div className="card w-full max-w-xl space-y-3 border-2 border-accent-dim p-5">
            <div className="flex items-start justify-between gap-4">
              <div className="min-w-0">
                <h3 className="text-sm font-semibold text-slate-100">导入整合包</h3>
                <p className="truncate text-[11px] text-slate-500">{packInfo.fileName}</p>
              </div>
              <span className="shrink-0 rounded bg-ink-800 px-2 py-0.5 text-[10px] text-slate-300">
                {{ modrinth: 'Modrinth', curseforge: 'CurseForge', multimc: 'MultiMC / Prism', hmcl: 'HMCL', generic: '通用压缩包' }[packInfo.format]}
              </span>
            </div>

            <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-1 text-[11px]">
              <dt className="text-slate-500">整合包名</dt>
              <dd className="text-slate-200">{packInfo.name}</dd>
              <dt className="text-slate-500">Minecraft</dt>
              <dd className="text-slate-200">{packInfo.mcVersion ?? '未识别'}</dd>
              <dt className="text-slate-500">加载器</dt>
              <dd className="text-slate-200">
                {packInfo.loader ? `${LOADER_LABEL[packInfo.loader.type] ?? packInfo.loader.type} ${packInfo.loader.version}` : '无（原版）'}
              </dd>
              <dt className="text-slate-500">文件</dt>
              <dd className="text-slate-200">
                {packInfo.kind === 'fat' ? (
                  <>
                    整包导入（懒人包）
                    {packInfo.shippedVersion ? (
                      <span className="text-slate-500"> · 自带版本 {packInfo.shippedVersion}</span>
                    ) : (
                      <span className="text-amber-400"> · 包里没有版本 JSON，会先下载本体</span>
                    )}
                  </>
                ) : (
                  <>
                    {packInfo.fileCount} 个下载项
                    {packInfo.unresolvedCount > 0 && (
                      <span className="text-amber-400">（{packInfo.unresolvedCount} 个没能解析地址）</span>
                    )}
                  </>
                )}
              </dd>
              {packInfo.overrideDirs.length > 0 && (
                <>
                  <dt className="text-slate-500">覆盖目录</dt>
                  <dd className="text-slate-300">{packInfo.overrideDirs.join('、')}</dd>
                </>
              )}
              <dt className="text-slate-500">安装位置</dt>
              <dd className="flex min-w-0 items-center gap-2">
                <span className="min-w-0 flex-1 truncate text-slate-200" title={installPath}>
                  {installPath}
                </span>
                {packInfo.kind === 'fat' && (
                  <button className="btn shrink-0" onClick={() => void choosePackDest()} type="button">
                    选择…
                  </button>
                )}
              </dd>
            </dl>

            {packInfo.warnings.length > 0 && (
              <ul className="space-y-1 rounded border border-amber-800/60 bg-amber-950/30 p-2 text-[11px] text-amber-300">
                {packInfo.warnings.map((warning) => (
                  <li key={warning}>· {warning}</li>
                ))}
              </ul>
            )}

            <label className="flex items-center gap-3 text-xs text-slate-400">
              <span className="w-20 shrink-0">版本名</span>
              <input
                className="input min-w-0 flex-1"
                maxLength={64}
                onChange={(event) => setPackName(event.target.value)}
                placeholder={packInfo.name}
                value={packName}
              />
            </label>

            {packResult && (
              <div className="rounded border border-ink-700 bg-ink-850 p-2 text-[11px] text-slate-300">
                <div className="text-emerald-400">已导入：{packResult.name}</div>
                <div className="text-slate-500">
                  版本 {packResult.versionId} · {packResult.installedFiles} 个文件
                  {packResult.failedFiles > 0 && `，${packResult.failedFiles} 个失败`}
                  {packResult.unresolved.length > 0 && `，${packResult.unresolved.length} 个未解析`}
                </div>
              </div>
            )}

            <div className="flex justify-end gap-2 pt-1">
              <button className="btn" onClick={() => { setPackInfo(null); setPackResult(null) }} type="button">
                {packResult ? '关闭' : '取消'}
              </button>
              {!packResult && (
                <button
                  className="btn btn-primary"
                  disabled={packBusy || (!packInfo.mcVersion && !packInfo.shippedVersion)}
                  onClick={() => void onImportPack()}
                  type="button"
                >
                  {packBusy ? '导入中…' : '开始导入'}
                </button>
              )}
            </div>
          </div>
        </div>
      )}
    </div>
  )
}
