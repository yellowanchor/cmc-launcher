import type {
  ApiResult,
  Instance,
  JavaCandidate,
  LoaderVersionInfo,
  LocalVersionInfo,
  LogLine,
  Progress,
  Settings,
  VersionSummary
} from '@shared/types'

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
  settings: { get: () => Promise<unknown>; set: (next: Settings) => Promise<unknown> }
  instances: {
    list: () => Promise<unknown>
    create: (input: { name: string; mcVersion: string }) => Promise<unknown>
    update: (id: string, patch: Partial<Instance>) => Promise<unknown>
    remove: (id: string) => Promise<unknown>
  }
  versions: {
    list: (includeSnapshots?: boolean) => Promise<unknown>
    local: () => Promise<unknown>
  }
  loaders: { list: (type: string, mcVersion: string) => Promise<unknown> }
  installVanilla: (versionId: string) => Promise<unknown>
  launch: { start: (input: unknown) => Promise<unknown>; stop: () => Promise<unknown> }
  java: { list: (force?: boolean) => Promise<unknown> }
  openFolder: (target: string) => Promise<unknown>
  on: {
    progress: (cb: (p: Progress) => void) => () => void
    log: (cb: (line: LogLine) => void) => () => void
    launch: (cb: (state: LaunchStateView) => void) => () => void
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

export const versions = (includeSnapshots = false): Promise<VersionSummary[]> =>
  unwrap<VersionSummary[]>(bridge.versions.list(includeSnapshots))

export const localVersions = (): Promise<LocalVersionInfo[]> =>
  unwrap<LocalVersionInfo[]>(bridge.versions.local())

export const loaderVersions = (type: string, mcVersion: string): Promise<LoaderVersionInfo[]> =>
  unwrap<LoaderVersionInfo[]>(bridge.loaders.list(type, mcVersion))

export const settings = {
  get: (): Promise<Settings> => unwrap<Settings>(bridge.settings.get()),
  set: (next: Settings): Promise<Settings> => unwrap<Settings>(bridge.settings.set(next))
}

export const instances = {
  list: (): Promise<Instance[]> => unwrap<Instance[]>(bridge.instances.list()),
  create: (name: string, mcVersion: string): Promise<Instance> =>
    unwrap<Instance>(bridge.instances.create({ name, mcVersion })),
  update: (id: string, patch: Partial<Instance>): Promise<Instance | null> =>
    unwrap<Instance | null>(bridge.instances.update(id, patch)),
  remove: (id: string): Promise<boolean> => unwrap<boolean>(bridge.instances.remove(id))
}

export const installVanilla = (versionId: string): Promise<InstallSummary> =>
  unwrap<InstallSummary>(bridge.installVanilla(versionId))

export const launch = {
  start: (input: {
    instanceId?: string
    versionId: string
    username: string
    memoryMB?: number
  }): Promise<{ pid: number | null }> => unwrap<{ pid: number | null }>(bridge.launch.start(input)),
  stop: (): Promise<boolean> => unwrap<boolean>(bridge.launch.stop())
}

export const javaList = (force = false): Promise<JavaCandidate[]> =>
  unwrap<JavaCandidate[]>(bridge.java.list(force))

export const openFolder = (target: string): Promise<string> => unwrap<string>(bridge.openFolder(target))

export const on = bridge.on

export type {
  ApiResult,
  Instance,
  JavaCandidate,
  LoaderVersionInfo,
  LocalVersionInfo,
  LogLine,
  Progress,
  Settings,
  VersionSummary
}

