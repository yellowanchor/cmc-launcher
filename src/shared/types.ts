export type LoaderType = 'vanilla' | 'fabric' | 'forge' | 'neoforge' | 'quilt'

export interface LoaderInfo {
  type: LoaderType
  version: string | null
}

export interface Instance {
  id: string
  name: string
  /** Free-form note shown in the version settings page. */
  description?: string
  mcVersion: string
  loader: LoaderInfo
  javaPath: string | null
  /**
   * Per-version heap override in MB. `null` means "follow the global memory
   * setting" (auto or custom), which is what PCL-like launchers do by default.
   */
  memoryMB: number | null
  jvmArgs: string[]
  /** 高级设置 → 游戏参数, appended after the vanilla arguments. */
  gameArgs?: string[]
  /** 高级设置 → 启动前执行命令（在游戏目录里用 cmd /c 执行，失败会中断启动）。 */
  preLaunchCommand?: string
  /** 高级设置 → 禁止更新 Mod：跳过 Mod 更新检查。 */
  noModUpdate?: boolean
  /** 高级设置 → 自动进入服务器（`host` 或 `host:port`）. */
  autoJoinServer?: string
  /** When set, this instance keeps its files there instead of .minecraft or ersions/<id>. */
  gameDir?: string | null
  createdAt: string
  lastPlayed: string | null
  source: { type: 'manual' | 'modpack'; projectId: string | null; versionId: string | null }
  isolation: boolean
  /**
   * Per-version game window preference. Missing or `null` means "follow the global
   * window setting"; the version-level choice always wins over the global one.
   */
  window?: WindowPreference | null
  /**
   * Custom version icon: absolute path to a copied image inside
   * `versions/<id>/CMC/`. Missing or `null` falls back to the built-in loader icon.
   */
  icon?: string | null
}

/** One saved game-window choice (global setting and per-version override share it). */
export interface WindowPreference {
  mode: WindowSizeMode
  width: number
  height: number
}

export interface JavaCandidate {
  path: string
  major: number
  version: string
  arch: string
  vendor: string
  home: string | null
  source: string
}

export type ProcessPriority = 'high' | 'normal' | 'low'

/**
 * Window size handed to the game (PCL's `LaunchArgumentWindowType`):
 * `fullscreen` → `--fullscreen`, `default` → 854×480, `launcher` → same client
 * area as the launcher window, `custom` → width/height, `maximized` → the
 * primary screen's work area.
 */
export type WindowSizeMode = 'fullscreen' | 'default' | 'launcher' | 'custom' | 'maximized'

/**
 * What the launcher window does once the game is running (PCL's
 * `LaunchArgumentVisible`): `close` quits the launcher and leaves the game alive,
 * `hide-exit-close` hides then quits when the game exits, `hide-exit-reopen` hides
 * then comes back, `minimize` minimizes, `keep` (PCL's default) does nothing.
 */
export type LauncherVisibility = 'close' | 'hide-exit-close' | 'hide-exit-reopen' | 'minimize' | 'keep'

/**
 * Garbage collector presets, named after PCL's 「内存管理」 combobox
 * (`LaunchAdvanceGC` 0..4 in the upstream source).
 */
export type GcMode = 'auto-zgc' | 'generational-zgc' | 'g1gc' | 'tuned-g1gc' | 'custom'

