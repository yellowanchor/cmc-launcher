import type {
  ExportRequest,
  AccountInfo,
  AccountsView,
  ApiResult,
  Instance,
  JavaCandidate,
  LoaderType,
  LoaderVersionInfo,
  LocalVersionInfo,
  LogLine,
  MemoryOptimizeResult,
  ModFileInfo,
  ModUpdate,
  ModUpdateReport,
  ModUpdateApplyResult,
  ModpackUpdateReport,
  ModpackFormat,
  ModpackInfo,
  ModpackInstallSummary,
  ScreenshotInfo,
  ContentHit,
  ContentInstallPlan,
  ContentInstallResult,
  ContentKind,
  ContentProject,
  ContentSearchResult,
  ContentTarget,
  ContentVersion,
  Progress,
  Settings,
  SystemMemoryView,
  TaskView,
  VersionDetailView,
  VersionSettingPatch,
  VersionSummary,
  PickerIcon,
  ServerEntry,
  ServerPing,
  WindowPreference,
  WindowSizeMode
} from '@shared/types'
import type {
  AiConfig,
  AiConfigView,
  AiEvent,
  AiReportMeta,
  AiReportView,
  AiTestResult
} from '@shared/ai'

export interface AppInfo {
  version: string
  platform: string
  dataRoot: string
  gameDir: string
  dataDir: string
  electron: string
}

export interface InstallSummary {
  versionId: string
  libraries: number
  natives: number
  assets: number
  assetFailures: number
  requiredJavaMajor: number
}

export interface LaunchStateView {
  status: 'idle' | 'preparing' | 'running' | 'exited' | 'crashed'
  instanceId?: string
  pid?: number
  code?: number | null
  exitMessage?: string
}

