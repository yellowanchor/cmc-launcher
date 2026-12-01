import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import * as cmc from './lib/api'
import VersionSettings from './components/VersionSettings'
import { MemoryCard } from './components/MemoryCard'
import {
  IconCloud,
  IconCube,
  IconDownload,
  IconLayers,
  IconMore,
  IconPlay,
  IconSettings,
  IconSparkle
} from './components/Icons'
import { TaskCenter, taskPercent } from './components/TaskCenter'
import { VanillaDownload } from './components/VanillaDownload'
import { VersionPicker } from './components/VersionPicker'
import ResourceBrowser from './components/ResourceBrowser'
import { ResizeHandles } from './components/ResizeHandles'
import AccountDialog from './components/AccountDialog'
import { IconPlug, IconPortrait, IconShield } from './components/Icons'
import { ConfirmDialog } from './components/ConfirmDialog'
import { ComponentSlot } from './components/ComponentSlot'
import { AiSettingsCard } from './components/AiSettingsCard'
import { HelpCard } from './components/HelpCard'
import { AiReportDialog } from './components/AiReportDialog'
import { VersionIcon } from './components/LoaderIcons'
import { builtinIconMap, fallbackIconUrl } from './lib/builtinIcons'
import { remoteAvatarUrl } from './lib/avatar'
import SkinAvatar from './components/SkinAvatar'
import {
  GC_MODES,
  GC_MODE_DESCRIPTIONS,
  GC_MODE_LABELS,
  describeGcEngine,
  pickGcEngine
} from '@shared/gc'
import { LOADER_LABELS } from '@shared/loaders'
import type { AiEvent } from '@shared/ai'
import type {
  AccountsView,
  AiReportMeta,
  ContentKind,
  JavaCandidate,
  LaunchStateView,
  LoaderType,
  LoaderVersionInfo,
  LocalVersionInfo,
  LogLine,
  ModpackInfo,
  Progress,
  Settings,
  TaskView,
  VersionSummary
} from './lib/api'

const LS_USER = 'cmc.username'
/** Remembered version selection so 启动游戏 never silently falls back to vanilla. */
const LS_VERSION = 'cmc.versionId'

type Tab = 'play' | 'download' | 'settings' | 'more' | 'cloud' | 'ai'

/** 0.0.1 内测版先不暴露云存档（代码与 IPC 仍在，只是没有入口）。 */
const SHOW_CLOUD = false

const DEFAULT_DOWNLOAD: Settings['download'] = {
  source: 'official-first',
  versionSource: 'official-first',
  concurrency: 12,
  timeoutMs: 20000,
  speedLimitKb: 0
}

const SETTINGS_TABS = [
  { id: 'start', label: '启动', icon: IconPlay },
  { id: 'look', label: '个性化', icon: IconLayers },
  { id: 'download', label: '下载', icon: IconDownload },
  { id: 'network', label: '网络', icon: IconCloud },
  { id: 'misc', label: '其他', icon: IconMore }
] as const

const COMMUNITY_CATEGORIES: Array<{ id: ContentKind; label: string }> = [
  { id: 'mod', label: 'Mod' },
  { id: 'modpack', label: '整合包' },
  { id: 'datapack', label: '数据包' },
  { id: 'resourcepack', label: '资源包' },
  { id: 'shader', label: '光影包' }
]

const LOADER_LABEL: Record<string, string> = LOADER_LABELS

const ACCOUNT_LABEL: Record<string, string> = {
  offline: '离线',
  msa: '正版',
  authlib: '皮肤站'
}

/** Home account card tabs, mirroring PCL's 正版 / 离线 / 皮肤站 switch. */
const ACCOUNT_TABS: Array<{ id: 'msa' | 'offline' | 'authlib'; label: string }> = [
  { id: 'msa', label: '正版' },
  { id: 'offline', label: '离线' },
  { id: 'authlib', label: '皮肤站' }
]