export interface Settings {
  /**
   * `auto` sizes the heap from free physical memory (and the version's mod
   * count) at launch time; `custom` uses `memoryMB` verbatim.
   */
  memoryMode: 'auto' | 'custom'
  /** Custom heap size in MB; only used when `memoryMode === 'custom'`. */
  memoryMB: number
  /** Trim the working sets of running processes right before the game starts. */
  memoryOptimize: boolean
  /**
   * Windows priority class handed to the game process right after spawn.
   * `high` → `AboveNormal`, `normal` → `Normal`, `low` → `BelowNormal` (same
   * mapping PCL uses); `normal` is PCL's own default.
   */
  processPriority: ProcessPriority
  /** What the launcher window does after the game starts (and when it exits). */
  launcherVisibility: LauncherVisibility
  /** How big the game window should be (see {@link WindowSizeMode}). */
  /** Default isolation for newly created versions (PCL 「版本隔离」). */
  versionIsolation: boolean
  windowMode: WindowSizeMode
  /** Custom window width in pixels; only used when `windowMode === 'custom'`. */
  windowWidth: number
  /** Custom window height in pixels; only used when `windowMode === 'custom'`. */
  windowHeight: number
  /**
   * Which garbage collector arguments the launcher adds. Mirrors PCL's 「内存管理」
   * (`LaunchAdvanceGC`): the ZGC modes fall back to G1GC on old Java / old Windows,
   * `custom` adds nothing and leaves the JVM arguments alone.
   */
  gcMode: GcMode
  javaPath: string | null
  jvmArgs: string[]
  download: {
    source: 'official-first' | 'mirror-first'
    /** Source used for the version manifest (PCL separates it from file downloads). */
    versionSource: 'official-first' | 'mirror-first'
    concurrency: number
    timeoutMs: number
    /** KB/s cap for downloads; 0 = unlimited. */
    speedLimitKb: number
  }
  /** Network knobs PCL exposes under 「设置 → 下载」/「网络」. */
  network: {
    /** Retries per failed file download. */
    retries: number
    /** Proxy for every Electron request, e.g. `http://127.0.0.1:7890`; empty = system. */
    proxy: string
  }
  /** Verify TLS certificates; off = accept self-signed proxies (PCL's SSL switch). */
  verifySsl: boolean
  /** Resource-centre naming preferences. */
  community: {
    /** How a downloaded mod / pack file is named on disk. */
    /** PCL2-style file naming for downloaded content. */
    fileNameFormat: 'bracket-full' | 'bracket' | 'name-first' | 'name-last' | 'original'
    /** Which string leads the Mod management row: the jar name or the file name. */
    modStyle: 'name-first' | 'file-first'
  }
  /** Ask Minecraft to switch its language to Chinese when it has none saved. */
  languageAutoZh: boolean
  /** First-run guide card on the play tab; dismissed forever once false. */
  firstRun?: boolean
  /** Look-and-feel switches (PCL 「个性化」). */
  interface: {
    /** Page/list transitions; turning it off also disables hover easing. */
    animations: boolean
    /** Motion speed multiplier: 0.5 = half speed, 2 = twice as fast. */
    animSpeed: number
  }
  /** Cloud saves (WebDAV). The password lives in `CMC/cloud.json`, never here. */
  cloud: {
    enabled: boolean
    /** Collection URL, e.g. `https://dav.jianguoyun.com/dav/`. */
    url: string
    user: string
    /** Remote folder that holds `<version>/<world>.zip`. */
    remoteDir: string
  }
  curseForgeKey: string
  msClientId: string
  closeToTray: boolean
  theme: 'dark' | 'light'
  /** Absolute path of the launcher background image (kept inside CMC/background). */
  backgroundImage: string | null
  /**
   * Show the live log panel next to the main content. PCL hides it behind
   * 「隐藏 / 显示」 too, so it defaults to off (see 更多 → 功能显示).
   */
  showLogPanel: boolean
}

export type AccountType = 'offline' | 'msa' | 'authlib'

/** Account row rendered by the launcher; secrets never leave the main process. */
export interface AccountInfo {
  id: string
  name: string
  type: AccountType
  uuid: string
  lastUsed: number
  hasTokens: boolean
}

export interface AccountsView {
  current: string | null
  accounts: AccountInfo[]
}

export type ProgressPhase =
  | 'prepare'
  | 'manifest'
  | 'version'
  | 'installer'
  | 'client'
  | 'libraries'
  | 'natives'
  | 'assets'
  | 'modpack'
  /** Network phase while importing a pack (kept apart so 磁盘速度 stays disk-only). */
  | 'modpackDownload'
  | 'done'
  | 'error'