interface Bridge {
  appInfo: () => Promise<unknown>
  /** Resolve the on-disk path of a File (drag & drop); empty when unavailable. */
  getPathForFile: (file: File) => string
  settings: { get: () => Promise<unknown>; set: (next: Settings) => Promise<unknown> }
  instances: {
    list: () => Promise<unknown>
    create: (input: { versionId: string; name?: string }) => Promise<unknown>
    update: (id: string, patch: Partial<Instance>) => Promise<unknown>
    remove: (id: string) => Promise<unknown>
  }
  versions: {
    list: (includeSnapshots?: boolean) => Promise<unknown>
    local: () => Promise<unknown>
    detail: (id: string) => Promise<unknown>
    update: (id: string, patch: VersionSettingPatch) => Promise<unknown>
    toggleMod: (id: string, file: string, enabled: boolean) => Promise<unknown>
  files: (id: string, folder: string) => Promise<unknown>
  fileIcons: (id: string, folder: string) => Promise<unknown>
  importFiles: (id: string, folder: string) => Promise<unknown>
  toggleFile: (id: string, folder: string, file: string, enabled: boolean) => Promise<unknown>
  screenshots: (id: string) => Promise<unknown>
    pickIcon: (id: string) => Promise<unknown>
    icon: (id: string) => Promise<unknown>
    setIcon: (id: string, iconId: string | null) => Promise<unknown>
    delete: (id: string) => Promise<unknown>
    export: (id: string, request?: ExportRequest) => Promise<unknown>
    exportConfigGet: (id: string) => Promise<unknown>
    exportConfigSet: (id: string, request: ExportRequest) => Promise<unknown>
    serversRead: (id: string) => Promise<unknown>
    serversWrite: (id: string, list: ServerEntry[]) => Promise<unknown>
    serversPing: (ip: string) => Promise<unknown>
    skinGet: (accountId: string) => Promise<unknown>
    skinPreset: (accountId: string, preset: string) => Promise<unknown>
    skinChoose: (accountId: string) => Promise<unknown>
    skinClear: (accountId: string) => Promise<unknown>
    skinApply: (id: string, accountId: string) => Promise<unknown>
    checkModUpdates: (id: string) => Promise<unknown>
    installModsFromFile: (id: string) => Promise<unknown>
    lookupMod: (id: string, file: string) => Promise<unknown>
    testCurseKey: (key: string) => Promise<unknown>
    applyModUpdates: (id: string, updates: unknown[]) => Promise<unknown>
    modpackUpdate: (id: string) => Promise<unknown>
    setAllModsEnabled: (id: string, enabled: boolean) => Promise<unknown>
  }
  icons: { list: () => Promise<unknown> }
  loaders: { list: (type: string, mcVersion: string) => Promise<unknown> }
  content: {
    search: (input: unknown) => Promise<unknown>
    project: (idOrSlug: string) => Promise<unknown>
    versions: (projectId: string, filter: unknown) => Promise<unknown>
    plan: (input: unknown) => Promise<unknown>
    install: (input: unknown) => Promise<unknown>
  }
  installVanilla: (input: unknown) => Promise<unknown>
  installLoader: (input: unknown) => Promise<unknown>
  modpack: {
    pick: () => Promise<unknown>
    pickFolder: () => Promise<unknown>
    inspect: (path: string) => Promise<unknown>
    fromBytes: (name: string, data: ArrayBuffer) => Promise<unknown>
    stageBegin: (name: string) => Promise<unknown>
    stageChunk: (token: string, data: ArrayBuffer) => Promise<unknown>
    stageEnd: (token: string) => Promise<unknown>
    install: (input: unknown) => Promise<unknown>
  }
  pickDirectory: (title?: string, defaultPath?: string) => Promise<unknown>
  launch: { start: (input: unknown) => Promise<unknown>; stop: () => Promise<unknown> }
  java: { list: (force?: boolean) => Promise<unknown> }
  system: {
    memory: (versionId?: string) => Promise<unknown>
    optimizeMemory: () => Promise<unknown>
  }
  accounts: {
    list: () => Promise<unknown>
    addOffline: (name: string) => Promise<unknown>
    select: (id: string) => Promise<unknown>
    rename: (id: string, name: string) => Promise<unknown>
    remove: (id: string) => Promise<unknown>
    skins: () => Promise<unknown>
  }
  appearance: {
    pickBackground: () => Promise<unknown>
    clearBackground: () => Promise<unknown>
    backgroundData: () => Promise<unknown>
  }
  tasks: { list: () => Promise<unknown>; clear: () => Promise<unknown>; cancel: (id: string) => Promise<unknown> }
  ai: {
    config: () => Promise<unknown>
    save: (patch: unknown) => Promise<unknown>
    test: (provider?: string) => Promise<unknown>
    analyze: (reportId: string) => Promise<unknown>
    reports: () => Promise<unknown>
    report: (id: string) => Promise<unknown>
    deleteReport: (id: string) => Promise<unknown>
    openReports: () => Promise<unknown>
    preview: (versionId: string) => Promise<unknown>
  }
  openFolder: (target: string) => Promise<unknown>
  windowMinimize: () => Promise<unknown>
  windowClose: () => Promise<unknown>
  windowResizeStart: (edge: string) => Promise<unknown>
  windowResizeMove: (point: { x: number; y: number }) => Promise<unknown>
  windowResizeEnd: () => Promise<unknown>
  openInstanceFolder: (id: string, kind: string) => Promise<unknown>
  openUrl: (url: string) => Promise<unknown>
  clientLog: (text: string, stream?: string) => Promise<unknown>
  exportLog: (text: string, name?: string) => Promise<unknown>
  on: {
    progress: (cb: (p: Progress) => void) => () => void
    log: (cb: (line: LogLine) => void) => () => void
    launch: (cb: (state: LaunchStateView) => void) => () => void
    tasks: (cb: (tasks: TaskView[]) => void) => () => void
    ai: (cb: (event: AiEvent) => void) => () => void
  }
}

declare global {
  interface Window {
    cmc: Bridge
  }
}

const bridge = window.cmc