export default function App(): React.JSX.Element {
  const [tab, setTab] = useState<Tab>('play')
  /** When set, the left column shows that version's settings instead of a tab. */
  const [versionView, setVersionView] = useState<string | null>(null)
  const [username, setUsername] = useState(() => localStorage.getItem(LS_USER) ?? 'Steve')
  const [dataRoot, setDataRoot] = useState('')
  const [minecraftDir, setMinecraftDir] = useState('')
  const [appVersion, setAppVersion] = useState('')
  const [electronVersion, setElectronVersion] = useState('')
  const [accountView, setAccountView] = useState<AccountsView | null>(null)
  /** Cached offline skins per account id, so the home avatar shows the real face. */
  const [accountSkins, setAccountSkins] = useState<Record<string, string | null>>({})
  const [addingAccount, setAddingAccount] = useState(false)
  /** Which account type the home card is showing; the list under it is filtered by this. */
  const [accountTab, setAccountTab] = useState<'msa' | 'offline' | 'authlib'>('offline')
  const [accountDialog, setAccountDialog] = useState<'skin' | 'rename' | 'switch' | null>(null)
  const [wallpaper, setWallpaper] = useState<string | null>(null)
  const [javas, setJavas] = useState<JavaCandidate[]>([])
  const [settings, setSettings] = useState<Settings | null>(null)
  const [progress, setProgress] = useState<Progress | null>(null)
  const [logs, setLogs] = useState<LogLine[]>([])
  const [launch, setLaunch] = useState<LaunchStateView>({ status: 'idle' })
  const [busy, setBusy] = useState<null | 'install' | 'launch'>(null)
  /** Download page: left column is one button, the right area shows the form. */
  const [downloadOpen, setDownloadOpen] = useState(false)
  const [downloadView, setDownloadView] = useState<'form' | 'tasks'>('form')
  /** `vanilla` is the installer page; everything else renders the resource browser. */
  const [downloadCategory, setDownloadCategory] = useState<'vanilla' | ContentKind>('vanilla')
  /** Only the version-settings shortcuts prefill MC version / loader filters. */
  const [resourcePrefill, setResourcePrefill] = useState(false)
  const [settingsSection, setSettingsSection] = useState<'start' | 'look' | 'download' | 'network' | 'misc'>('start')
  /** A pack archive dropped onto the window, handed to the import dialog. */
  const [pendingPack, setPendingPack] = useState<string | ModpackInfo | null>(null)
  /** True while a file is being dragged over the window (shows the drop hint). */
  const [draggingFile, setDraggingFile] = useState(false)
  const [tasks, setTasks] = useState<TaskView[]>([])
  const [error, setError] = useState<string | null>(null)

  // API helpers (opening folders, copying paths) cannot reach the App's state
  // directly; they broadcast on this channel instead of failing silently.
  useEffect(() => {
    const onError = (event: Event): void => {
      const detail = (event as CustomEvent<string>).detail
      if (typeof detail === 'string' && detail.length > 0) setError(detail)
    }
    window.addEventListener('cmc:error', onError)
    return () => window.removeEventListener('cmc:error', onError)
  }, [])
  const [curseKeyDraft, setCurseKeyDraft] = useState('')
  const [testingCurseKey, setTestingCurseKey] = useState(false)
  const [curseStatus, setCurseStatus] = useState<{ tone: 'ok' | 'bad'; text: string } | null>(null)
  /** Live log panel visibility (persisted as settings.showLogPanel, default off). */
  const [showLog, setShowLog] = useState(false)
  /**
   * Right-hand column: the download page always needs it, everything else only
   * when the log panel is switched on (更多 → 功能显示).
   */
  /** Seed for the player head: real uuid when we have one, else the account id. */
  const currentAccount = accountView?.accounts.find((entry) => entry.id === accountView.current) ?? null
  const currentAccountKey = currentAccount?.uuid || currentAccount?.id || 'offline'
  /**
   * Reload the cached skins whenever the account list or the skin popup changes;
   * the avatar is drawn from the account's own texture instead of a hash.
   */
  const accountDialogOpen = accountDialog
  useEffect(() => {
    if (!accountView) return
    let alive = true
    void cmc
      .accountSkins()
      .then((map) => {
        if (alive) setAccountSkins(map)
      })
      .catch(() => {
        /* skins are cosmetic; never block the home page */
      })
    return () => {
      alive = false
    }
  }, [accountView, accountDialogOpen])

  /**
   * The account rendered by the home card: the current one when it matches the
   * active tab, otherwise the first saved account of that type.
   */
  const shownAccount =
    accountView?.accounts.find((entry) => entry.type === accountTab && entry.id === accountView.current) ??
    accountView?.accounts.find((entry) => entry.type === accountTab) ??
    null

  // Errors are transient notifications here, not a state the user has to clear.
  useEffect(() => {
    if (!error) return
    const timer = window.setTimeout(() => setError(null), 2600)
    return () => window.clearTimeout(timer)
  }, [error])
  /** AI crash analysis: last event, live stream, open report, counters. */
  const [aiEnabled, setAiEnabled] = useState(false)
  const [aiReportCount, setAiReportCount] = useState(0)
  const [aiEvent, setAiEvent] = useState<AiEvent | null>(null)
  const [aiStream, setAiStream] = useState('')
  const [aiReportId, setAiReportId] = useState<string | null>(null)
  const [aiRunning, setAiRunning] = useState(false)
  /** Metadata of stored reports, shown on the AI tab. */
  const [aiReports, setAiReports] = useState<AiReportMeta[]>([])
  const logRef = useRef<HTMLDivElement>(null)

  /** Plain-text mirror of the log panel, for 复制 / 导出. */
  const logText = useCallback(
    (): string => logs.map((line) => `${(line.time ?? '').slice(11, 19)} ${line.text}`.trim()).join('\n'),
    [logs]
  )

  // Home screen: only what is installed locally (PCL-style), no remote list.
  const [local, setLocal] = useState<LocalVersionInfo[]>([])
  const [selectedLocal, setSelectedLocal] = useState(() => localStorage.getItem(LS_VERSION) ?? '')

  // Download page: remote vanilla versions + loader choice.
  const [remote, setRemote] = useState<VersionSummary[]>([])
  const [targetVersion, setTargetVersion] = useState('')
  const [loaderType, setLoaderType] = useState('vanilla')
  const [loaderList, setLoaderList] = useState<LoaderVersionInfo[]>([])
  const [selectedLoader, setSelectedLoader] = useState('')
  /** Optional player-facing name for the version being installed. */
  const [versionName, setVersionName] = useState('')

  const refreshLocal = useCallback(async () => {
    try {
      const list = await cmc.localVersions()
      setLocal(list)
      // Prefer the remembered pick, then the most recently installed version —
      // list[0] is simply the newest Minecraft version, often plain vanilla.
      setSelectedLocal((prev) => {
        if (prev && list.some((v) => v.id === prev)) return prev
        const newest = [...list]
          .filter((v) => v.installed)
          .sort((a, b) => (b.installedAt ?? '').localeCompare(a.installedAt ?? ''))[0]
        return newest?.id ?? list[0]?.id ?? ''
      })
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  const refreshJavas = useCallback(async (force = false) => {
    try {
      setJavas(await cmc.javaList(force))
    } catch {
      /* java scan is best effort */
    }
  }, [])

  // Dropping a pack archive anywhere in the window opens the import dialog.
  useEffect(() => {
    const onDragOver = (event: DragEvent): void => {
      const types = event.dataTransfer?.types
      if (!types || !Array.from(types).includes('Files')) return
      // Without preventDefault the browser navigates to the file instead of
      // letting us read it, which looks like "drop does nothing".
      event.preventDefault()
      if (event.dataTransfer) event.dataTransfer.dropEffect = 'copy'
      setDraggingFile(true)
    }
    const onDragLeave = (event: DragEvent): void => {
      if (event.relatedTarget === null) setDraggingFile(false)
    }
    const onDrop = async (event: DragEvent): Promise<void> => {
      setDraggingFile(false)
      event.preventDefault()
      const file = event.dataTransfer?.files?.[0]
      if (!file) {
        // Some shell integrations hand over a plain path instead of Files.
        const text = event.dataTransfer?.getData('text/uri-list') || event.dataTransfer?.getData('text/plain')
        cmc.clientLog(`拖放：收不到文件（text=${text ? text.slice(0, 200) : '空'}）`)
        if (text) {
          const guess = decodeURIComponent(text.replace(/^file:\/\//i, '')).replace(/^\/([a-zA-Z]:)/, '$1')
          if (guess) {
            try {
              const info = await cmc.inspectModpack(guess)
              setPendingPack(info)
              setTab('download')
              setDownloadOpen(true)
              setDownloadView('form')
              setDownloadCategory('modpack')
              return
            } catch (error) {
              cmc.clientLog(`拖放：按文本路径识别失败 ${String(error)}`, 'stderr')
            }
          }
        }
        setError('拖进来的东西读取不到路径，请改用「选择整合包…」或「选择懒人包文件夹…」。')
        return
      }
      const looksArchive = /\.(zip|mrpack|7z)$/i.test(file.name)
      const looksFolder = file.size === 0 && !file.type
      if (!looksArchive && !looksFolder) {
        cmc.clientLog(`拖放：不支持的扩展名 ${file.name}`)
        setError('只支持拖入 .zip / .mrpack / .7z 整合包，或直接拖入懒人包文件夹。')
        return
      }
      setBusy('install')
      try {
        // Electron 32 removed File.path; ask the preload for the real path and
        // fall back to shipping the bytes when that comes back empty.
        const path = cmc.getPathForFile(file)
        cmc.clientLog(`拖放：${file.name}（${file.size} 字节，类型 ${file.type || '无'}，路径${path ? `可用：${path}` : '为空'}）`)
        // A folder has no bytes worth reading, so it must go through the path.
        const info = path
          ? await cmc.inspectModpack(path)
          : looksFolder
            ? await (async () => {
                throw new Error('拖入的文件夹读不到路径，请用「选择懒人包文件夹…」按钮。')
              })()
            : await cmc.stageModpackFile(file, (done, total) => {
                cmc.clientLog(`拖放：正在暂存 ${file.name} ${Math.round((done / total) * 100)}%`)
              })
        cmc.clientLog(
          `拖放：识别为 ${info.format}（${info.kind === 'fat' ? '懒人包' : '索引包'}）${info.mcVersion ? ` / Minecraft ${info.mcVersion}` : ''}`
        )
        setPendingPack(info)
        setTab('download')
        setDownloadOpen(true)
        setDownloadView('form')
        setDownloadCategory('modpack')
      } catch (error) {
        cmc.clientLog(`拖放失败：${String(error)}`, 'stderr')
        setError(errText(error))
      } finally {
        setBusy(null)
      }
    }
    window.addEventListener('dragover', onDragOver)
    window.addEventListener('dragleave', onDragLeave)
    window.addEventListener('drop', onDrop)
    return () => {
      window.removeEventListener('dragover', onDragOver)
      window.removeEventListener('dragleave', onDragLeave)
      window.removeEventListener('drop', onDrop)
    }
  }, [])

  useEffect(() => {
    void (async () => {
      try {
        const info = await cmc.appInfo()
        setDataRoot(info.dataRoot)
        setMinecraftDir(info.gameDir)
        setAppVersion(info.version)
        setElectronVersion(info.electron)
      } catch {
        /* ignore */
      }
      try {
        setWallpaper(await cmc.appearance.backgroundData())
      } catch {
        /* no custom wallpaper */
      }
      try {
        const loaded = await cmc.settings.get()
        setSettings(loaded)
        setShowLog(loaded.showLogPanel === true)
      } catch {
        /* settings are optional at boot */
      }
      try {
        const view = await cmc.accounts.list()
        setAccountView(view)
        const current = view.accounts.find((a) => a.id === view.current)
        if (current) setUsername(current.name)
      } catch {
        /* accounts are optional at boot */
      }
      try {
        setRemote(await cmc.versions(true))
      } catch (e) {
        setError(errText(e))
      }
      await refreshLocal()
      await refreshJavas()
    })()
  }, [refreshJavas, refreshLocal])

  useEffect(() => {
    const offProgress = cmc.on.progress((p) => setProgress(p))
    const offLog = cmc.on.log((line) => setLogs((prev) => [...prev.slice(-900), line]))
    const offLaunch = cmc.on.launch((state) => {
      setLaunch(state)
      if (state.status === 'preparing' || state.status === 'running') void refreshJavas(true)
      if (state.status === 'exited' || state.status === 'crashed') void refreshLocal()
    })
    const offTasks = cmc.on.tasks((list) => setTasks(list))
    const offAi = cmc.on.ai((event) => {
      setAiEvent(event)
      if (event.phase === 'sending') {
        setAiRunning(true)
        setAiStream('')
      } else if (event.phase === 'receiving') {
        setAiStream((prev) => prev + (event.chunk ?? ''))
      } else if (event.phase === 'done') {
        setAiRunning(false)
        if (event.reportId) setAiReportId(event.reportId)
        void cmc.ai.config().then((view) => {
          setAiEnabled(view.config.enabled)
          setAiReportCount(view.reports)
        }).catch(() => undefined)
      } else if (event.phase === 'failed') {
        setAiRunning(false)
      }
    })
    void cmc.tasks
      .list()
      .then(setTasks)
      .catch(() => undefined)
    void cmc.ai
      .config()
      .then((view) => {
        setAiEnabled(view.config.enabled)
        setAiReportCount(view.reports)
      })
      .catch(() => undefined)
    return () => {
      offProgress()
      offLog()
      offLaunch()
      offTasks()
      offAi()
    }
  }, [refreshJavas, refreshLocal])

  useEffect(() => {
    logRef.current?.scrollTo({ top: logRef.current.scrollHeight })
  }, [logs])

  const latestRelease = useMemo(() => remote.find((v) => v.type === 'release')?.id ?? '', [remote])
  useEffect(() => {
    if (!targetVersion && latestRelease) setTargetVersion(latestRelease)
  }, [latestRelease, targetVersion])

  // Loader builds follow the selected Minecraft version.
  useEffect(() => {
    if (loaderType === 'vanilla' || !targetVersion) {
      setLoaderList([])
      setSelectedLoader('')
      return
    }
    let cancelled = false
    void (async () => {
      try {
        const list = await cmc.loaderVersions(loaderType, targetVersion)
        if (cancelled) return
        setLoaderList(list)
        setSelectedLoader(list[0]?.version ?? '')
      } catch (e) {
        if (!cancelled) setError(errText(e))
      }
    })()
    return () => {
      cancelled = true
    }
  }, [loaderType, targetVersion])

  const current = useMemo(() => local.find((v) => v.id === selectedLocal) ?? null, [local, selectedLocal])
  const [versionIcons, setVersionIcons] = useState<Record<string, string | null>>({})
  const [builtinIcons, setBuiltinIcons] = useState<Record<string, string>>({})
  /** Version the player asked to delete — the red dialog is open while set. */
  const [confirmDelete, setConfirmDelete] = useState<LocalVersionInfo | null>(null)
  const [deleting, setDeleting] = useState(false)

  useEffect(() => {
    let cancelled = false
    void builtinIconMap().then((map) => {
      if (!cancelled) setBuiltinIcons(map)
    })
    return () => {
      cancelled = true
    }
  }, [])

  // Custom icons of every installed version, as data URLs (the renderer is a web
  // page and cannot read `file://` paths). Re-fetched whenever the list changes
  // so a freshly picked icon shows up immediately.
  useEffect(() => {
    let cancelled = false
    if (local.length === 0) {
      setVersionIcons({})
      return
    }
    void (async () => {
      const entries = await Promise.all(
        local.map(async (version) => {
          const url = await cmc.versionIcon(version.id).catch(() => null)
          return [version.id, url ?? null] as const
        })
      )
      if (!cancelled) setVersionIcons(Object.fromEntries(entries))
    })()
    return () => {
      cancelled = true
    }
  }, [local])

  // Downloads in flight drive the floating button; finished jobs stay listed on
  // the task page but must not keep the button around.
  const runningTasks = useMemo(() => tasks.filter((task) => task.status === 'running').length, [tasks])
  const activeTaskPercent = useMemo(() => {
    const active = tasks.filter((task) => task.status === 'running')
    if (active.length === 0) return null
    return active.reduce((sum, task) => sum + taskPercent(task), 0) / active.length
  }, [tasks])
  const showingTasks = tab === 'download' && downloadOpen && downloadView === 'tasks'

  const running = launch.status === 'running'
  const percent = progress && progress.total > 0 ? Math.min(100, (progress.done / progress.total) * 100) : 0

  /**
   * Jump to the resource center with one category preselected. Used by the
   * version settings pages (“下载 Mod / 资源包 / 光影 / 数据包” buttons).
   */
  const openResource = useCallback((kind: ContentKind) => {
    setVersionView(null)
    setTab('download')
    setDownloadCategory(kind)
    setResourcePrefill(true)
    setDownloadOpen(true)
    setDownloadView('form')
  }, [])

  const onInstall = useCallback(async () => {
    if (!targetVersion) return
    setError(null)
    if (loaderType !== 'vanilla' && !selectedLoader) {
      setError('请先选择加载器版本。')
      return
    }
    setBusy('install')
    try {
      const name = versionName.trim()
      const summary =
        loaderType === 'vanilla'
          ? await cmc.installVanilla({ versionId: targetVersion, name })
          : await cmc.installLoader({
              mcVersion: targetVersion,
              type: loaderType as LoaderType,
              version: selectedLoader,
              name
            })
      await refreshLocal()
      // Select what was just installed and remember it, otherwise the next
      // launch silently falls back to the newest vanilla version.
      setSelectedLocal(summary.versionId)
      localStorage.setItem(LS_VERSION, summary.versionId)
      setVersionName('')
      setTab('play')
    } catch (e) {
      setError(errText(e))
    } finally {
      setBusy(null)
    }
  }, [loaderType, refreshLocal, selectedLoader, targetVersion, versionName])

  const onPlay = useCallback(async () => {
    if (!current) return
    setError(null)
    localStorage.setItem(LS_USER, username)
    setBusy('launch')
    try {
      // The main process turns the version into an instance on first launch, so
      // the renderer only needs to pass the version id and the active account.
      const active = accountView?.accounts.find((a) => a.id === accountView.current)
      await cmc.launch.start({ versionId: current.id, username: active?.name ?? username })
    } catch (e) {
      setError(errText(e))
    } finally {
      setBusy(null)
    }
  }, [accountView, current, username])

  const selectVersion = useCallback((id: string) => {
    setSelectedLocal(id)
    localStorage.setItem(LS_VERSION, id)
  }, [])

  const confirmDeleteVersion = useCallback(async () => {
    if (!confirmDelete) return
    setDeleting(true)
    setError(null)
    try {
      await cmc.deleteVersion(confirmDelete.id)
      const removedId = confirmDelete.id
      setConfirmDelete(null)
      if (selectedLocal === removedId) setSelectedLocal('')
      await refreshLocal()
    } catch (e) {
      setError(errText(e))
    } finally {
      setDeleting(false)
    }
  }, [confirmDelete, refreshLocal, selectedLocal])

  const onAddAccount = useCallback(async () => {
    try {
      const view = await cmc.accounts.addOffline(username)
      setAccountView(view)
      const current = view.accounts.find((a) => a.id === view.current)
      if (current) setUsername(current.name)
      setAddingAccount(false)
      setError(null)
    } catch (e) {
      setError(errText(e))
    }
  }, [username])

  const onSelectAccount = useCallback(async (id: string) => {
    try {
      const view = await cmc.accounts.select(id)
      setAccountView(view)
      const current = view.accounts.find((a) => a.id === view.current)
      if (current) setUsername(current.name)
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  const onRemoveAccount = useCallback(async (id: string) => {
    try {
      setAccountView(await cmc.accounts.remove(id))
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  const onPickBackground = useCallback(async () => {
    try {
      const next = await cmc.appearance.pickBackground()
      setSettings(next)
      setWallpaper(await cmc.appearance.backgroundData())
      setError(null)
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  const onClearBackground = useCallback(async () => {
    try {
      setSettings(await cmc.appearance.clearBackground())
      setWallpaper(await cmc.appearance.backgroundData())
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  // The CurseForge key is edited in a password input, so keep a draft mirror
  // and only write it back on blur / test.
  useEffect(() => {
    setCurseKeyDraft(settings?.curseForgeKey ?? '')
  }, [settings?.curseForgeKey])

  // 设置 → 界面 controls the motion system through a root attribute so CSS can
  // kill every transition in one place (see styles.css `data-anim`).
  useEffect(() => {
    const ui = settings?.interface
    document.documentElement.dataset.anim = ui?.animations === false ? 'off' : 'on'
    document.documentElement.style.setProperty('--anim-scale', String(ui?.animSpeed ?? 1))
  }, [settings?.interface.animations, settings?.interface.animSpeed])

  /** Optimistic settings patch: the UI updates now, the main process confirms. */
  const patchSettings = useCallback(
    async (patch: Partial<Settings>) => {
      if (!settings) return
      const next = { ...settings, ...patch }
      setSettings(next)
      try {
        setSettings(await cmc.settings.set(next))
      } catch (e) {
        setError(errText(e))
      }
    },
    [settings]
  )

  /** Refresh the AI report list shown on the AI tab. */
  const refreshAiReports = useCallback(async () => {
    try {
      const [view, reports] = await Promise.all([cmc.ai.config(), cmc.ai.reports()])
      setAiEnabled(view.config.enabled)
      setAiReportCount(reports.length)
      setAiReports(reports)
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  /** Header switch: flip the master switch without leaving the current tab. */
  const toggleAi = useCallback(async () => {
    try {
      const view = await cmc.ai.config()
      const next = await cmc.ai.save({
        config: { ...view.config, enabled: !view.config.enabled }
      })
      setAiEnabled(next.config.enabled)
      setAiReportCount(next.reports)
      setAiReports(await cmc.ai.reports())
    } catch (e) {
      setError(errText(e))
    }
  }, [])

  return (
    <div className="app-frame relative flex h-full flex-col">
      {/* Drag the window edges to resize: there is no native frame to do it. */}
      <ResizeHandles />
      {wallpaper && (
        <>
          <div
            aria-hidden
            className="pointer-events-none fixed inset-0 -z-10 bg-cover bg-center"
            style={{ backgroundImage: `url(${wallpaper})` }}
          />
          {/* Keeps text readable over bright wallpapers. */}
          <div aria-hidden className="pointer-events-none fixed inset-0 -z-10 bg-ink-950/80" />
        </>
      )}
      <header
        className="app-drag flex items-center justify-between border-b border-ink-700 py-2 pl-5 pr-2"
      >
        <div className="flex items-center gap-5">
          <div className="flex items-baseline gap-3">
            <span className="text-xl font-bold tracking-wide text-accent">CMC</span>
            <span className="text-xs text-slate-400">Cloud Minecraft Launcher</span>
          </div>
          <nav className="flex gap-1">
            {(
              [
                ['play', '启动', IconPlay],
                ['download', '下载', IconDownload],
                ['settings', '设置', IconSettings],
                ['more', '更多', IconMore]
              ] as [Tab, string, (props: { className?: string }) => React.JSX.Element][]
            ).map(([key, label, Icon]) => {
              const active = !versionView && tab === key
              return (
                <button
                  key={key}
                  onClick={() => {
                    setVersionView(null)
                    setTab(key)
                    // Opening the download tab shows the vanilla page immediately,
                    // mirroring PCL where the category list is always paired with content.
                    if (key === 'download') setDownloadOpen(true)
                  }}
                  className={`flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs transition ${
                    active
                      ? 'bg-ink-800 text-accent'
                      : 'text-slate-400 hover:bg-ink-800/60 hover:text-slate-200'
                  }`}
                >
                  <Icon className="h-3.5 w-3.5" />
                  {label}
                </button>
              )
            })}
            {SHOW_CLOUD && (
            <button
              onClick={() => {
                setVersionView(null)
                setTab('cloud')
              }}
              className={`flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs transition ${
                !versionView && tab === 'cloud'
                  ? 'bg-ink-800 text-accent'
                  : 'text-slate-400 hover:bg-ink-800/60 hover:text-slate-200'
              }`}
            >
              <IconCloud className="h-3.5 w-3.5" />
              云存档
            </button>
            )}
            <button
              onClick={() => {
                setVersionView(null)
                setTab('ai')
                void refreshAiReports()
              }}
              title={aiEnabled ? 'AI 分析已开启，点一下关闭' : 'AI 分析已关闭，点一下开启'}
              className={`flex items-center gap-1.5 rounded-lg px-3 py-1.5 text-xs transition ${
                !versionView && tab === 'ai'
                  ? 'bg-ink-800 text-accent'
                  : 'text-slate-400 hover:bg-ink-800/60 hover:text-slate-200'
              }`}
            >
              <IconSparkle className="h-3.5 w-3.5" />
              AI 分析
              {/* Inline switch: toggling it must not also enter the AI tab. */}
              <span
                role="switch"
                aria-checked={aiEnabled}
                aria-label="AI 分析开关"
                onClick={(event) => {
                  event.stopPropagation()
                  void toggleAi()
                }}
                className={`ml-0.5 flex h-3.5 w-6 shrink-0 items-center rounded-full px-0.5 transition ${
                  aiEnabled ? 'bg-accent/70' : 'bg-ink-600'
                }`}
              >
                <span
                  className={`h-2.5 w-2.5 rounded-full bg-white transition ${
                    aiEnabled ? 'translate-x-2.5' : ''
                  }`}
                />
              </span>
            </button>
          </nav>
        </div>
        {/* Window controls: the OS frame is off, so these are the only way to
            minimise / close the launcher. There is deliberately no maximise /
            full-screen button — the window starts at a fixed size and is
            resized by dragging its edges. */}
        <div className="flex items-center gap-0.5">
          <button
            title="最小化"
            aria-label="最小化"
            onClick={() => void cmc.windowMinimize()}
            className="flex h-8 w-10 items-center justify-center rounded-md text-slate-400 transition hover:bg-ink-700 hover:text-slate-100"
          >
            <svg viewBox="0 0 12 12" className="h-3 w-3" fill="none" stroke="currentColor" strokeWidth="1.1" strokeLinecap="round">
              <path d="M3 6.5h6" />
            </svg>
          </button>
          <button
            title="关闭"
            aria-label="关闭"
            onClick={() => void cmc.windowClose()}
            className="flex h-8 w-10 items-center justify-center rounded-md text-slate-400 transition hover:bg-[#c42b1c] hover:text-white"
          >
            <svg viewBox="0 0 12 12" className="h-3 w-3" fill="none" stroke="currentColor" strokeWidth="1.1" strokeLinecap="round">
              <path d="M3.5 3.5l5 5M8.5 3.5l-5 5" />
            </svg>
          </button>
        </div>
      </header>

      <main
        className={`grid flex-1 gap-4 overflow-hidden p-4 ${
          tab === 'settings' || versionView
            ? 'grid-cols-[minmax(0,1fr)]'
            : tab === 'download'
              ? 'grid-cols-[minmax(200px,0.3fr)_minmax(0,1fr)]'
              : 'grid-cols-[minmax(0,1fr)_minmax(0,1.15fr)]'
        }`}
      >
        <section
          key={versionView ?? tab}
          className="page-enter flex min-h-0 flex-col gap-3 overflow-y-auto pr-1"
        >
          {versionView && (
            <VersionSettings
              versionId={versionView}
              javaCandidates={javas}
              onBack={() => setVersionView(null)}
              onChanged={() => void refreshLocal()}
              onError={setError}
              onOpenResource={openResource}
              modStyle={settings?.community.modStyle}
              onOpenHelp={() => {
                setVersionView(null)
                setTab('more')
              }}
            />
          )}

          {!versionView && (
            <>
          {tab === 'play' && (
            <>
              {settings && settings.firstRun !== false && (
                <div className="card-enter rounded-xl border border-accent-dim/50 bg-ink-900 p-4">
                  <h2 className="text-sm font-semibold text-slate-100">欢迎使用 CMC</h2>
                  <p className="mt-1 text-[11px] text-slate-500">三步就能进游戏，详情看「更多 → 帮助」。</p>
                  <ol className="mt-3 flex flex-col gap-1.5 text-[11.5px] text-slate-400">
                    <li>
                      <span className="text-slate-300">1 · 选版本</span>：第一次用点「下载 → 原版游戏」。
                    </li>
                    <li>
                      <span className="text-slate-300">2 · 加账户</span>：右上「账户」点「+」，离线名字随便填。
                    </li>
                    <li>
                      <span className="text-slate-300">3 · 开玩</span>：回到这里点「启动游戏」。
                    </li>
                  </ol>
                  <div className="mt-3 flex gap-2">
                    <SmallButton onClick={() => void patchSettings({ firstRun: false })}>知道了</SmallButton>
                  </div>
                </div>
              )}

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <div className="mb-3 flex items-center justify-between gap-3">
                  <h2 className="text-sm font-semibold text-slate-200">本地游戏</h2>
                  <div className="flex min-w-0 items-center gap-2">
                    {/* The game directory used to sit in the header; PCL keeps it
                        next to the version list instead, where it is actually used. */}
                    <button
                      className="max-w-[240px] truncate text-[10.5px] text-slate-500 hover:text-slate-300"
                      title={`游戏目录：${minecraftDir || '…'}\n点一下打开`}
                      onClick={() => void cmc.openFolder('minecraft')}
                    >
                      {minecraftDir || '…'}
                    </button>
                    <button
                      className="shrink-0 text-[11px] text-slate-500 hover:text-slate-300"
                      onClick={() => void refreshLocal()}
                    >
                      刷新
                    </button>
                  </div>
                </div>
                {local.length === 0 ? (
                  <p className="text-xs text-slate-500">
                    还没有安装任何版本。切到「下载」页装一个原版或加载器版本，这里会立刻列出来。
                  </p>
                ) : (
                  <>
                    <div className="flex items-center gap-3">
                      <VersionIcon
                        type={current?.loader?.type ?? 'vanilla'}
                        iconUrl={
                          (current ? versionIcons[current.id] : null) ??
                          fallbackIconUrl(current?.loader?.type, builtinIcons)
                        }
                        className="h-10 w-10 shrink-0"
                      />
                      <VersionPicker
                        versions={local}
                        current={current ?? undefined}
                        label={versionOptionLabel}
                        onSelect={selectVersion}
                        onDelete={setConfirmDelete}
                      />
                    </div>
                    {current && (
                      <p className="mt-2 flex flex-wrap items-center gap-2 text-[11px] text-slate-500">
                        <span>
                          {versionSubtitle(current)}
                        </span>
                        <span className="text-slate-600">|</span>
                        <span>
                          {current.requiredJavaMajor ? `推荐 Java ${current.requiredJavaMajor}` : 'Java 未知'}
                          {current.installed ? '' : ' · 文件未完整，启动前会自动补全'}
                        </span>
                      </p>
                    )}
                    {current && (
                      <div className="mt-3 flex flex-wrap gap-2">
                        <SmallButton onClick={() => setVersionView(current.id)}>版本设置</SmallButton>
                        <SmallButton onClick={() => void cmc.openInstanceFolder(current.id, 'version')}>
                          打开版本文件夹
                        </SmallButton>
                      </div>
                    )}
                  </>
                )}
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <div className="mb-3 flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-200">账户</h2>
                  {accountTab === 'offline' ? (
                    <button
                      title="添加离线账户"
                      className={`flex h-6 w-6 items-center justify-center rounded-md border text-sm leading-none transition ${
                        addingAccount
                          ? 'border-accent-dim text-accent'
                          : 'border-ink-600 text-slate-400 hover:border-accent-dim hover:text-accent'
                      }`}
                      onClick={() => setAddingAccount((open) => !open)}
                    >
                      +
                    </button>
                  ) : (
                    <span className="text-[10px] text-slate-600">P5 接入后支持登录</span>
                  )}
                </div>

                {/* PCL-style account-type switch: each tab lists the accounts saved for it. */}
                <div className="mb-3 flex gap-1.5">
                  {ACCOUNT_TABS.map((tabEntry) => {
                    const count = accountView?.accounts.filter((entry) => entry.type === tabEntry.id).length ?? 0
                    const active = accountTab === tabEntry.id
                    return (
                      <button
                        key={tabEntry.id}
                        onClick={() => {
                          setAccountTab(tabEntry.id)
                          setAddingAccount(false)
                        }}
                        className={`flex items-center gap-1.5 rounded-lg border px-2.5 py-1.5 text-[11.5px] transition ${
                          active
                            ? 'border-accent-dim bg-accent/10 text-accent'
                            : 'border-ink-700 text-slate-400 hover:border-ink-600 hover:text-slate-200'
                        }`}
                      >
                        {tabEntry.id === 'msa' ? (
                          <IconShield className="h-3.5 w-3.5" />
                        ) : tabEntry.id === 'offline' ? (
                          <IconPlug className="h-3.5 w-3.5" />
                        ) : (
                          <IconPortrait className="h-3.5 w-3.5" />
                        )}
                        {tabEntry.label}
                        {count > 0 && (
                          <span className={`text-[10px] ${active ? 'text-accent/70' : 'text-slate-600'}`}>{count}</span>
                        )}
                      </button>
                    )
                  })}
                </div>

                {shownAccount ? (
                  <div className="mb-3 flex items-start gap-3">
                    {shownAccount.type === 'msa' ? (
                      <img
                        key={shownAccount.id}
                        src={remoteAvatarUrl(shownAccount.uuid || shownAccount.id, 48)}
                        alt=""
                        className="h-12 w-12 shrink-0 rounded-md border border-ink-600 bg-ink-850 [image-rendering:pixelated]"
                      />
                    ) : (
                      <SkinAvatar
                        key={shownAccount.id}
                        dataUrl={accountSkins[shownAccount.id] ?? null}
                        seed={shownAccount.name}
                        size={48}
                        className="h-12 w-12 shrink-0 rounded-md border border-ink-600 bg-ink-850"
                      />
                    )}
                    <div className="min-w-0 flex-1">
                      <div className="truncate text-sm text-slate-100">{shownAccount.name}</div>
                      <div className="text-[11px] text-slate-500">
                        {ACCOUNT_LABEL[shownAccount.type] ?? shownAccount.type} · {shownAccount.uuid.slice(0, 8)}
                        {shownAccount.id !== accountView?.current && ' · 未使用'}
                      </div>
                      <div className="mt-2 flex flex-wrap gap-1.5">
                        <AccountActionButton onClick={() => setAccountDialog('skin')}>皮肤与披风</AccountActionButton>
                        <AccountActionButton
                          disabled={shownAccount.type !== 'offline'}
                          onClick={() => setAccountDialog('rename')}
                        >
                          修改信息
                        </AccountActionButton>
                        <AccountActionButton onClick={() => setAccountDialog('switch')}>切换账号</AccountActionButton>
                        {shownAccount.id !== accountView?.current && (
                          <AccountActionButton accent onClick={() => void onSelectAccount(shownAccount.id)}>
                            使用这个账户
                          </AccountActionButton>
                        )}
                      </div>
                    </div>
                  </div>
                ) : (
                  <p className="mb-3 text-[11px] leading-relaxed text-slate-500">
                    {accountTab === 'offline'
                      ? '还没有离线账户，点右上角「+」添加一个，名字随便填。'
                      : accountTab === 'msa'
                        ? '正版账户需要微软登录，计划在 P5 接入；接入后这里会列出已登录的正版账户。'
                        : '皮肤站账户走 authlib-injector，同样计划在 P5 接入；接入后可直接在这里切换。'}
                  </p>
                )}

                {addingAccount && accountTab === 'offline' && (
                  <div className="mb-3 rounded-lg border border-ink-700 bg-ink-850 p-3">
                    <label className="mb-1 block text-[11px] text-slate-400">
                      玩家名（3–16 位字母 / 数字 / 下划线）
                    </label>
                    <div className="flex gap-2">
                      <input
                        value={username}
                        onChange={(e) => setUsername(e.target.value)}
                        onKeyDown={(e) => {
                          if (e.key === 'Enter') void onAddAccount()
                        }}
                        className="min-w-0 flex-1 rounded-lg border border-ink-600 bg-ink-900 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
                        placeholder="Steve"
                      />
                      <button
                        className="shrink-0 rounded-lg bg-accent px-3 py-2 text-xs font-semibold text-ink-950 hover:brightness-110"
                        onClick={() => void onAddAccount()}
                      >
                        添加
                      </button>
                      <button
                        className="shrink-0 rounded-lg border border-ink-600 px-3 py-2 text-xs text-slate-400 hover:text-slate-200"
                        onClick={() => setAddingAccount(false)}
                      >
                        取消
                      </button>
                    </div>
                    <p className="mt-2 text-[10px] text-slate-500">
                      离线账户的 UUID 按官方规则由玩家名推导，只影响单人游戏与离线服务器。
                    </p>
                  </div>
                )}

                <div className="mt-4 flex items-center gap-3">
                  {running ? (
                    <button
                      onClick={() => void cmc.launch.stop()}
                      className="rounded-lg bg-rose-500/90 px-4 py-2 text-sm font-semibold text-white hover:bg-rose-500"
                    >
                      结束游戏
                    </button>
                  ) : (
                    <button
                      disabled={!current || busy === 'launch'}
                      onClick={() => void onPlay()}
                      className="rounded-lg bg-accent px-4 py-2 text-sm font-semibold text-ink-950 transition hover:brightness-110 disabled:cursor-not-allowed disabled:opacity-40"
                    >
                      {busy === 'launch' ? '启动中…' : '启动游戏'}
                    </button>
                  )}
                  {(running || launch.status === 'crashed') && (
                    <span className="text-[11px] text-slate-500">
                      {running ? `运行中 (pid ${launch.pid ?? '?'})` : (launch.exitMessage ?? '上次启动异常退出')}
                    </span>
                  )}
                </div>
              </div>

              <ProgressCard progress={progress} percent={percent} />
            </>
          )}

          {tab === 'download' && (
            <div className="rounded-xl border border-ink-700 bg-ink-900 p-3">
              <div className="px-1 pb-2 text-[11px] text-slate-500">下载 / 安装</div>
              <button
                onClick={() => {
                  setDownloadCategory('vanilla')
                  setResourcePrefill(false)
                  setDownloadOpen(true)
                  setDownloadView('form')
                }}
                className={`flex w-full items-center justify-between gap-2 rounded-lg border px-3 py-2.5 text-left text-sm transition ${
                  downloadCategory === 'vanilla'
                    ? 'border-accent-dim bg-ink-800 text-accent'
                    : 'border-transparent text-slate-200 hover:border-ink-600 hover:text-accent'
                }`}
              >
                <span className="flex items-center gap-2">
                  <IconCube className="h-4 w-4" />
                  原版游戏
                </span>
                <span className="text-[11px] text-slate-500">›</span>
              </button>

              <div className="mt-3 px-1 pb-1 text-[11px] text-slate-500">社区资源</div>
              {COMMUNITY_CATEGORIES.map((category) => (
                <button
                  key={category.id}
                  onClick={() => {
                    setDownloadCategory(category.id)
                    setResourcePrefill(false)
                    setDownloadOpen(true)
                    setDownloadView('form')
                  }}
                  className={`mb-1 flex w-full items-center justify-between gap-2 rounded-lg border px-3 py-2 text-left text-[12.5px] transition ${
                    downloadCategory === category.id
                      ? 'border-accent-dim bg-ink-800 text-accent'
                      : 'border-transparent text-slate-300 hover:border-ink-600 hover:text-accent'
                  }`}
                >
                  <span className="flex items-center gap-2">
                    <IconMore className="h-4 w-4" />
                    {category.label}
                  </span>
                </button>
              ))}

              {runningTasks > 0 && (
                <button
                  onClick={() => {
                    setDownloadOpen(true)
                    setDownloadView('tasks')
                  }}
                  className={`mt-2 flex w-full items-center justify-between gap-2 rounded-lg border px-3 py-2 text-left text-[12px] transition ${
                    downloadView === 'tasks' && downloadOpen
                      ? 'border-accent-dim bg-ink-800 text-accent'
                      : 'border-ink-600 text-slate-300 hover:border-accent-dim hover:text-accent'
                  }`}
                >
                  <span>任务管理</span>
                  <span className="text-[11px] text-slate-500">{runningTasks} 个进行中</span>
                </button>
              )}
            </div>
          )}
          {tab === 'settings' && (
            <div className="flex min-h-0 flex-1 gap-4">
              <nav className="flex w-[148px] shrink-0 flex-col gap-1.5">
                {SETTINGS_TABS.map((item) => {
                  const active = settingsSection === item.id
                  return (
                    <button
                      key={item.id}
                      onClick={() => setSettingsSection(item.id)}
                      className={`flex w-full items-center gap-2 rounded-lg border px-3 py-2 text-left text-[12.5px] transition ${
                        active
                          ? 'border-accent-dim bg-ink-800 text-accent'
                          : 'border-transparent text-slate-300 hover:border-ink-600 hover:text-accent'
                      }`}
                    >
                      <item.icon className="h-4 w-4" />
                      {item.label}
                    </button>
                  )
                })}
              </nav>
              <div className="settings-body flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto pr-1" data-active={settingsSection}>
              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="start">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">进程优先级</h2>
                <select
                  value={settings?.processPriority ?? 'normal'}
                  onChange={(e) =>
                    void patchSettings({ processPriority: e.target.value as Settings['processPriority'] })
                  }
                  className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
                >
                  <option value="high">高（优先保证游戏运行，游戏性能更佳，但可能造成其他程序卡顿）</option>
                  <option value="normal">中（平衡）</option>
                  <option value="low">低（优先保证其他程序运行，但可能让游戏卡顿，适合挂机时使用）</option>
                </select>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="start">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">窗口大小</h2>
                <div className="flex flex-wrap items-center gap-2">
                  <select
                    value={settings?.windowMode ?? 'default'}
                    onChange={(e) =>
                      void patchSettings({ windowMode: e.target.value as Settings['windowMode'] })
                    }
                    className="min-w-56 flex-1 rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
                  >
                    <option value="fullscreen">全屏</option>
                    <option value="default">默认（854 × 480）</option>
                    <option value="launcher">与启动器尺寸一致</option>
                    <option value="custom">自定义尺寸</option>
                    <option value="maximized">最大化</option>
                  </select>
                  {settings?.windowMode === 'custom' && (
                    <>
                      <input
                        type="number"
                        min={100}
                        max={99999}
                        value={settings.windowWidth}
                        onChange={(e) => void patchSettings({ windowWidth: Number(e.target.value) })}
                        className="w-24 rounded-lg border border-ink-600 bg-ink-850 px-2 py-2 text-center text-sm text-slate-100 outline-none focus:border-accent-dim"
                      />
                      <span className="text-slate-500">×</span>
                      <input
                        type="number"
                        min={100}
                        max={99999}
                        value={settings.windowHeight}
                        onChange={(e) => void patchSettings({ windowHeight: Number(e.target.value) })}
                        className="w-24 rounded-lg border border-ink-600 bg-ink-850 px-2 py-2 text-center text-sm text-slate-100 outline-none focus:border-accent-dim"
                      />
                    </>
                  )}
                </div>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="start">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">版本隔离</h2>
                <label className="flex items-center gap-2 text-[12px] text-slate-300">
                  <input
                    type="checkbox"
                    className="mt-0.5"
                    checked={settings?.versionIsolation ?? true}
                    onChange={(event) => void patchSettings({ versionIsolation: event.target.checked })}
                  />
                  <span>新安装的版本默认开启隔离</span>
                </label>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="start">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">启动器可见性</h2>
                <select
                  value={settings?.launcherVisibility ?? 'keep'}
                  onChange={(e) =>
                    void patchSettings({
                      launcherVisibility: e.target.value as Settings['launcherVisibility']
                    })
                  }
                  className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
                >
                  <option value="close">游戏启动后立即关闭（游戏继续运行）</option>
                  <option value="hide-exit-close">游戏启动后隐藏，游戏退出后自动关闭</option>
                  <option value="hide-exit-reopen">游戏启动后隐藏，游戏退出后重新打开</option>
                  <option value="minimize">游戏启动后最小化</option>
                  <option value="keep">游戏启动后仍保持不变</option>
                </select>
                <p className="mt-2 text-[11px] text-slate-500">
                  与 PCL 的「启动器可见性」一致，默认保持不变。选「立即关闭」时启动器窗口会立刻消失，
                  后台等你退出游戏后再自行结束（Electron 直接退出会把它启动的游戏一起结束，所以改成等效实现）。
                </p>
              </div>

              <div data-sec="start">
                <MemoryCard
                  settings={settings}
                  versionId={current?.id}
                  onChange={setSettings}
                  onError={setError}
                />
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">内存管理（GC）</h2>
                <select
                  value={settings?.gcMode ?? 'tuned-g1gc'}
                  onChange={(e) => void patchSettings({ gcMode: e.target.value as Settings['gcMode'] })}
                  className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
                >
                  {GC_MODES.map((mode) => (
                    <option key={mode} value={mode}>
                      {GC_MODE_LABELS[mode]}
                    </option>
                  ))}
                </select>
                <p className="mt-2 text-[11px] text-slate-500">
                  {GC_MODE_DESCRIPTIONS[settings?.gcMode ?? 'tuned-g1gc']}
                  {settings && settings.gcMode !== 'custom' && (
                    <>
                      {' '}
                      当前会使用{' '}
                      <span className="text-slate-300">
                        {describeGcEngine(
                          pickGcEngine(settings.gcMode, current?.requiredJavaMajor ?? 21),
                          current?.requiredJavaMajor ?? 21
                        )}
                      </span>
                      （按选中版本的 Java {current?.requiredJavaMajor ?? 21} 判断）。选定后会覆盖「附加 JVM
                      参数」里的 GC 相关参数。
                    </>
                  )}
                </p>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="start">
                <div className="mb-2 flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-200">本地 Java</h2>
                  <button
                    className="text-[11px] text-slate-500 hover:text-slate-300"
                    onClick={() => void refreshJavas(true)}
                  >
                    重新扫描
                  </button>
                </div>
                <select
                  value={settings?.javaPath ?? ''}
                  onChange={(event) => void patchSettings({ javaPath: event.target.value || null })}
                  className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
                >
                  <option value="">自动选择</option>
                  {javas.map((java) => (
                    <option key={java.path} value={java.path}>
                      Java {java.major} · {java.version}（{java.source}）
                    </option>
                  ))}
                </select>
                {javas.length === 0 && (
                  <p className="mt-2 text-[11px] text-slate-500">未检测到 Java，启动时会自动下载。</p>
                )}
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="look">
                <h2 className="mb-2 text-sm font-semibold text-slate-200">启动器背景</h2>
                <p className="mb-3 text-[11px] text-slate-500">
                  自定义图片保存在 <span className="text-slate-400">CMC/background/</span>
                </p>
                {wallpaper ? (
                  <img
                    src={wallpaper}
                    alt="启动器背景"
                    className="mb-3 h-28 w-full rounded-lg border border-ink-700 object-cover"
                  />
                ) : null}
                <div className="flex flex-wrap gap-2">
                  <SmallButton onClick={() => void onPickBackground()}>选择图片…</SmallButton>
                  <SmallButton onClick={() => void onClearBackground()}>恢复默认</SmallButton>
                </div>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="download">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">下载</h2>
                <dl className="grid gap-3">
                  <div className="flex items-center justify-between gap-3">
                    <dt className="text-[12px] text-slate-400">文件下载源</dt>
                    <dd>
                      <select
                        value={settings?.download.source ?? 'official-first'}
                        onChange={(event) =>
                          void patchSettings({
                            download: {
                              ...(settings?.download ?? DEFAULT_DOWNLOAD),
                              source: event.target.value as Settings['download']['source']
                            }
                          })
                        }
                        className="rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                      >
                        <option value="official-first">优先使用官方源，在加载缓慢时换用镜像源</option>
                        <option value="mirror-first">优先使用镜像源</option>
                      </select>
                    </dd>
                  </div>
                  <div>
                    <div className="mb-1 flex items-center justify-between text-[12px]">
                      <span className="text-slate-400">最大线程数</span>
                      <span className="text-slate-300">{settings?.download.concurrency ?? 12}</span>
                    </div>
                    <input
                      type="range"
                      min={1}
                      max={32}
                      step={1}
                      value={settings?.download.concurrency ?? 12}
                      onChange={(event) =>
                        void patchSettings({
                          download: {
                            ...(settings?.download ?? DEFAULT_DOWNLOAD),
                            concurrency: Number(event.target.value)
                          }
                        })
                      }
                      className="w-full accent-emerald-500"
                    />
                  </div>
                  <div className="flex items-center justify-between gap-3">
                    <dt className="text-[12px] text-slate-400">单文件超时（秒）</dt>
                    <dd>
                      <input
                        type="number"
                        min={5}
                        max={300}
                        value={Math.round((settings?.download.timeoutMs ?? 20000) / 1000)}
                        onChange={(event) =>
                          void patchSettings({
                            download: {
                              ...(settings?.download ?? DEFAULT_DOWNLOAD),
                              timeoutMs: Math.max(5, Number(event.target.value) || 20) * 1000
                            }
                          })
                        }
                        className="w-24 rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-right text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                      />
                    </dd>
                  </div>

                  <div className="flex items-center justify-between gap-3">
                    <dt className="text-[12px] text-slate-400">版本列表源</dt>
                    <dd>
                      <select
                        value={settings?.download.versionSource ?? 'official-first'}
                        onChange={(event) =>
                          void patchSettings({
                            download: {
                              ...(settings?.download ?? DEFAULT_DOWNLOAD),
                              versionSource: event.target.value as Settings['download']['versionSource']
                            }
                          })
                        }
                        className="rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                      >
                        <option value="official-first">优先使用官方源，在加载缓慢时换用镜像源</option>
                        <option value="mirror-first">优先使用镜像源</option>
                      </select>
                    </dd>
                  </div>
                  <div>
                    <div className="mb-1 flex items-center justify-between text-[12px]">
                      <span className="text-slate-400">速度限制</span>
                      <span className="text-slate-300">
                        {settings?.download.speedLimitKb ? `≈ ${settings.download.speedLimitKb} KB/s` : '不限制'}
                      </span>
                    </div>
                    <input
                      type="range"
                      min={0}
                      max={20480}
                      step={512}
                      value={settings?.download.speedLimitKb ?? 0}
                      onChange={(event) =>
                        void patchSettings({
                          download: { ...(settings?.download ?? DEFAULT_DOWNLOAD), speedLimitKb: Number(event.target.value) }
                        })
                      }
                      className="w-full accent-emerald-500"
                    />
                    <p className="mt-1 text-[10.5px] text-slate-500">0 = 不限制；拉满为 20 MB/s。</p>
                  </div>
                  <label className="flex items-start gap-2 text-[12px] text-slate-300">
                    <input
                      type="checkbox"
                      className="mt-0.5"
                      checked={settings?.verifySsl ?? true}
                      onChange={(event) => void patchSettings({ verifySsl: event.target.checked })}
                    />
                    <span>
                      在正版登录时验证 SSL 证书
                      <span className="mt-0.5 block text-[10.5px] text-slate-500">
                        关闭后允许自签名证书（公司代理 / 抓包环境），有被中间人攻击的风险。
                      </span>
                    </span>
                  </label>
                </dl>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="download">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">社区资源</h2>
                <dl className="grid gap-3">
                  <div className="flex items-center justify-between gap-3">
                    <dt className="text-[12px] text-slate-400">文件名格式</dt>
                    <dd>
                      <select
                        value={settings?.community.fileNameFormat ?? 'bracket'}
                        onChange={(event) =>
                          void patchSettings({
                            community: {
                              ...(settings?.community ?? { fileNameFormat: 'original', modStyle: 'name-first' }),
                              fileNameFormat: event.target.value as Settings['community']['fileNameFormat']
                            }
                          })
                        }
                        className="rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                      >
                        <option value="bracket-full">【名称】文件名.jar</option>
                        <option value="bracket">[名称] 文件名.jar</option>
                        <option value="name-first">名称-文件名.jar</option>
                        <option value="name-last">文件名-名称.jar</option>
                        <option value="original">保留原文件名（最安全）</option>
                      </select>
                    </dd>
                  </div>
                  <div className="flex items-center justify-between gap-3">
                    <dt className="text-[12px] text-slate-400">Mod 管理样式</dt>
                    <dd>
                      <select
                        value={settings?.community.modStyle ?? 'name-first'}
                        onChange={(event) =>
                          void patchSettings({
                            community: {
                              ...(settings?.community ?? { fileNameFormat: 'original', modStyle: 'name-first' }),
                              modStyle: event.target.value as Settings['community']['modStyle']
                            }
                          })
                        }
                        className="rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                      >
                        <option value="name-first">标题显示名称，悬停看文件名</option>
                        <option value="file-first">标题显示文件名</option>
                      </select>
                    </dd>
                  </div>
                  <div className="flex items-center justify-between gap-3">
                    <dt className="shrink-0 text-[12px] text-slate-400">CurseForge Key</dt>
                    <dd className="flex min-w-0 flex-1 items-center justify-end gap-2">
                      <input
                        type="password"
                        value={settings?.curseForgeKey ?? ''}
                        onChange={(event) => setCurseKeyDraft(event.target.value)}
                        onBlur={() => {
                          if (curseKeyDraft === (settings?.curseForgeKey ?? '')) return
                          void patchSettings({ curseForgeKey: curseKeyDraft.trim() })
                        }}
                        placeholder="粘贴 CurseForge 控制台里的 API Key"
                        className="min-w-0 flex-1 rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-left text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                      />
                      <button
                        className="btn h-8 shrink-0 px-3 text-[11px]"
                        disabled={testingCurseKey}
                        onClick={() => {
                          void (async () => {
                            setTestingCurseKey(true)
                            try {
                              await patchSettings({ curseForgeKey: curseKeyDraft.trim() })
                              const result = await cmc.testCurseKey(curseKeyDraft.trim())
                              setCurseStatus({ tone: result.ok ? 'ok' : 'bad', text: result.message })
                            } catch (error) {
                              setError(errText(error))
                            } finally {
                              setTestingCurseKey(false)
                            }
                          })()
                        }}
                      >
                        {testingCurseKey ? '测试中…' : '测试'}
                      </button>
                    </dd>
                  </div>
                  <p className="text-[11px] text-slate-500">
                    在 console.curseforge.com 的 API Keys 页创建；只存在本机 CMC/settings.json，不会进仓库。
                    {curseStatus && (
                      <span className={curseStatus.tone === 'ok' ? ' ml-1 text-accent' : ' ml-1 text-red-400'}>
                        {curseStatus.text}
                      </span>
                    )}
                  </p>
                </dl>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="network">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">网络</h2>
                <div className="grid gap-3">
                  <div className="flex items-center justify-between gap-3">
                    <label htmlFor="net-retries" className="text-[12px] text-slate-400">失败重试次数</label>
                    <input
                      id="net-retries"
                      type="number"
                      min={0}
                      max={5}
                      value={settings?.network.retries ?? 2}
                      onChange={(event) =>
                        void patchSettings({
                          network: {
                            ...(settings?.network ?? { retries: 2, proxy: '' }),
                            retries: Math.min(5, Math.max(0, Number(event.target.value) || 0))
                          }
                        })
                      }
                      className="w-24 rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-right text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                    />
                  </div>
                  <label htmlFor="net-proxy" className="text-[12px] text-slate-400">
                    代理
                    <span className="ml-1 text-[10.5px] text-slate-500">留空跟随系统</span>
                  </label>
                  <input
                    id="net-proxy"
                    placeholder="http://127.0.0.1:7890"
                    value={settings?.network.proxy ?? ''}
                    onChange={(event) =>
                      void patchSettings({
                        network: { ...(settings?.network ?? { retries: 2, proxy: '' }), proxy: event.target.value.trim() }
                      })
                    }
                    className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
                  />
                </div>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="misc">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">辅助功能</h2>
                <label className="flex items-start gap-2 text-[12px] text-slate-300">
                  <input
                    type="checkbox"
                    className="mt-0.5"
                    checked={settings?.languageAutoZh ?? true}
                    onChange={(event) => void patchSettings({ languageAutoZh: event.target.checked })}
                  />
                  <span>游戏语言自动设置为中文</span>
                </label>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4" data-sec="look">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">界面</h2>
                <label className="flex items-start gap-2 text-[12px] text-slate-300">
                  <input
                    type="checkbox"
                    className="mt-0.5"
                    checked={settings?.interface.animations ?? true}
                    onChange={(event) =>
                      void patchSettings({
                        interface: {
                          ...(settings?.interface ?? { animations: true, animSpeed: 1 }),
                          animations: event.target.checked
                        }
                      })
                    }
                  />
                  <span>
                    启用界面动画
                    <span className="mt-0.5 block text-[10.5px] text-slate-500">
                      关闭后页面切换、卡片悬停不再有过渡；系统开启“减少动态效果”时也会自动关掉。
                    </span>
                  </span>
                </label>
                <div className="mt-3 flex items-center gap-3 text-[12px] text-slate-300">
                  <span className="w-16 shrink-0 text-slate-400">动画速度</span>
                  <input
                    type="range"
                    min={0.5}
                    max={2}
                    step={0.1}
                    value={settings?.interface.animSpeed ?? 1}
                    onChange={(event) =>
                      void patchSettings({
                        interface: {
                          ...(settings?.interface ?? { animations: true, animSpeed: 1 }),
                          animSpeed: Number(event.target.value)
                        }
                      })
                    }
                    className="h-1 flex-1 accent-emerald-500"
                  />
                  <span className="w-12 text-right text-[11px] text-slate-400">
                    {(settings?.interface.animSpeed ?? 1).toFixed(1)}×
                  </span>
                </div>
              </div>
              </div>
            </div>
          )}

          {tab === 'more' && (
            <>
              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <h2 className="mb-3 text-sm font-semibold text-slate-200">工具</h2>
                <div className="grid grid-cols-2 gap-2">
                  <SmallButton onClick={() => void cmc.openFolder('minecraft')}>打开 .minecraft</SmallButton>
                  <SmallButton onClick={() => void cmc.openFolder('root')}>打开启动器目录</SmallButton>
                  <SmallButton onClick={() => void cmc.openFolder('logs')}>打开启动器日志</SmallButton>
                  <SmallButton onClick={() => void refreshJavas(true)}>重新扫描 Java</SmallButton>
                </div>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <h2 className="mb-2 text-sm font-semibold text-slate-200">功能显示</h2>
                <label className="flex items-start gap-2 text-[12px] text-slate-300">
                  <input
                    type="checkbox"
                    className="mt-0.5"
                    checked={showLog}
                    onChange={(event) => {
                      // Persisted, so the panel state survives a restart.
                      setShowLog(event.target.checked)
                      void patchSettings({ showLogPanel: event.target.checked })
                    }}
                  />
                  <span>
                    显示运行日志
                    <span className="mt-0.5 block text-[10.5px] text-slate-500">
                      勾选后右侧显示运行日志；不勾时右侧空出来留给扩展组件。
                    </span>
                  </span>
                </label>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <h2 className="mb-2 text-sm font-semibold text-slate-200">功能进度</h2>
                <ul className="flex flex-col gap-1.5 text-[11px]">
                  {[
                    ['P0 · 脚手架 / 打包', '完成'],
                    ['P1 · 原版下载 / 启动 / 离线账户', '完成'],
                    ['P2 · 加载器 / Java 与内存 / 版本设置', '进行中'],
                    ['P3 · 资源中心（Modrinth + CurseForge）/ 整合包导入', '计划中'],
                    ['P4 · 云存档（自己网盘的 mcsave 目录）', '计划中'],
                    ['P5 · 正版 MSA / 皮肤站登录', '计划中']
                  ].map(([label, state]) => (
                    <li key={label} className="flex items-center justify-between gap-2">
                      <span className="min-w-0 truncate text-slate-300">{label}</span>
                      <span
                        className={`shrink-0 ${
                          state === '完成'
                            ? 'text-accent'
                            : state === '进行中'
                              ? 'text-amber-300'
                              : 'text-slate-500'
                        }`}
                      >
                        {state}
                      </span>
                    </li>
                  ))}
                </ul>
              </div>

              <HelpCard />

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <h2 className="mb-2 text-sm font-semibold text-slate-200">关于</h2>
                <ul className="flex flex-col gap-1 text-[11px] text-slate-400">
                  <li>
                    CMC 启动器 <span className="text-slate-300">{appVersion || '0.1.0'}</span> · Cloud
                    Minecraft Launcher
                  </li>
                  <li>
                    Electron <span className="text-slate-300">{electronVersion || '…'}</span> ·{' '}
                    {navigator.platform || process.platform}
                  </li>
                  <li className="break-all">数据目录：{dataRoot}</li>
                  <li className="break-all text-slate-500">
                    源码：https://github.com/yellowanchor/cmc-launcher
                  </li>
                </ul>
              </div>
            </>
          )}

          {SHOW_CLOUD && tab === 'cloud' && (
            <>
              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <div className="mb-2 flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-200">云存档</h2>
                  <span className="text-[11px] text-amber-300">P4 接入</span>
                </div>
                <p className="text-[11px] leading-relaxed text-slate-400">
                  用你自己的网盘账号（WebDAV / 夸克 / 百度 / 迅雷），把每个整合包的存档与设置备份到网盘的{' '}
                  <code className="rounded bg-ink-800 px-1 text-accent">mcsave/</code> 目录，换电脑直接拉回来。
                </p>
                <ul className="mt-2 flex flex-col gap-1 text-[11px] text-slate-500">
                  <li>· 每个版本一个目录：<code className="text-slate-400">mcsave/&lt;版本&gt;/</code></li>
                  <li>· 内容：<code className="text-slate-400">manifest.json</code> + mods / 资源包 / 光影逐文件</li>
                  <li>· 存档与 config 打包成 zip：<code className="text-slate-400">saves/&lt;世界&gt;.zip</code></li>
                  <li>· 冲突文件另存为 <code className="text-slate-400">*.conflict-日期</code>，不覆盖本地</li>
                </ul>
                <div className="mt-3 grid grid-cols-2 gap-2">
                  <SmallButton onClick={() => void cmc.openFolder('minecraft')}>打开 .minecraft</SmallButton>
                  <SmallButton onClick={() => void cmc.openFolder('root')}>打开启动器目录</SmallButton>
                </div>
              </div>

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <h2 className="mb-2 text-sm font-semibold text-slate-200">在那之前</h2>
                <p className="text-[11px] leading-relaxed text-slate-500">
                  云存档接入前可以先手动备份：把{' '}
                  <code className="text-slate-400">.minecraft/saves/</code> 与{' '}
                  <code className="text-slate-400">versions/&lt;版本&gt;/</code> 里的东西拷到自己的网盘。
                  启动器不会自动上传任何文件，直到你在这里登录网盘账号并选择要同步的版本。
                </p>
              </div>
            </>
          )}

          {tab === 'ai' && (
            <>
              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <div className="mb-2 flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-200">AI 崩溃分析</h2>
                  <span className={`text-[11px] ${aiEnabled ? 'text-accent' : 'text-slate-500'}`}>
                    {aiEnabled ? '已开启' : '已关闭'}
                  </span>
                </div>
                <p className="text-[11px] leading-relaxed text-slate-500">
                  {aiEnabled
                    ? '崩溃后会把日志整理成脱敏上下文，交给你配置的接口或本地 agent，换回一份固定六节的中文报告。'
                    : '默认关闭。打开顶部「AI 分析」按钮右侧的开关即可启用；启用前不会收集任何内容，也不会发出请求。'}
                </p>
              </div>

              <AiSettingsCard
                key={String(aiEnabled)}
                versionId={current?.id}
                onError={setError}
                onReportsChanged={() => void refreshAiReports()}
              />

              <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
                <div className="mb-2 flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-200">分析报告（{aiReports.length}）</h2>
                  <div className="flex gap-2 text-[11px] text-slate-500">
                    <button className="hover:text-slate-300" onClick={() => void refreshAiReports()}>
                      刷新
                    </button>
                    <button
                      className="hover:text-slate-300"
                      onClick={() => void cmc.ai.openReports().catch((e: unknown) => setError(errText(e)))}
                    >
                      打开文件夹
                    </button>
                  </div>
                </div>
                {aiReports.length === 0 ? (
                  <p className="text-[11px] text-slate-500">
                    还没有报告。等游戏异常退出一次，这里就会出现对应版本的崩溃分析。
                  </p>
                ) : (
                  <ul className="flex max-h-72 flex-col gap-1 overflow-y-auto">
                    {aiReports.slice(0, 20).map((report) => (
                      <li key={report.id}>
                        <button
                          onClick={() => {
                            setAiStream('')
                            setAiReportId(report.id)
                          }}
                          className="flex w-full items-center gap-2 rounded-lg border border-ink-700 bg-ink-850 px-2 py-1.5 text-left text-[11px] text-slate-300 hover:border-accent-dim"
                        >
                          <span className="shrink-0 text-slate-500">
                            {new Date(report.createdAt).toLocaleString('zh-CN', { hour12: false })}
                          </span>
                          <span className="min-w-0 flex-1 truncate">{report.versionName || report.versionId}</span>
                          <span className="shrink-0 text-slate-500">{report.provider}</span>
                          <span className={`shrink-0 ${report.complete ? 'text-accent' : 'text-amber-300'}`}>
                            {report.complete ? '六节齐全' : '缺节'}
                          </span>
                        </button>
                      </li>
                    ))}
                  </ul>
                )}
              </div>
            </>
          )}

            </>
          )}

        </section>

        {tab !== 'settings' && !versionView && (
        <section className="flex min-h-0 flex-col rounded-xl border border-ink-700 bg-ink-900">
          {tab === 'download' && downloadOpen ? (
            downloadView === 'tasks' ? (
              <div className="flex min-h-0 flex-1 flex-col p-4">
                <TaskCenter
                  tasks={tasks}
                  onClear={() => void cmc.tasks.clear().then(setTasks).catch(() => undefined)}
                  onCancel={(id) => void cmc.tasks.cancel(id).then(setTasks).catch(() => undefined)}
                  onClose={() => setDownloadView('form')}
                />
              </div>
            ) : (
              <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto p-4">
                <div className="flex items-center justify-between">
                  <h2 className="text-sm font-semibold text-slate-200">下载 / 安装</h2>
                  {runningTasks > 0 && (
                    <button
                      className="rounded-lg border border-ink-600 px-2.5 py-1 text-[11px] text-slate-400 hover:border-accent-dim hover:text-accent"
                      onClick={() => setDownloadView('tasks')}
                    >
                      任务管理（{runningTasks}）
                    </button>
                  )}
                </div>
      
                    {downloadCategory !== 'vanilla' ? (
                      <div className="flex min-h-0 flex-1 flex-col p-4">
                        <ResourceBrowser
                          kind={downloadCategory}
                          prefill={resourcePrefill}
                          target={current ?? null}
                          onError={setError}
                          pendingPack={pendingPack}
                          onPendingPackHandled={() => setPendingPack(null)}
                          onImported={(versionId) => {
                            void (async () => {
                              await refreshLocal()
                              selectVersion(versionId)
                              setTab('play')
                            })()
                          }}
                        />
                      </div>
                    ) : (
                      <div className="flex min-h-0 flex-1 flex-col p-4">
                        <VanillaDownload
                          versions={remote}
                          target={targetVersion}
                          loaderType={loaderType}
                          loaderLabels={LOADER_LABEL}
                          loaderList={loaderList}
                          selectedLoader={selectedLoader}
                          versionName={versionName}
                          busy={busy === 'install'}
                          onPick={setTargetVersion}
                          onLoaderType={setLoaderType}
                          onLoaderVersion={setSelectedLoader}
                          onVersionName={setVersionName}
                          onInstall={() => void onInstall()}
                        />
                      </div>
                    )}
              </div>
            )
          ) : showLog ? (
            <>
              <div className="flex items-center justify-between border-b border-ink-700 px-4 py-2">
                <h2 className="text-sm font-semibold text-slate-200">运行日志</h2>
                <div className="flex items-center gap-3 text-[11px]">
                  <button
                    className="text-slate-500 hover:text-slate-300"
                    onClick={() => {
                      const text = logText()
                      if (!text) return
                      void navigator.clipboard.writeText(text).then(
                        () => cmc.clientLog(`已复制 ${logs.length} 行日志到剪贴板`),
                        () => setError('复制失败，浏览器拒绝了剪贴板访问。')
                      )
                    }}
                  >
                    复制
                  </button>
                  <button
                    className="text-slate-500 hover:text-slate-300"
                    onClick={() => {
                      const text = logText()
                      if (!text) return
                      void cmc.exportLog(text, `cmc-log-${new Date().toISOString().slice(0, 10)}.txt`).catch((error: unknown) =>
                        setError(errText(error))
                      )
                    }}
                  >
                    导出
                  </button>
                  <button className="text-slate-500 hover:text-slate-300" onClick={() => setLogs([])}>
                    清空
                  </button>
                </div>
              </div>
              {aiEnabled && aiEvent && (aiEvent.phase === 'context-ready' || aiRunning) ? (
                <div className="flex flex-wrap items-center gap-2 border-b border-amber-900/60 bg-amber-950/30 px-4 py-2 text-[11.5px] text-amber-200">
                  <span className="min-w-0 flex-1">
                    {aiEvent.phase === 'context-ready'
                      ? aiEvent.message ?? '检测到游戏异常退出，日志已经收集好了。'
                      : aiEvent.message ?? '正在分析…'}
                  </span>
                  {aiEvent.phase === 'context-ready' && aiEvent.reportId ? (
                    <>
                      <button
                        type="button"
                        className="rounded border border-amber-700 px-2 py-0.5 hover:bg-amber-900/40"
                        onClick={() => {
                          const id = aiEvent.reportId
                          if (!id) return
                          setAiRunning(true)
                          setAiStream('')
                          setAiReportId(id)
                          void cmc.ai
                            .analyze(id)
                            .then((outcome) => {
                              if (!outcome.ok) setError(outcome.message ?? '分析失败')
                            })
                            .catch((e: unknown) => setError(errText(e)))
                            .finally(() => {
                              setAiRunning(false)
                              void cmc.ai
                                .config()
                                .then((view) => setAiReportCount(view.reports))
                                .catch(() => undefined)
                            })
                        }}
                      >
                        让 AI 分析
                      </button>
                      <button
                        type="button"
                        className="rounded border border-transparent px-2 py-0.5 text-amber-300/70 hover:text-amber-200"
                        onClick={() => setAiEvent(null)}
                      >
                        忽略
                      </button>
                    </>
                  ) : aiRunning ? (
                    <button
                      type="button"
                      className="rounded border border-amber-700 px-2 py-0.5 hover:bg-amber-900/40"
                      onClick={() => aiEvent.reportId && setAiReportId(aiEvent.reportId)}
                    >
                      查看进度
                    </button>
                  ) : null}
                </div>
              ) : null}
              <div
                ref={logRef}
                tabIndex={0}
                onKeyDown={(event) => {
                  // Ctrl+A inside the panel should select the log only, not the
                  // whole page chrome around it.
                  if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 'a') {
                    event.preventDefault()
                    const element = logRef.current
                    if (!element) return
                    const range = document.createRange()
                    range.selectNodeContents(element)
                    const selection = window.getSelection()
                    selection?.removeAllRanges()
                    selection?.addRange(range)
                  }
                }}
                className="flex-1 overflow-y-auto px-4 py-2 font-mono text-[11.5px] leading-relaxed focus:outline-none"
              >
                {logs.length === 0 && <p className="text-slate-600">等待操作…</p>}
                {logs.map((line, i) => (
                  <div
                    key={i}
                    className={
                      line.stream === 'stderr'
                        ? 'text-amber-300'
                        : line.stream === 'system'
                          ? 'text-accent'
                          : 'text-slate-300'
                    }
                  >
                    <span className="mr-2 text-slate-600">{line.time?.slice(11, 19)}</span>
                    {line.text}
                  </div>
                ))}
              </div>
            </>
          ) : (
            <ComponentSlot
              onOpenLog={() => {
                setShowLog(true)
                void patchSettings({ showLogPanel: true })
              }}
            />
          )}
        </section>
        )}
      </main>

      {/* Floating download pill: only while something is actually downloading,
          and hidden when the task page is already open. */}
      {runningTasks > 0 && !showingTasks && (
        <button
          onClick={() => {
            setDownloadOpen(true)
            setDownloadView('tasks')
          }}
          className="fixed bottom-5 right-5 z-30 flex items-center gap-2 rounded-full border border-accent-dim bg-ink-850 px-4 py-2.5 text-sm text-accent shadow-lg shadow-black/50 transition hover:brightness-110"
        >
          <IconDownload className="h-4 w-4" />
          <span>下载中</span>
          <span className="text-[12px] text-slate-300">
            {activeTaskPercent === null ? `${runningTasks} 个任务` : `${activeTaskPercent.toFixed(1)}%`}
          </span>
        </button>
      )}

      <AccountDialog
        mode={accountDialog}
        accountId={shownAccount?.id ?? null}
        accountName={shownAccount?.name ?? ''}
        skins={accountSkins}
        versionId={current?.id ?? null}
        accounts={accountView?.accounts ?? []}
        current={accountView?.current ?? null}
        onClose={() => setAccountDialog(null)}
        onChanged={(view) => {
          setAccountView({ ...view })
          const next = view.accounts.find((entry) => entry.id === view.current)
          if (next) setUsername(next.name)
        }}
        onError={(message) => setError(message)}
      />

      {/* Warnings / errors: a toast at the bottom centre that fades away by
          itself, instead of pushing the layout around with an inline banner. */}
      {error && (
        <div className="pointer-events-none fixed bottom-6 left-1/2 z-50 max-w-[80vw] -translate-x-1/2 rounded-xl border border-rose-500/50 bg-rose-950/95 px-4 py-2.5 text-center text-xs leading-relaxed text-rose-200 float-shadow">
          {error}
        </div>
      )}

      {confirmDelete && (
        <ConfirmDialog
          title={`删除版本「${confirmDelete.name || confirmDelete.id}」？`}
          message="这个版本目录会被整个删除，里面的存档、模组、资源包与配置都会一起消失，无法恢复。"
          detail={`版本 ID：${confirmDelete.id}\n目录：versions\\${confirmDelete.id}\n加载器：${
            confirmDelete.loader
              ? `${LOADER_LABEL[confirmDelete.loader.type] ?? confirmDelete.loader.type}${
                  confirmDelete.loader.version ? ` ${confirmDelete.loader.version}` : ''
                } · Minecraft ${confirmDelete.mcVersion}`
              : `原版 · Minecraft ${confirmDelete.mcVersion}`
          }`}
          confirmText="删除版本"
          busy={deleting}
          onConfirm={() => void confirmDeleteVersion()}
          onCancel={() => setConfirmDelete(null)}
        />
      )}

      {aiReportId && (
        <AiReportDialog
          reportId={aiReportId}
          streaming={aiStream}
          running={aiRunning}
          onError={setError}
          onChanged={() => {
            void cmc.ai
              .config()
              .then((view) => setAiReportCount(view.reports))
              .catch(() => undefined)
          }}
          onClose={() => {
            setAiReportId(null)
            setAiStream('')
          }}
        />
      )}

      {draggingFile && (
        <div className="pointer-events-none fixed inset-0 z-40 flex items-center justify-center bg-black/60">
          <div className="rounded-xl border-2 border-dashed border-accent px-10 py-7 text-center">
            <div className="text-lg font-semibold text-accent">松开导入整合包</div>
            <div className="mt-1 text-xs text-slate-300">
              支持 .mrpack / .zip（Modrinth、CurseForge、MultiMC、HMCL、通用打包）
            </div>
          </div>
        </div>
      )}
    </div>
  )
}

/**
 * Dropdown entries show the pack name only (PCL-style). Minecraft version and
 * loader build live in the small line under the picker, so a long pack name is
 * never pushed into `… · Minecraft 1.20.1 · Forge 47.4.29 · Java 17`.
 */
function versionOptionLabel(version: LocalVersionInfo): string {
  return version.name || version.id
}

/** The small line under the picker: Minecraft version + loader build. */
function versionSubtitle(version: LocalVersionInfo): string {
  const type = version.loader?.type
  const loaderText =
    type && type !== 'vanilla'
      ? `${LOADER_LABEL[type] ?? type}${version.loader?.version ? ` ${version.loader.version}` : ''}`
      : ''
  return [`Minecraft ${version.mcVersion}`, loaderText].filter(Boolean).join(' · ')
}

/** Ghost text for the name input: what the launcher would name this version. */
function ProgressCard({ progress, percent }: { progress: Progress | null; percent: number }): React.JSX.Element {  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <h2 className="mb-2 text-sm font-semibold text-slate-200">进度</h2>
      <div className="h-2 w-full overflow-hidden rounded-full bg-ink-800">
        <div className="h-full rounded-full bg-accent transition-all" style={{ width: `${percent}%` }} />
      </div>
      <div className="mt-2 flex justify-between text-[11px] text-slate-400">
        <span className="truncate">{progress?.current ?? '空闲'}</span>
        <span>{progress ? `${progress.done}/${progress.total}` : ''}</span>
      </div>
    </div>
  )
}

function SmallButton({ children, onClick }: { children: React.ReactNode; onClick: () => void }): React.JSX.Element {
  return (
    <button
      onClick={onClick}
      className="rounded-lg border border-ink-600 px-3 py-1.5 text-xs text-slate-200 transition hover:border-accent-dim hover:text-accent"
    >
      {children}
    </button>
  )
}

/** Compact action used by the home account card (皮肤与披风 / 修改信息 / 切换账号). */
function AccountActionButton({
  children,
  onClick,
  disabled,
  accent
}: {
  children: React.ReactNode
  onClick: () => void
  disabled?: boolean
  accent?: boolean
}): React.JSX.Element {
  return (
    <button
      disabled={disabled}
      onClick={onClick}
      className={`rounded-lg border px-2.5 py-1 text-[11px] transition disabled:cursor-not-allowed disabled:opacity-40 ${
        accent
          ? 'border-accent-dim bg-accent/10 text-accent hover:bg-accent/15'
          : 'border-ink-600 text-slate-300 hover:border-accent-dim hover:text-accent'
      }`}
    >
      {children}
    </button>
  )
}

function errText(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}