export interface Progress {
  phase: ProgressPhase
  done: number
  total: number
  bytesDone: number
  bytesTotal: number
  current: string
  message?: string
}

export interface LaunchState {
  status: 'idle' | 'preparing' | 'running' | 'exited' | 'crashed'
  instanceId?: string
  pid?: number
  code?: number | null
  exitMessage?: string
}

/** One stage of a long job, the way PCL2 shows them in 任务管理. */
export type TaskStepStatus = 'pending' | 'running' | 'done' | 'failed'

export interface TaskStep {
  id: string
  label: string
  status: TaskStepStatus
  done: number
  total: number
}

export interface TaskView {
  id: string
  title: string
  kind: 'install' | 'java' | 'launch'
  status: 'running' | 'done' | 'failed'
  steps: TaskStep[]
  bytesDone: number
  bytesTotal: number
  /** Bytes per second over the last few samples (0 when idle). */
  speedBps: number
  /** Disk write throughput during extraction (kept apart from speedBps). */
  diskBps: number
  /** Bytes written so far by the disk phase, used to compute diskBps. */
  diskBytesDone?: number
  /** Files still missing right now — PCL2's 剩余文件. */
  remaining: number
  message?: string
  startedAt: number
  updatedAt: number
}

export interface LogLine {
  time: string
  stream: 'stdout' | 'stderr' | 'system'
  text: string
}

export interface VersionSummary {
  id: string
  type: string
  releaseTime: string
}

/** A version directory that exists on disk, shown on the home screen. */
export interface LocalVersionInfo {
  id: string
  /** Display name: the instance name when one was saved, else the version id. */
  name: string
  installed: boolean
  mainClass: string | null
  requiredJavaMajor: number | null
  mcVersion: string
  loader: { type: string; version: string | null } | null
  hasJar: boolean
  installedAt: string | null
  /** Custom icon path saved in `versions/<id>/CMC/instance.json`, else `null`. */
  icon: string | null
}

export interface LoaderVersionInfo {
  type: LoaderType
  version: string
  stable: boolean
  releasedAt: string | null
}

/** One file inside `<游戏目录>/mods`; disabled mods keep the `.disabled` suffix. */
export interface ModFileInfo {
  /** File name on disk, e.g. `sodium.jar.disabled`. */
  file: string
  /** Display name with the `.jar[.disabled]` suffix stripped. */
  name: string
  size: number
  enabled: boolean
}

/** One screenshot of a version, with a small JPEG preview. */
export interface ScreenshotInfo {
  file: string
  size: number
  /** File mtime (ms), used for newest-first ordering. */
  updatedAt: number
  /** `data:image/jpeg;base64,…` thumbnail, or null when it cannot be decoded. */
  dataUrl: string | null
}

/** One jar that has a newer build on Modrinth (silent hint, never auto-applied). */
export interface ModUpdate {
  file: string
  name: string
  iconUrl: string | null
  currentVersion: string
  latestVersion: string
  /** Modrinth release channel: release / beta / alpha. */
  releaseType: string
  projectId: string
  slug: string | null
  pageUrl: string
  changelog: string | null
  /** Modrinth version id of the replacement file. */
  versionId: string
  downloadUrl: string | null
  fileName: string | null
  sha1: string | null
  fileSize: number | null
}

/** Result of one-click batch update, shown under the update list. */
export interface ModUpdateApplyResult {
  updated: number
  failed: { file: string; reason: string }[]
  /** Where the replaced jars were moved, relative to the mods folder. */
  backupDir: string | null
}

/** Modpack update check for an instance that came from a Modrinth pack. */
export interface ModpackUpdateReport {
  hasSource: boolean
  currentVersionId: string | null
  latest: {
    versionId: string
    versionNumber: string
    name: string
    datePublished: string
    pageUrl: string
    downloadUrl: string | null
    fileName: string | null
  } | null
  hasUpdate: boolean
  message?: string
}