/** Unwrap an ApiResult, turning a failure into a thrown Error carrying the message. */
export async function unwrap<T>(promise: Promise<unknown>): Promise<T> {
  const result = (await promise) as ApiResult<T>
  if (!result.ok) throw new Error(result.message)
  return result.data
}

export const appInfo = (): Promise<AppInfo> => unwrap<AppInfo>(bridge.appInfo())

/** Download / install jobs shown on the 任务管理 page. */
export const tasks = {
  list: (): Promise<TaskView[]> => unwrap<TaskView[]>(bridge.tasks.list()),
  clear: (): Promise<TaskView[]> => unwrap<TaskView[]>(bridge.tasks.clear()),
  cancel: (id: string): Promise<TaskView[]> => unwrap<TaskView[]>(bridge.tasks.cancel(id))
}

export const versions = (includeSnapshots = false): Promise<VersionSummary[]> =>
  unwrap<VersionSummary[]>(bridge.versions.list(includeSnapshots))

export const localVersions = (): Promise<LocalVersionInfo[]> =>
  unwrap<LocalVersionInfo[]>(bridge.versions.local())

export const versionDetail = (id: string): Promise<VersionDetailView> =>
  unwrap<VersionDetailView>(bridge.versions.detail(id))

export const updateVersion = (id: string, patch: VersionSettingPatch): Promise<VersionDetailView> =>
  unwrap<VersionDetailView>(bridge.versions.update(id, patch))

export const toggleMod = (id: string, file: string, enabled: boolean): Promise<VersionDetailView> =>
  unwrap<VersionDetailView>(bridge.versions.toggleMod(id, file, enabled))

/** Files of one content folder of a version (mods / resourcepacks / shaderpacks / datapacks). */
export const versionFiles = (id: string, folder: string): Promise<ModFileInfo[]> =>
  unwrap<ModFileInfo[]>(bridge.versions.files(id, folder))

/** Copy archives from disk into a version folder; returns the refreshed list. */
export const importVersionFiles = (
  id: string,
  folder: 'resourcepacks' | 'shaderpacks' | 'datapacks'
): Promise<{ copied: number; files: ModFileInfo[] }> =>
  unwrap<{ copied: number; files: ModFileInfo[] }>(bridge.versions.importFiles(id, folder))

/** `pack.png` / jar icons for a version folder, keyed by file name. */
export const versionFileIcons = (
  id: string,
  folder: 'mods' | 'resourcepacks' | 'shaderpacks' | 'datapacks'
): Promise<Record<string, string | null>> =>
  unwrap<Record<string, string | null>>(bridge.versions.fileIcons(id, folder))

export const toggleVersionFile = (
  id: string,
  folder: string,
  file: string,
  enabled: boolean
): Promise<VersionDetailView> => unwrap<VersionDetailView>(bridge.versions.toggleFile(id, folder, file, enabled))

/** Screenshots of one version, newest first, each with a 360px JPEG thumbnail. */
export const versionScreenshots = (id: string): Promise<ScreenshotInfo[]> =>
  unwrap<ScreenshotInfo[]>(bridge.versions.screenshots(id))

/** Opens the file picker, copies the image into the version folder, returns the new detail. */
export const pickVersionIcon = (id: string): Promise<VersionDetailView> =>
  unwrap<VersionDetailView>(bridge.versions.pickIcon(id))

/** Deletes the whole version folder (saves, mods, config) — ask for confirmation first. */
/** Custom title bar (frame: false) — these drive the real window. */
export const windowMinimize = (): Promise<unknown> => bridge.windowMinimize()
export const windowClose = (): Promise<unknown> => bridge.windowClose()
/** Edge resizing for the borderless window (see ResizeHandles.tsx). */
export const resizeWindowStart = (edge: string): Promise<unknown> => bridge.windowResizeStart(edge)
export const resizeWindowMove = (point: { x: number; y: number }): Promise<unknown> =>
  bridge.windowResizeMove(point)
export const resizeWindowEnd = (): Promise<unknown> => bridge.windowResizeEnd()

