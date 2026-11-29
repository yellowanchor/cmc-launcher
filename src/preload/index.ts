import { contextBridge, ipcRenderer, webUtils } from 'electron'
import { CH } from '../shared/types'

const api = {
  appInfo: () => ipcRenderer.invoke(CH.appInfo),
  /**
   * Electron 32 removed `File.path`, so a dropped file must be resolved here.
   * `webUtils.getPathForFile` only works on a real File object, hence the
   * preload bridge instead of a normal IPC channel.
   */
  getPathForFile: (file: File): string => {
    try {
      return webUtils.getPathForFile(file)
    } catch {
      return ''
    }
  },
  settings: {
    get: () => ipcRenderer.invoke(CH.settingsGet),
    set: (next: unknown) => ipcRenderer.invoke(CH.settingsSet, next)
  },
  instances: {
    list: () => ipcRenderer.invoke(CH.instanceList),
    create: (input: unknown) => ipcRenderer.invoke(CH.instanceCreate, input),
    update: (id: string, patch: unknown) => ipcRenderer.invoke(CH.instanceUpdate, id, patch),
    remove: (id: string) => ipcRenderer.invoke(CH.instanceDelete, id)
  },
  versions: {
    list: (includeSnapshots = false) => ipcRenderer.invoke(CH.versionList, includeSnapshots),
    local: () => ipcRenderer.invoke(CH.versionLocal),
    detail: (id: string) => ipcRenderer.invoke(CH.versionDetail, id),
    update: (id: string, patch: unknown) => ipcRenderer.invoke(CH.versionUpdate, id, patch),
    toggleMod: (id: string, file: string, enabled: boolean) =>
      ipcRenderer.invoke(CH.versionToggleMod, id, file, enabled),
    files: (id: string, folder: string) => ipcRenderer.invoke(CH.versionFiles, id, folder),
    importFiles: (id: string, folder: string) => ipcRenderer.invoke(CH.versionImportFiles, id, folder),
    fileIcons: (id: string, folder: string) => ipcRenderer.invoke(CH.versionFileIcons, id, folder),
    toggleFile: (id: string, folder: string, file: string, enabled: boolean) =>
      ipcRenderer.invoke(CH.versionToggleFile, id, folder, file, enabled),
    screenshots: (id: string) => ipcRenderer.invoke(CH.versionScreenshots, id),
    pickIcon: (id: string) => ipcRenderer.invoke(CH.versionPickIcon, id),
    icon: (id: string) => ipcRenderer.invoke(CH.versionIcon, id),
    delete: (id: string) => ipcRenderer.invoke(CH.versionDelete, id),
    export: (id: string, request?: unknown) => ipcRenderer.invoke(CH.versionExport, id, request),
    exportConfigGet: (id: string) => ipcRenderer.invoke(CH.versionExportConfigGet, id),
    exportConfigSet: (id: string, request: unknown) => ipcRenderer.invoke(CH.versionExportConfigSet, id, request),
    serversRead: (id: string) => ipcRenderer.invoke(CH.versionServersRead, id),
    serversWrite: (id: string, list: unknown) => ipcRenderer.invoke(CH.versionServersWrite, id, list),
    serversPing: (ip: string) => ipcRenderer.invoke(CH.versionServersPing, ip),
    skinGet: (accountId: string) => ipcRenderer.invoke(CH.versionSkinGet, accountId),
    skinPreset: (accountId: string, preset: string) =>
      ipcRenderer.invoke(CH.versionSkinPreset, accountId, preset),
    skinChoose: (accountId: string) => ipcRenderer.invoke(CH.versionSkinChoose, accountId),
    skinClear: (accountId: string) => ipcRenderer.invoke(CH.versionSkinClear, accountId),
    skinApply: (id: string, accountId: string) => ipcRenderer.invoke(CH.versionSkinApply, id, accountId),
    setIcon: (id: string, iconId: string | null) => ipcRenderer.invoke(CH.versionSetIcon, id, iconId),
    checkModUpdates: (id: string) => ipcRenderer.invoke(CH.modsCheckUpdates, id),
    lookupMod: (id: string, file: string) => ipcRenderer.invoke(CH.modsLookup, id, file),
    testCurseKey: (key: string) => ipcRenderer.invoke(CH.curseTest, key),
    applyModUpdates: (id: string, updates: unknown[]) =>
      ipcRenderer.invoke(CH.modsApplyUpdates, id, updates),
    modpackUpdate: (id: string) => ipcRenderer.invoke(CH.versionModpackUpdate, id),
    installModsFromFile: (id: string) => ipcRenderer.invoke(CH.modsInstallFromFile, id),
    setAllModsEnabled: (id: string, enabled: boolean) =>
      ipcRenderer.invoke(CH.modsSetAllEnabled, id, enabled)
  },
  icons: {
    list: () => ipcRenderer.invoke(CH.iconList)
  },
  loaders: {
    list: (type: string, mcVersion: string) => ipcRenderer.invoke(CH.loaderList, type, mcVersion)
  },
  content: {
    search: (input: unknown) => ipcRenderer.invoke(CH.contentSearch, input),
    project: (idOrSlug: string) => ipcRenderer.invoke(CH.contentProject, idOrSlug),
    versions: (projectId: string, filter: unknown) =>
      ipcRenderer.invoke(CH.contentVersions, projectId, filter),
    plan: (input: unknown) => ipcRenderer.invoke(CH.contentPlan, input),
    install: (input: unknown) => ipcRenderer.invoke(CH.contentInstall, input)
  },
  installVanilla: (input: unknown) => ipcRenderer.invoke(CH.installVanilla, input),
  installLoader: (input: unknown) => ipcRenderer.invoke(CH.installLoader, input),
  launch: {
    start: (input: unknown) => ipcRenderer.invoke(CH.launchStart, input),
    stop: () => ipcRenderer.invoke(CH.launchStop)
  },
  java: {
    list: (force = false) => ipcRenderer.invoke(CH.javaList, force)
  },
  system: {
    memory: (versionId?: string) => ipcRenderer.invoke(CH.systemMemory, versionId),
    optimizeMemory: () => ipcRenderer.invoke(CH.systemOptimizeMemory)
  },
  accounts: {
    list: () => ipcRenderer.invoke(CH.accountsList),
    addOffline: (name: string) => ipcRenderer.invoke(CH.accountsAddOffline, name),
    select: (id: string) => ipcRenderer.invoke(CH.accountsSelect, id),
    rename: (id: string, name: string) => ipcRenderer.invoke(CH.accountsRename, id, name),
    remove: (id: string) => ipcRenderer.invoke(CH.accountsRemove, id),
    skins: () => ipcRenderer.invoke(CH.accountsSkins)
  },
  appearance: {
    pickBackground: () => ipcRenderer.invoke(CH.appearancePickBackground),
    clearBackground: () => ipcRenderer.invoke(CH.appearanceClearBackground),
    backgroundData: () => ipcRenderer.invoke(CH.appearanceBackgroundData)
  },
  tasks: {
    list: () => ipcRenderer.invoke(CH.tasksList),
    clear: () => ipcRenderer.invoke(CH.tasksClear),
    cancel: (id: string) => ipcRenderer.invoke(CH.tasksCancel, id)
  },
  ai: {
    config: () => ipcRenderer.invoke(CH.aiConfigGet),
    save: (patch: unknown) => ipcRenderer.invoke(CH.aiConfigSet, patch),
    test: (provider?: string) => ipcRenderer.invoke(CH.aiTest, provider),
    analyze: (reportId: string) => ipcRenderer.invoke(CH.aiAnalyze, reportId),
    reports: () => ipcRenderer.invoke(CH.aiReportsList),
    report: (id: string) => ipcRenderer.invoke(CH.aiReportRead, id),
    deleteReport: (id: string) => ipcRenderer.invoke(CH.aiReportDelete, id),
    openReports: () => ipcRenderer.invoke(CH.aiReportsOpen),
    preview: (versionId: string) => ipcRenderer.invoke(CH.aiContextPreview, versionId)
  },
  openFolder: (target: string) => ipcRenderer.invoke(CH.openFolder, target),
  windowMinimize: () => ipcRenderer.invoke(CH.windowMinimize),
  windowClose: () => ipcRenderer.invoke(CH.windowClose),
  windowResizeStart: (edge: string) => ipcRenderer.invoke(CH.windowResizeStart, edge),
  windowResizeEnd: () => ipcRenderer.invoke(CH.windowResizeEnd),
  openInstanceFolder: (id: string, kind: string) => ipcRenderer.invoke(CH.openInstanceFolder, id, kind),
  openUrl: (url: string) => ipcRenderer.invoke(CH.openUrl, url),
  clientLog: (text: string, stream?: string) => ipcRenderer.invoke(CH.clientLog, { text, stream }),
  exportLog: (text: string, name?: string) => ipcRenderer.invoke(CH.logExport, { text, name }),
  modpack: {
    pick: () => ipcRenderer.invoke(CH.modpackPick),
    pickFolder: () => ipcRenderer.invoke(CH.modpackPickFolder),
    inspect: (path: string) => ipcRenderer.invoke(CH.modpackInspect, { path }),
    fromBytes: (name: string, data: ArrayBuffer) => ipcRenderer.invoke(CH.modpackBytes, { name, data }),
    install: (input: unknown) => ipcRenderer.invoke(CH.modpackInstall, input)
  },
  pickDirectory: (title?: string, defaultPath?: string) =>
    ipcRenderer.invoke(CH.pickDirectory, { title, defaultPath }),
  on: {
    progress: (cb: (p: unknown) => void) => subscribe(CH.eventProgress, cb),
    log: (cb: (line: unknown) => void) => subscribe(CH.eventLog, cb),
    launch: (cb: (state: unknown) => void) => subscribe(CH.eventLaunch, cb),
    tasks: (cb: (tasks: unknown) => void) => subscribe(CH.eventTasks, cb),
    ai: (cb: (event: unknown) => void) => subscribe(CH.eventAi, cb)
  }
}

function subscribe(channel: string, cb: (payload: unknown) => void): () => void {
  const handler = (_event: Electron.IpcRendererEvent, payload: unknown): void => cb(payload)
  ipcRenderer.on(channel, handler)
  return () => ipcRenderer.removeListener(channel, handler)
}

contextBridge.exposeInMainWorld('cmc', api)

export type CmcApi = typeof api