export interface ModUpdateReport {
  checkedAt: string
  mcVersion: string
  loader: LoaderType
  /** Jars scanned in `mods/`. */
  total: number
  /** Jars Modrinth recognised (the rest are local or unpublished). */
  known: number
  updates: ModUpdate[]
  error: string | null
}

/** Resource-centre categories, mapped to Modrinth `project_type`. */
export type ContentKind = 'mod' | 'modpack' | 'resourcepack' | 'shader' | 'datapack'

/** Where a downloaded file lands inside the version's game directory. */
export type ContentTarget = 'mods' | 'resourcepacks' | 'shaderpacks' | 'datapacks'

export type ContentSource = 'modrinth' | 'curseforge'

export interface ContentHit {
  id: string
  slug: string
  title: string
  description: string
  iconUrl: string | null
  downloads: number
  follows: number
  /** Modrinth tags: loader ids and categories share this list. */
  categories: string[]
  /** Loader ids only (`fabric`, `neoforge`, …). */
  loaders: string[]
  /** Every Minecraft version the project published for, newest first. */
  mcVersions: string[]
  updated: string
  kind: ContentKind
  source: ContentSource
}

export interface ContentSearchResult {
  hits: ContentHit[]
  total: number
  offset: number
  limit: number
}

export interface ContentDependency {
  projectId: string | null
  versionId: string | null
  kind: 'required' | 'optional' | 'incompatible' | 'embedded'
}

export interface ContentVersion {
  id: string
  projectId: string
  name: string
  versionNumber: string
  releaseType: string
  gameVersions: string[]
  loaders: string[]
  downloads: number
  datePublished: string
  changelog: string | null
  fileName: string
  fileUrl: string
  fileSize: number
  sha1: string | null
  dependencies: ContentDependency[]
}

export interface ContentProject extends ContentHit {
  body: string
  sourceUrl: string | null
  published: string
}

/** One downloadable file of an install plan (root project or a required dependency). */
export interface ContentPlanItem {
  projectId: string
  slug: string | null
  title: string
  versionId: string
  versionNumber: string
  fileName: string
  url: string
  size: number
  sha1: string | null
  dependency: boolean
}

export interface ContentInstallPlan {
  root: ContentPlanItem
  dependencies: ContentPlanItem[]
  unresolved: { projectId: string; title: string; reason: string }[]
}

export interface ContentInstallResult {
  versionId: string
  target: ContentTarget
  installed: string[]
  failed: { file: string; reason: string }[]
}

/** Pack formats the importer understands (all are ZIP containers). */
export type ModpackFormat = 'modrinth' | 'curseforge' | 'multimc' | 'hmcl' | 'generic'

/** What the import dialog shows before anything is downloaded. */
export interface ModpackInfo {
  path: string
  fileName: string
  format: ModpackFormat
  /** `index` = small pack with a download list; `fat` = whole game tree (懒人包). */
  kind: 'index' | 'fat'
  name: string
  packVersion: string | null
  author: string | null
  mcVersion: string | null
  loader: LoaderInfo | null
  fileCount: number
  unresolvedCount: number
  overrideDirs: string[]
  copyEverything: boolean
  /** Version id shipped inside a fat pack, if any. */
  shippedVersion: string | null
  /** Default extraction target for fat packs. */
  suggestedDest: string
  warnings: string[]
}

export interface ModpackInstallSummary {
  versionId: string
  format: ModpackFormat
  name: string
  mcVersion: string
  loader: LoaderInfo | null
  installedFiles: number
  failedFiles: number
  unresolved: string[]
  warnings: string[]
  destDir: string
}