export const deleteVersion = (id: string): Promise<boolean> => unwrap<boolean>(bridge.versions.delete(id))

export interface ExportResult {
  path: string
  versionId: string
  resolved: number
  bundled: number
  skipped: number
}

/** Exports the version as a `.mrpack`; null when the save dialog is cancelled. */
export const exportVersion = (id: string, request: ExportRequest): Promise<ExportResult | null> =>
  unwrap<ExportResult | null>(bridge.versions.export(id, request))

/** Saved 「导出配置」 of one version (name / pack version / checklist). */
export const readExportConfig = (id: string): Promise<ExportRequest | null> =>
  unwrap<ExportRequest | null>(bridge.versions.exportConfigGet(id))

export const saveExportConfig = (id: string, request: ExportRequest): Promise<boolean> =>
  unwrap<boolean>(bridge.versions.exportConfigSet(id, request))

/** `servers.dat` of one version (the in-game multiplayer list). */
export const readServers = (id: string): Promise<ServerEntry[]> =>
  unwrap<ServerEntry[]>(bridge.versions.serversRead(id))

/** Writes the list back; the main process keeps a one-time `servers.dat.bak`. */
export const writeServers = (id: string, list: ServerEntry[]): Promise<ServerEntry[]> =>
  unwrap<ServerEntry[]>(bridge.versions.serversWrite(id, list))

/** TCP reachability probe used for the latency badge. */
export const pingServer = (ip: string): Promise<ServerPing> =>
  unwrap<ServerPing>(bridge.versions.serversPing(ip))

/** Cached offline skin of an account, as a data URL for the preview. */
export type SkinView = { file: string; dataUrl: string; preset: 'steve' | 'alex' | null }

/** Data URLs of every cached offline skin, keyed by account id. */
export const accountSkins = (): Promise<Record<string, string | null>> =>
  unwrap<Record<string, string | null>>(bridge.accounts.skins())

export const getSkin = (accountId: string): Promise<SkinView | null> =>
  unwrap<SkinView | null>(bridge.versions.skinGet(accountId))

export const presetSkin = (accountId: string, preset: 'steve' | 'alex' | 'random'): Promise<SkinView | null> =>
  unwrap<SkinView | null>(bridge.versions.skinPreset(accountId, preset))

/** Native picker; returns the cached skin or null when the user cancelled. */
export const chooseSkin = (accountId: string): Promise<SkinView | null> =>
  unwrap<SkinView | null>(bridge.versions.skinChoose(accountId))

export const clearSkin = (accountId: string): Promise<null> =>
  unwrap<null>(bridge.versions.skinClear(accountId))

export const applySkin = (
  id: string,
  accountId: string
): Promise<{ pack: string | null; csl: string | null }> =>
  unwrap<{ pack: string | null; csl: string | null }>(bridge.versions.skinApply(id, accountId))

/** Custom icon as a `data:` URL so the renderer never needs `file://` access. */
export const versionIcon = (id: string): Promise<string | null> =>
  unwrap<string | null>(bridge.versions.icon(id))

/** Silent mod update check against Modrinth; nothing is downloaded or replaced. */
export const checkModUpdates = (id: string): Promise<ModUpdateReport> =>
  unwrap<ModUpdateReport>(bridge.versions.checkModUpdates(id))

/** What Modrinth knows about one local jar (title/description/icon). */
export interface ModLookup {
  found: boolean
  title: string
  description: string
  categories: string[]
  iconUrl: string | null
  pageUrl: string | null
  versionNumber: string
  loaders: string[]
}

export const lookupMod = (id: string, file: string): Promise<ModLookup> =>
  unwrap<ModLookup>(bridge.versions.lookupMod(id, file))

export const testCurseKey = (key: string): Promise<{ ok: boolean; message: string }> =>
  unwrap<{ ok: boolean; message: string }>(bridge.versions.testCurseKey(key))

export const applyModUpdates = (
  id: string,
  updates: ModUpdate[]
): Promise<ModUpdateApplyResult> =>
  unwrap<ModUpdateApplyResult>(bridge.versions.applyModUpdates(id, updates))

