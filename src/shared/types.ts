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
  memoryMB: number
  jvmArgs: string[]
  createdAt: string
  lastPlayed: string | null
  source: { type: 'manual' | 'modpack'; projectId: string | null; versionId: string | null }
  isolation: boolean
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

export interface Settings {
  memoryMB: number
  javaPath: string | null
  jvmArgs: string[]
  download: {
    source: 'official-first' | 'mirror-first'
    concurrency: number
    timeoutMs: number
  }
  curseForgeKey: string
  msClientId: string
  closeToTray: boolean
  theme: 'dark' | 'light'
  /** Absolute path of the launcher background image (kept inside CMC/background). */
  backgroundImage: string | null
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
  | 'client'
  | 'libraries'
  | 'assets'
  | 'natives'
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

/** Everything the per-version settings page needs, in one round trip. */
export interface VersionDetailView {
  id: string
  name: string
  description: string
  mcVersion: string
  loader: LoaderInfo
  installed: boolean
  requiredJavaMajor: number | null
  memoryMB: number
  javaPath: string | null
  jvmArgs: string[]
  isolation: boolean
  versionDir: string
  gameDir: string
  mods: ModFileInfo[]
}

/** Writable subset of a version's settings. */
export interface VersionSettingPatch {
  name?: string
  description?: string
  memoryMB?: number
  javaPath?: string | null
  jvmArgs?: string[]
  isolation?: boolean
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
  openInstanceFolder: 'shell:openInstanceFolder',
  loaderList: 'loader:list',
  installVanilla: 'install:vanilla',
  launchStart: 'launch:start',
  launchStop: 'launch:stop',
  javaList: 'java:list',
  accountsList: 'accounts:list',
  accountsAddOffline: 'accounts:addOffline',
  accountsSelect: 'accounts:select',
  accountsRemove: 'accounts:remove',
  appearancePickBackground: 'appearance:pickBackground',
  appearanceClearBackground: 'appearance:clearBackground',
  appearanceBackgroundData: 'appearance:backgroundData',
  openFolder: 'shell:openFolder',
  eventProgress: 'cmc:progress',
  eventLog: 'cmc:log',
  eventLaunch: 'cmc:launch'
} as const