/** Everything the per-version settings page needs, in one round trip. */
export interface VersionDetailView {
  id: string
  name: string
  description: string
  mcVersion: string
  loader: LoaderInfo
  installed: boolean
  requiredJavaMajor: number | null
  /** Effective heap size used for this version right now (MB). */
  memoryMB: number
  /** True when the version uses the global memory setting instead of an override. */
  memoryFollowsGlobal: boolean
  /** Value inherited from the global settings (auto-computed or custom). */
  globalMemoryMB: number
  javaPath: string | null
  jvmArgs: string[]
  gameArgs: string[]
  preLaunchCommand: string
  noModUpdate: boolean
  autoJoinServer: string
  isolation: boolean
  /** Effective window preference for this version (override or the global one). */
  window: WindowPreference
  /** True when the version inherits the global window setting. */
  windowFollowsGlobal: boolean
  /** The global window setting, shown in the "跟随全局" label. */
  globalWindow: WindowPreference
  /** Absolute path of a custom icon, or `null` when the built-in loader icon is used. */
  icon: string | null
  versionDir: string
  gameDir: string
  mods: ModFileInfo[]
}

/** One entry of the multiplayer list stored in `servers.dat`. */
export interface ServerEntry {
  name: string
  /** `host` or `host:port` exactly as Minecraft expects it. */
  ip: string
  /** Base64 PNG data (no `data:` prefix); only present once the server sends an icon. */
  icon?: string | null
  /** Whether the client should apply the server's resource pack. */
  acceptTextures?: boolean
  hidden?: boolean
}

/** Result of one TCP reachability probe of a server address. */
export interface ServerPing {
  ip: string
  /** Handshake time in ms, or `null` when nothing is listening / it timed out. */
  ms: number | null
}

/** Writable subset of a version's settings. */
export interface VersionSettingPatch {
  name?: string
  description?: string
  /** `null` clears the override and follows the global memory setting. */
  memoryMB?: number | null
  javaPath?: string | null
  jvmArgs?: string[]
  gameArgs?: string[]
  preLaunchCommand?: string
  noModUpdate?: boolean
  autoJoinServer?: string
  isolation?: boolean
  /** `null` clears the override and follows the global window setting. */
  window?: WindowPreference | null
  /** `null` removes the custom icon and falls back to the built-in loader icon. */
  icon?: string | null
}

/** One entry of the version-icon picker (shipped icon or a user file). */
export interface PickerIcon {
  /** `builtin:<group/name>`, `user:<file>`; `null` stands for "automatic". */
  id: string
  label: string
  /** `data:` URL so the renderer (an http page) can show it. */
  dataUrl: string
  source: 'builtin' | 'user'
}

/** System memory picture behind the "内存分配" card. */
export interface SystemMemoryView {
  totalMB: number
  /** Physical memory currently in use by everything (total - available). */
  usedMB: number
  availableMB: number
  /** Heap size the selected version would get right now (MB). */
  gameMB: number
  /**
   * Whether `gameMB` still comes from the global setting. `false` means the
   * selected version carries its own override in `versions/<id>/CMC/instance.json`.
   */
  followsGlobal: boolean
  /** What the automatic sizing would pick for the selected version (MB). */
  autoMB: number
  memoryMode: 'auto' | 'custom'
  customMB: number
  memoryOptimize: boolean
  modCount: number
  /** Version supports mods (i.e. it is not a plain vanilla install). */
  modable: boolean
}

export interface MemoryOptimizeResult {
  ok: boolean
  beforeMB: number
  afterMB: number
  freedMB: number
  message: string
}

export type ApiErrorCode =
  | 'NETWORK'
  | 'HASH_MISMATCH'
  | 'NOT_FOUND'
  | 'NO_JAVA'
  | 'ZIP_INVALID'
  | 'AUTH_FAILED'
  | 'DISK_FULL'
  | 'INVALID_ARG'
  | 'CANCELLED'
  | 'INTERNAL'

export type ApiResult<T> = { ok: true; data: T } | { ok: false; code: ApiErrorCode; message: string }