export const checkModpackUpdate = (id: string): Promise<ModpackUpdateReport> =>
  unwrap<ModpackUpdateReport>(bridge.versions.modpackUpdate(id))

/** Copy jars picked from disk into this version's `mods/` folder. */
export const installModsFromFile = (id: string): Promise<{ copied: number; detail: VersionDetailView }> =>
  unwrap<{ copied: number; detail: VersionDetailView }>(bridge.versions.installModsFromFile(id))

/** Enable or disable every mod in one go (PCL2's 全选 button). */
export const setAllModsEnabled = (id: string, enabled: boolean): Promise<VersionDetailView> =>
  unwrap<VersionDetailView>(bridge.versions.setAllModsEnabled(id, enabled))

/** Resource centre (Modrinth). */
export const searchContent = (input: {
  kind: ContentKind
  source?: string
  query?: string
  mcVersion?: string
  loader?: string
  category?: string
  limit?: number
  offset?: number
  sortBy?: string
}): Promise<ContentSearchResult> => unwrap<ContentSearchResult>(bridge.content.search(input))

export const contentProject = (idOrSlug: string): Promise<ContentProject> =>
  unwrap<ContentProject>(bridge.content.project(idOrSlug))

export const contentVersions = (
  projectId: string,
  filter: { mcVersion?: string; loader?: string } = {}
): Promise<ContentVersion[]> => unwrap<ContentVersion[]>(bridge.content.versions(projectId, filter))

export const contentPlan = (input: {
  projectVersionId: string
  mcVersion: string
  loader: string
}): Promise<ContentInstallPlan> => unwrap<ContentInstallPlan>(bridge.content.plan(input))

export const contentInstall = (input: {
  versionId: string
  projectVersionId: string
  target: ContentTarget
  includeDependencies?: boolean
}): Promise<ContentInstallResult> => unwrap<ContentInstallResult>(bridge.content.install(input))

/** Built-in icon library (shipped art plus anything dropped into `CMC/icons/`). */
export const iconList = (): Promise<PickerIcon[]> => unwrap<PickerIcon[]>(bridge.icons.list())

/** Apply one of the built-in icons to a version, or `null` for "automatic". */
export const setVersionIcon = (id: string, iconId: string | null): Promise<VersionDetailView> =>
  unwrap<VersionDetailView>(bridge.versions.setIcon(id, iconId))

export const loaderVersions = (type: string, mcVersion: string): Promise<LoaderVersionInfo[]> =>
  unwrap<LoaderVersionInfo[]>(bridge.loaders.list(type, mcVersion))

export const settings = {
  get: (): Promise<Settings> => unwrap<Settings>(bridge.settings.get()),
  set: (next: Settings): Promise<Settings> => unwrap<Settings>(bridge.settings.set(next))
}

export const instances = {
  list: (): Promise<Instance[]> => unwrap<Instance[]>(bridge.instances.list()),
  create: (versionId: string, name?: string): Promise<Instance> =>
    unwrap<Instance>(bridge.instances.create({ versionId, name })),
  update: (id: string, patch: Partial<Instance>): Promise<Instance | null> =>
    unwrap<Instance | null>(bridge.instances.update(id, patch)),
  remove: (id: string): Promise<boolean> => unwrap<boolean>(bridge.instances.remove(id))
}

export const installVanilla = (input: { versionId: string; name?: string }): Promise<InstallSummary> =>
  unwrap<InstallSummary>(bridge.installVanilla(input))

/** One-click Fabric / Quilt install for mcVersion. */
export const installLoader = (input: {
  mcVersion: string
  type: LoaderType
  version: string
  name?: string
}): Promise<InstallSummary> => unwrap<InstallSummary>(bridge.installLoader(input))

export const launch = {
  start: (input: {
    instanceId?: string
    versionId: string
    username: string
    memoryMB?: number
  }): Promise<{ pid: number | null }> => unwrap<{ pid: number | null }>(bridge.launch.start(input)),
  stop: (): Promise<boolean> => unwrap<boolean>(bridge.launch.stop())
}

export interface AiConfigPatch {
  config?: Partial<AiConfig>
  keys?: { http?: string; anthropic?: string; allowPlain?: boolean }
}

export interface AiAnalyzeOutcome {
  ok: boolean
  message?: string
  markdown?: string
}

export interface AiPreview {
  json: string
  bytes: number
  notes: string[]
}

export const ai = {
  config: (): Promise<AiConfigView> => unwrap<AiConfigView>(bridge.ai.config()),
  save: (patch: AiConfigPatch): Promise<AiConfigView> => unwrap<AiConfigView>(bridge.ai.save(patch)),
  test: (provider?: 'http' | 'anthropic' | 'agent'): Promise<AiTestResult> =>
    unwrap<AiTestResult>(bridge.ai.test(provider)),
  analyze: (reportId: string): Promise<AiAnalyzeOutcome> =>
    unwrap<AiAnalyzeOutcome>(bridge.ai.analyze(reportId)),
  reports: (): Promise<AiReportMeta[]> => unwrap<AiReportMeta[]>(bridge.ai.reports()),
  report: (id: string): Promise<AiReportView> => unwrap<AiReportView>(bridge.ai.report(id)),
  deleteReport: (id: string): Promise<boolean> => unwrap<boolean>(bridge.ai.deleteReport(id)),
  openReports: (): Promise<string> => unwrap<string>(bridge.ai.openReports()),
  preview: (versionId: string): Promise<AiPreview> => unwrap<AiPreview>(bridge.ai.preview(versionId))
}

export const javaList = (force = false): Promise<JavaCandidate[]> =>
  unwrap<JavaCandidate[]>(bridge.java.list(force))

export const systemMemory = (versionId?: string): Promise<SystemMemoryView> =>
  unwrap<SystemMemoryView>(bridge.system.memory(versionId))

export const optimizeMemory = (): Promise<MemoryOptimizeResult> =>
  unwrap<MemoryOptimizeResult>(bridge.system.optimizeMemory())

export const accounts = {
  list: (): Promise<AccountsView> => unwrap<AccountsView>(bridge.accounts.list()),
  addOffline: (name: string): Promise<AccountsView> => unwrap<AccountsView>(bridge.accounts.addOffline(name)),
  select: (id: string): Promise<AccountsView> => unwrap<AccountsView>(bridge.accounts.select(id)),
  rename: (id: string, name: string): Promise<AccountsView> =>
    unwrap<AccountsView>(bridge.accounts.rename(id, name)),
  remove: (id: string): Promise<AccountsView> => unwrap<AccountsView>(bridge.accounts.remove(id))
}

export const appearance = {
  pickBackground: (): Promise<Settings> => unwrap<Settings>(bridge.appearance.pickBackground()),
  clearBackground: (): Promise<Settings> => unwrap<Settings>(bridge.appearance.clearBackground()),
  backgroundData: (): Promise<string | null> => unwrap<string | null>(bridge.appearance.backgroundData())
}

/**
 * "Open folder" buttons used to swallow every failure, so a denied Explorer
 * launch looked like a dead button. Surface the reason through the app-wide
 * toast (`cmc:error`) and keep rejecting for callers that want to handle it.
 */
const reportOpenFailure = (error: unknown): never => {
  const message = error instanceof Error ? error.message : String(error)
  window.dispatchEvent(new CustomEvent('cmc:error', { detail: message }))
  throw error
}

export const openFolder = (target: string): Promise<string> =>
  unwrap<string>(bridge.openFolder(target)).catch(reportOpenFailure)

export const openInstanceFolder = (id: string, kind: string): Promise<string> =>
  unwrap<string>(bridge.openInstanceFolder(id, kind)).catch(reportOpenFailure)