export const ok = <T>(data: T): ApiResult<T> => ({ ok: true, data })

export const fail = (code: ApiErrorCode, message: string): ApiResult<never> => ({
  ok: false,
  code,
  message
})

/** IPC channel names shared between main / preload / renderer. */
export const CH = {
  appInfo: 'app:info',
  settingsGet: 'settings:get',
  settingsSet: 'settings:set',
  instanceList: 'instance:list',
  instanceCreate: 'instance:create',
  instanceDelete: 'instance:delete',
  instanceUpdate: 'instance:update',
  versionList: 'version:list',
  versionLocal: 'version:local',
  versionDetail: 'version:detail',
  versionUpdate: 'version:update',
  versionToggleMod: 'version:toggleMod',
  versionFiles: 'version:files',
  versionFileIcons: 'version:fileIcons',
  versionImportFiles: 'version:importFiles',
  modsLookup: 'mods:lookup',
  versionToggleFile: 'version:toggleFile',
  versionScreenshots: 'version:screenshots',
  versionDelete: 'version:delete',
  versionExport: 'version:export',
  versionExportConfigGet: 'version:export:config:get',
  versionExportConfigSet: 'version:export:config:set',
  versionServersRead: 'version:servers:read',
  versionServersWrite: 'version:servers:write',
  versionServersPing: 'version:servers:ping',
  versionSkinGet: 'version:skin:get',
  versionSkinPreset: 'version:skin:preset',
  versionSkinChoose: 'version:skin:choose',
  versionSkinClear: 'version:skin:clear',
  versionSkinApply: 'version:skin:apply',
  versionPickIcon: 'version:pickIcon',
  modsCheckUpdates: 'mods:checkUpdates',
  modsInstallFromFile: 'mods:installFromFile',
  modsSetAllEnabled: 'mods:setAllEnabled',
  contentSearch: 'content:search',
  contentProject: 'content:project',
  contentVersions: 'content:versions',
  contentPlan: 'content:plan',
  contentInstall: 'content:install',
  curseTest: 'curse:test',
  modsApplyUpdates: 'mods:applyUpdates',
  versionModpackUpdate: 'version:modpackUpdate',
  cloudTest: 'cloud:test',
  cloudPasswordHas: 'cloud:password:has',
  cloudPasswordSet: 'cloud:password:set',
  saveListLocal: 'save:listLocal',
  saveZip: 'save:zip',
  saveRemoteList: 'save:remoteList',
  saveUpload: 'save:upload',
  saveDownload: 'save:download',
  saveRemoteDelete: 'save:remoteDelete',
  saveDuplicate: 'save:duplicate',
  saveOpenFolder: 'save:openFolder',
  versionIcon: 'version:icon',
  versionSetIcon: 'version:setIcon',
  iconList: 'icons:list',
  openInstanceFolder: 'shell:openInstanceFolder',
  openUrl: 'shell:openUrl',
  clientLog: 'log:client',
  /** Save the log panel contents to a file the user picks. */
  logExport: 'log:export',
  loaderList: 'loader:list',
  installVanilla: 'install:vanilla',
  installLoader: 'install:loader',
  modpackPick: 'modpack:pick',
  modpackPickFolder: 'modpack:pickFolder',
  modpackInspect: 'modpack:inspect',
  modpackBytes: 'modpack:bytes',
  modpackStageBegin: 'modpack:stageBegin',
  modpackStageChunk: 'modpack:stageChunk',
  modpackStageEnd: 'modpack:stageEnd',
  modpackInstall: 'modpack:install',
  pickDirectory: 'shell:pickDirectory',
  launchStart: 'launch:start',
  launchStop: 'launch:stop',
  javaList: 'java:list',
  systemMemory: 'system:memory',
  systemOptimizeMemory: 'system:optimizeMemory',
  accountsList: 'accounts:list',
  accountsAddOffline: 'accounts:addOffline',
  accountsSelect: 'accounts:select',
  accountsRename: 'accounts:rename',
  accountsRemove: 'accounts:remove',
  accountsSkins: 'accounts:skins',
  appearancePickBackground: 'appearance:pickBackground',
  appearanceClearBackground: 'appearance:clearBackground',
  appearanceBackgroundData: 'appearance:backgroundData',
  openFolder: 'shell:openFolder',
  windowMinimize: 'window:minimize',
  windowClose: 'window:close',
  windowResizeStart: 'window:resize:start',
  windowResizeEnd: 'window:resize:end',
  tasksList: 'tasks:list',
  tasksClear: 'tasks:clear',
  tasksCancel: 'tasks:cancel',
  aiConfigGet: 'ai:config:get',
  aiConfigSet: 'ai:config:set',
  aiTest: 'ai:test',
  aiAnalyze: 'ai:analyze',
  aiReportsList: 'ai:reports:list',
  aiReportRead: 'ai:reports:read',
  aiReportDelete: 'ai:reports:delete',
  aiReportsOpen: 'ai:reports:open',
  aiContextPreview: 'ai:context:preview',
  eventProgress: 'cmc:progress',
  eventLog: 'cmc:log',
  eventLaunch: 'cmc:launch',
  eventTasks: 'cmc:tasks',
  eventAi: 'cmc:ai'
} as const