/** Open a link in the system browser (only http/https survive the IPC guard). */
export const openUrl = (url: string): Promise<boolean> => unwrap<boolean>(bridge.openUrl(url))

/** Push a renderer-side diagnostic line into the launcher log panel. */
export const clientLog = (text: string, stream?: string): void => {
  void bridge.clientLog(text, stream).catch(() => undefined)
}

/** Save the log panel contents through a native save dialog; resolves to the path. */
export const exportLog = (text: string, name?: string): Promise<string | false> =>
  unwrap<string | false>(bridge.exportLog(text, name))

/** Path of a dropped File. Electron 32+ removed `File.path`, so ask the preload. */
export const getPathForFile = (file: File): string => {
  try {
    return bridge.getPathForFile(file) || ''
  } catch {
    return ''
  }
}

/** Pick a pack archive, then inspect it before importing anything. */
export const pickModpack = (): Promise<ModpackInfo | null> => unwrap<ModpackInfo | null>(bridge.modpack.pick())

/** Pick a folder-style pack ("懒人包"). */
export const pickModpackFolder = (): Promise<ModpackInfo | null> =>
  unwrap<ModpackInfo | null>(bridge.modpack.pickFolder())

export const inspectModpack = (path: string): Promise<ModpackInfo> =>
  unwrap<ModpackInfo>(bridge.modpack.inspect(path))

/**
 * Fallback used when the dropped file has no readable path (Electron blocks
 * `File.path` since v32): hand the bytes to the main process to stage.
 */
export const inspectModpackBytes = (name: string, data: ArrayBuffer): Promise<ModpackInfo> =>
  unwrap<ModpackInfo>(bridge.modpack.fromBytes(name, data))

/**
 * Stream a dropped file into the launcher's staging folder.
 *
 * Used when the drop arrives without a usable path: the renderer slices the
 * blob so a multi-gigabyte pack never has to sit in memory in one piece.
 */
export async function stageModpackFile(file: File, onProgress?: (done: number, total: number) => void): Promise<ModpackInfo> {
  const begun = await unwrap<{ token: string; path: string }>(bridge.modpack.stageBegin(file.name))
  const chunkSize = 32 * 1024 * 1024
  let offset = 0
  while (offset < file.size) {
    const slice = file.slice(offset, Math.min(offset + chunkSize, file.size))
    await bridge.modpack.stageChunk(begun.token, await slice.arrayBuffer())
    offset += chunkSize
    onProgress?.(Math.min(offset, file.size), file.size)
  }
  return unwrap<ModpackInfo>(bridge.modpack.stageEnd(begun.token))
}

export const installModpack = (input: {
  path: string
  name?: string
  destDir?: string
}): Promise<ModpackInstallSummary> => unwrap<ModpackInstallSummary>(bridge.modpack.install(input))

/** Native folder picker, used to choose where a fat pack gets extracted. */
export const pickDirectory = (title?: string, defaultPath?: string): Promise<string | null> =>
  unwrap<string | null>(bridge.pickDirectory(title, defaultPath))

export const on = bridge.on

export type {
  AccountInfo,
  AccountsView,
  AiReportMeta,
  ApiResult,
  ContentHit,
  ContentInstallPlan,
  ContentInstallResult,
  ContentKind,
  ContentProject,
  ContentSearchResult,
  ContentTarget,
  ContentVersion,
  Instance,
  JavaCandidate,
  LoaderType,
  LoaderVersionInfo,
  LocalVersionInfo,
  LogLine,
  MemoryOptimizeResult,
  ModFileInfo,
  ModUpdate,
  ModUpdateApplyResult,
  ModUpdateReport,
  ModpackFormat,
  ModpackInfo,
  ModpackInstallSummary,
  Progress,
  ScreenshotInfo,
  Settings,
  SystemMemoryView,
  TaskView,
  VersionDetailView,
  ModpackUpdateReport,
  VersionSettingPatch,
  VersionSummary,
  PickerIcon,
  ServerEntry,
  ServerPing,
  WindowPreference,
  WindowSizeMode
}