/** What 「导出整合包」 should carry over (PCL-style checklist). */
export interface ExportSelection {
  /** Mod 模组本体（`mods/*.jar`）. */
  mods: boolean
  /** 整合包重要数据：脚本、默认配置、内置资源包/数据包. */
  modData: boolean
  /** Mod 设置：`config/`. */
  config: boolean
  /** TaCZ 枪包：`tacz/`. */
  tacz: boolean
  /** 已绘制的地图与路标点（Xaero / JourneyMap 数据）. */
  maps: boolean
  /** JEI 个人信息：`config/jei/`. */
  jei: boolean
  /** 帕秋莉手册个人信息：`patchouli_data.json`. */
  patchouli: boolean
  /** `options.txt`（键位 / 音量 / 视频设置）. */
  options: boolean
  /** `servers.dat`（多人游戏列表）. */
  servers: boolean
  resourcepacks: boolean
  shaderpacks: boolean
  screenshots: boolean
  /** `schematics/` 投影结构. */
  structures: boolean
  /** `saves/` 单人存档. */
  saves: boolean
  icon: boolean
  /** 打包资源文件，以避免在导入时下载（所有 Mod 进 overrides）. */
  bundleAll: boolean
  /** 仅从 Modrinth 下载资源文件（查不到的直接跳过，不打包）. */
  onlyModrinth: boolean
  /** 只导出这些资源包；空数组 = 全选. */
  resourcepackPicks: string[]
  /** 只导出这些光影；空数组 = 全选. */
  shaderpackPicks: string[]
}

export const DEFAULT_EXPORT_SELECTION: ExportSelection = {
  mods: true,
  modData: true,
  config: true,
  tacz: true,
  maps: false,
  jei: false,
  patchouli: false,
  options: true,
  servers: true,
  resourcepacks: true,
  shaderpacks: true,
  screenshots: false,
  structures: false,
  saves: false,
  icon: true,
  bundleAll: false,
  onlyModrinth: false,
  resourcepackPicks: [],
  shaderpackPicks: []
}

/** `zip` = 解压即用的普通整合包；`mrpack` = Modrinth 格式（带 index，可被 Prism 安装）. */
export type ExportFormat = 'zip' | 'mrpack'

/** Payload of 「开始导出」 and of the saved export config. */
export interface ExportRequest {
  name: string
  /** 整合包版本号，写进 mrpack 的 versionId（不是 Minecraft 版本）. */
  packVersion: string
  format: ExportFormat
  selection: ExportSelection
}
