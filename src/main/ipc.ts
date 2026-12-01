import { BrowserWindow, clipboard, ipcMain, shell, app, dialog, screen } from 'electron'
import { copyFile, mkdir, readdir, readFile, rm, stat, writeFile } from 'node:fs/promises'
import { existsSync } from 'node:fs'
import { spawn, spawnSync } from 'node:child_process'
import { basename, dirname, extname, join } from 'node:path'
import {
  CH,
  fail,
  ok,
  type AccountsView,
  type ApiResult,
  type JavaCandidate,
  type Progress,
  type LocalVersionInfo,
  type LoaderVersionInfo,
  type Settings,
  type VersionSummary,
  type LoaderType,
  type VersionSettingPatch,
  type ContentTarget,
  type ModpackInfo,
  type ModpackInstallSummary,
  type ServerEntry,
  type ExportRequest,
  type ModUpdate
} from '@shared/types'
import type { AiEvent } from '@shared/ai'
import { getPaths, instanceGameDir } from './paths'
import {
  cloudAuthOf,
  deleteRemoteSave,
  downloadSave,
  duplicateSave,
  listLocalSaves,
  listRemoteSaves,
  savesDir,
  uploadSave
} from './core/cloudSaves'
import { getCloudPassword, hasCloudPassword, setCloudPassword } from './store/cloud'
import { testConnection } from './core/webdav'
import { exists } from './util/fsx'
import { readFolderIcons, type IconFolder } from './core/fileIcons'
import { lookupModInfo } from './core/modrinthLookup'
import { loadSettings, saveSettings } from './store/settings'
import { ensureNamePreset } from './core/skins'
import {
  addOfflineAccount,
  renameAccount,
  currentAccount,
  loadAccounts,
  removeAccount,
  selectAccount,
  type AccountsFile
} from './store/accounts'
import { createInstance, deleteInstance, ensureInstance, listInstances, updateInstance } from './store/instances'
import { fetchManifest } from './core/version'
import { ensureJava, scanJava } from './core/java'
import { buildLaunchPlan, spawnGame, type LaunchAccount, type RunningGame } from './core/launch'
import { resolveVersion } from './core/version'
import {
  ensureNativesExtracted,
  installLoader,
  installVanilla,
  readMarker,
  sanitizeVersionName,
  uniqueVersionId
} from './core/install'
import {
  appendStaging,
  beginStaging,
  endStaging,
  inspectPack,
  installModpack,
  stageDroppedPack,
  toModpackInfo
} from './core/modpack'
import { listLocalVersions } from './core/localVersions'
import { listLoaderVersions } from './core/loader'
import {
  beginTask,
  bindTaskAbort,
  cancelTask,
  clearTasks,
  finishTask,
  listTasks,
  markStep,
  onTasksChanged,
  updateTaskProgress,
  type StepSeed
} from './store/tasks'
import {
  globalMemoryMBFor,
  listFolderFiles,
  readVersionDetail,
  toggleFolderFile,
  toggleMod,
  updateVersionSettings,
  type ContentFolder
} from './store/versionDetail'
import { applyModUpdates, checkModUpdates } from './core/modUpdates'
import { checkModpackUpdate } from './core/modpackUpdates'
import { buildInstallPlan, fetchProject, fetchVersions, fetchVersionsByIds, searchContent } from './core/modrinth'
import {
  buildCursePlan,
  fetchCurseProject,
  fetchCurseVersion,
  fetchCurseVersions,
  isCurseId,
  searchCurseForge,
  testCurseKey
} from './core/curseforge'
import { installContentPlan } from './core/modInstall'
import { createArchive } from './core/archive'
import { pingServer, readServers, validateServer, writeServers } from './core/servers'
import { applySkin, clearSkin, readSkin, savePresetSkin, saveSkin, skinFile } from './core/skins'
import { exportModpack } from './core/modpackExport'
import { metaPath, readInstance } from './store/instances'
import { readJson, writeJson } from './util/fsx'
import { runCapture } from './util/proc'
import { autoJoinArgs, splitExtraArgs } from './core/launchArgs'
import { applyProxy } from './util/proxy'
import { setDownloadSpeedLimit } from './net/download'
import { setVerifySsl } from './util/tls'
import { iconFilePath, listPickerIcons } from './store/icons'
import { applyDefaultIcon } from './store/defaultIcon'
import { listScreenshots } from './store/screenshots'
import { currentContext } from './core/rules'
import { autoMemoryMB, clampMemoryMB, countMods, systemMemoryMB } from './core/memory'
import { optimizeSystemMemory } from './util/memoryOptimize'
import { offlineAccount } from './auth/offline'
import { log } from './util/log'
import { describeWindowSize, resolveWindowSize } from './core/windowSize'
import { applyLanguagePreference, applyWindowPreference } from './core/optionsTxt'
import { gcArgs, stripGcArgs } from './core/gc'
import { GC_MODE_LABELS, describeGcEngine, pickGcEngine } from '@shared/gc'
import { normalizeWindowPreference } from './store/versionDetail'
import { describeVisibility, visibilityPlan, type VisibilityStep } from './util/visibility'
import { handleGameExit, previewContext, type GameSessionSnapshot } from './ai/bridge'
import {
  aiConfigView,
  aiOpenReportsFolder,
  aiReportDelete,
  aiReportList,
  aiReportRead,
  aiSaveConfig,
  aiTest,
  analyzeStoredReport,
  type ConfigPatch
} from './ai/index'

let mainWindow: Electron.BrowserWindow | null = null
let running: { game: RunningGame; instanceId: string } | null = null
let launchController: AbortController | null = null
/** Set while a game runs: the AI feature needs it when the process exits. */
let launchSession: GameSessionSnapshot | null = null

/**
 * Client area of the launcher window, used by the "与启动器尺寸一致" window mode.
 * Returns `null` outside Electron (CLI smoke runs) so the caller falls back to
 * the vanilla 854×480 default.
 */
function launcherContentSize(): { width: number; height: number } | null {
  const win = mainWindow
  if (!win || win.isDestroyed()) return null
  const [width, height] = win.getContentSize()
  return width > 0 && height > 0 ? { width, height } : null
}

/** Primary screen work area (excludes the taskbar), used by "最大化". */
function primaryWorkArea(): { width: number; height: number } | null {
  try {
    const { width, height } = screen.getPrimaryDisplay().workAreaSize
    return width > 0 && height > 0 ? { width, height } : null
  } catch {
    return null
  }
}

/** Execute one launcher-visibility step against the launcher window. */
function applyWindowAction(step: VisibilityStep): void {
  const win = mainWindow
  log('launch', `launcher window action: ${step.action}`)
  switch (step.action) {
    case 'close':
      if (step.keepGame) keepGameOnQuit = true
      log('launch', '按设置关闭启动器窗口')
      app.quit()
      break
    case 'hide':
      win?.hide()
      break
    case 'minimize':
      win?.minimize()
      break
    case 'show':
      if (win && !win.isDestroyed()) {
        win.show()
        win.focus()
      }
      break
    default:
      break
  }
}

export function setMainWindow(win: Electron.BrowserWindow): void {
  mainWindow = win
}

/** Image MIME types for version icons (SVG needs `+xml` or Chromium refuses it). */
const IMAGE_MIME: Record<string, string> = {
  png: 'image/png',
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  webp: 'image/webp',
  gif: 'image/gif',
  bmp: 'image/bmp',
  ico: 'image/x-icon',
  svg: 'image/svg+xml'
}

/** Steps shown on the 任务管理 page, in the order installVanilla runs them. */
const INSTALL_STEPS: StepSeed[] = [
  { id: 'prepare', label: '准备安装' },
  { id: 'manifest', label: '获取版本清单' },
  { id: 'version', label: '下载版本 JSON' },
  { id: 'installer', label: '运行加载器安装器' },
  { id: 'client', label: '下载游戏主文件' },
  { id: 'libraries', label: '下载支持库' },
  { id: 'natives', label: '解压原生库' },
  { id: 'assets', label: '下载资源文件' },
  { id: 'modpackFiles', label: '下载整合包文件' },
  { id: 'modpack', label: '解压整合包' },
  { id: 'done', label: '写入版本元数据' }
]

function emitProgress(progress: Progress): void {
  mainWindow?.webContents.send(CH.eventProgress, progress)
}

function emitLaunch(state: unknown): void {
  mainWindow?.webContents.send(CH.eventLaunch, state)
}

function emitAi(event: AiEvent): void {
  mainWindow?.webContents.send(CH.eventAi, event)
}

function accountsView(file: AccountsFile): AccountsView {
  const current = currentAccount(file)
  return {
    current: current?.id ?? null,
    accounts: file.accounts
      .slice()
      .sort((a, b) => b.lastUsed - a.lastUsed)
      .map((a) => ({
        id: a.id,
        name: a.name,
        type: a.type,
        uuid: a.uuid,
        lastUsed: a.lastUsed,
        hasTokens: !!a.tokens
      }))
  }
}

/** Remove every wallpaper the launcher copied into `CMC/background`. */
async function clearWallpapers(): Promise<void> {
  const dir = getPaths().backgroundDir
  const names = await readdir(dir).catch(() => [] as string[])
  for (const name of names) {
    if (!name.startsWith('wallpaper')) continue
    await rm(join(dir, name), { force: true })
  }
}

export interface LaunchStartInput {
  instanceId?: string
  versionId: string
  username: string
  memoryMB?: number
}


async function startLaunch(input: LaunchStartInput): Promise<ApiResult<{ pid: number | null }>> {
  if (running) return fail('INVALID_ARG', '已有游戏在运行，请先关闭')
  const settings = await loadSettings()

  const versionId = input.versionId || input.instanceId || ''
  if (!versionId) return fail('INVALID_ARG', '缺少版本 id')
  // A version is an instance: settings (memory, java, isolation) follow the
  // version folder, which is how PCL presents modpacks too. Loader versions
  // inherit from a vanilla one, so record the *base* Minecraft version in the
  // metadata instead of the loader-flavoured id. The install marker is the most
  // reliable source: merged JSON written by installVanilla() no longer carries
  // `inheritsFrom`, which used to record the loader id as the base version.
  const marker = await readMarker(versionId).catch(() => null)
  const baseVersion =
    marker?.mcVersion ??
    (await resolveVersion(versionId, settings.download.source)
      .then((json) => json.inheritsFrom ?? versionId)
      .catch(() => versionId))
  const instance = await ensureInstance({
    versionId,
    name: versionId,
    mcVersion: baseVersion,
    // Keep javaPath/global prefs out of the instance so changing them in the
    // settings page still applies to versions created earlier.
    javaPath: null
  })
  const gameDir = instanceGameDir(instance)

  // Optional PCL-style memory optimization: trim other processes' working sets
  // right before the JVM asks for its heap.
  if (settings.memoryOptimize) {
    emitProgress({ phase: 'prepare', done: 0, total: 1, bytesDone: 0, bytesTotal: 0, current: '内存优化' })
    const trimmed = await optimizeSystemMemory()
    log('launch', `memory optimize: ${trimmed.message}`)
  }

  emitLaunch({ status: 'preparing', instanceId: instance?.id })
  const json = await resolveVersion(versionId, settings.download.source)

  const requiredMajor = json.javaVersion?.majorVersion ?? 8
  const javaPath =
    instance?.javaPath ?? settings.javaPath ?? (await ensureJava(requiredMajor, (p) => emitProgress({
      phase: 'prepare',
      done: 0,
      total: 1,
      bytesDone: p.received ?? 0,
      bytesTotal: p.total ?? 0,
      current: `Java ${requiredMajor} ${p.phase}`
    })))

  const account: LaunchAccount = offlineAccount(input.username)
  await ensureNativesExtracted(versionId, json)

  // Memory precedence: explicit request → per-version override → global mode.
  const modable = (instance?.loader?.type ?? 'vanilla') !== 'vanilla'
  const globalMemoryMB = await globalMemoryMBFor(modable, gameDir)
  const memoryMB = input.memoryMB ?? instance?.memoryMB ?? globalMemoryMB

  // Window size: PCL's five modes, resolved against the live launcher window and
  // the primary screen (see core/windowSize.ts). A version-level choice always
  // wins over the global one.
  const windowPref = instance?.window
    ? normalizeWindowPreference(instance.window)
    : {
        mode: settings.windowMode,
        width: settings.windowWidth,
        height: settings.windowHeight
      }
  const windowSize = resolveWindowSize({
    mode: windowPref.mode,
    width: windowPref.width,
    height: windowPref.height,
    launcherSize: launcherContentSize() ?? undefined,
    workArea: primaryWorkArea() ?? undefined
  })
  // Minecraft stores `fullscreen:` in options.txt and that saved value overrides
  // `--width/--height` on every later start, so align it with what we ask for.
  const optionsPatch = await applyWindowPreference(gameDir, windowSize).catch(() => 'missing' as const)
  if (optionsPatch === 'patched') log('launch', 'options.txt: fullscreen 已按窗口设置同步')
  if (settings.languageAutoZh) {
    const langPatch = await applyLanguagePreference(gameDir, true).catch(() => 'missing' as const)
    if (langPatch === 'patched') log('launch', 'options.txt: 语言已设为 zh_cn')
  }

  // GC preset decides the collector flags; in the other modes the user's own GC
  // flags are dropped first so the preset really wins (PCL does the same).
  const gcPresetArgs = gcArgs(settings.gcMode, requiredMajor)
  const userJvmArgs = [...(settings.jvmArgs ?? []), ...(instance?.jvmArgs ?? [])]
  log(
    'launch',
    `GC 设置：${GC_MODE_LABELS[settings.gcMode]}（Java ${requiredMajor}）→ ${describeGcEngine(
      pickGcEngine(settings.gcMode, requiredMajor),
      requiredMajor
    )}`
  )

  // 自动进入服务器：vanilla 支持 --server/--port，直接拼在游戏参数后面。
  const extraGameArgs = [
    ...splitExtraArgs(instance?.gameArgs?.join(' ') ?? ''),
    ...autoJoinArgs(instance?.autoJoinServer ?? '')
  ]

  // 启动前执行命令：在游戏目录里跑，输出进日志；非 0 退出码直接中断启动。
  const preLaunch = (instance?.preLaunchCommand ?? '').trim()
  if (preLaunch) {
    log('launch', `启动前执行命令：${preLaunch}`)
    const result = await runCapture('cmd.exe', ['/c', preLaunch], {
      cwd: gameDir,
      timeoutMs: 10 * 60_000,
      tempDir: join(getPaths().dataDir, 'tmp', 'proc')
    }).catch((error: unknown) => ({ code: null, timedOut: false, text: String(error), error: undefined }))
    for (const line of result.text.split(/\r?\n/).filter(Boolean).slice(-20)) log('launch', `[命令] ${line}`)
    if (result.timedOut || result.code !== 0) {
      emitLaunch({ status: 'idle', instanceId: instance?.id })
      return fail('INVALID_ARG', `启动前命令失败（退出码 ${String(result.code)}），已中断启动`)
    }
  }

  const plan = buildLaunchPlan({
    instanceId: instance?.id ?? 'default',
    versionId,
    json,
    account,
    gameDir,
    javaPath,
    javaMajor: requiredMajor,
    memoryMB,
    gcArgs: gcPresetArgs,
    jvmArgs: settings.gcMode === 'custom' ? userJvmArgs : stripGcArgs(userJvmArgs),
    ctx: currentContext(),
    extraGameArgs,
    windowSize,
    processPriority: settings.processPriority
  })
  log('launch', `window size = ${describeWindowSize(windowSize)} (${windowSize.mode})`)

  const visibility = visibilityPlan(settings.launcherVisibility)
  log('launch', `启动器可见性：${describeVisibility(settings.launcherVisibility)}`)

  // Everything the AI feature needs after an abnormal exit. The tail is kept in
  // memory because the on-disk log is buffered and may lag by a few lines.
  const session: GameSessionSnapshot = {
    versionId,
    instanceId: instance?.id ?? 'default',
    gameDir,
    startedAt: Date.now(),
    java: {
      path: javaPath,
      version: `Java ${requiredMajor}`,
      vendor: 'unknown',
      arch: process.arch
    },
    sawStopping: false,
    stoppedByUser: false,
    tail: []
  }
  launchSession = session

  // Fabric / Quilt / Forge all print `Loading Minecraft <mc> with <Loader> Loader <ver>`.
  // Surfacing that line makes it obvious whether a modded version really booted —
  // without it an empty Fabric pack looks exactly like vanilla.
  let loaderReported = false
  // Fabric / Quilt: "Loading Minecraft 1.21.4 with Fabric Loader 0.19.3"
  const loaderPattern = /Loading Minecraft (\S+) with (.+?) Loader (\S+)/
  // Forge / NeoForge print their own banner instead of "with <X> Loader":
  // "Forge mod loading, version 47.4.29, for MC 1.20.1 with MCP ..."
  const forgeLikePattern = /(Forge|NeoForge) mod loading,? version (\S+?)(?:,\s*for MC (\S+))?[,\s]/
  const game = spawnGame(plan, {
    onLog: (stream, text) => {
      const match = text.match(loaderPattern)
      if (match && !loaderReported) {
        loaderReported = true
        log('system', `已加载 ${match[2]} ${match[3]}（Minecraft ${match[1]}）`)
      }
      const forgeMatch = text.match(forgeLikePattern)
      if (forgeMatch && !loaderReported) {
        loaderReported = true
        const mc = forgeMatch[3] ?? instance?.mcVersion ?? versionId
        log('system', `已加载 ${forgeMatch[1]} ${forgeMatch[2]}（Minecraft ${mc}）`)
      }
      if (!session.sawStopping && /Stopping!|Stopping server/.test(text)) session.sawStopping = true
      session.tail.push(`[${stream}] ${text}`)
      if (session.tail.length > 400) session.tail.splice(0, session.tail.length - 400)
      log(stream === 'system' ? 'stdout' : stream, text)
    },
    onExit: (code, error) => {
      running = null
      launchSession = null
      if (error) {
        emitLaunch({ status: 'crashed', instanceId: instance?.id, exitMessage: error.message })
        log('system', `启动失败: ${error.message}`)
        void handleGameExit(session, { code, error }, emitAi)
        return
      }
      emitLaunch({
        status: code === 0 ? 'exited' : 'crashed',
        instanceId: instance?.id,
        code,
        exitMessage: code === 0 ? undefined : `游戏异常退出 (code ${code})`
      })
      void handleGameExit(session, { code }, emitAi)
      if (visibility.afterExit.action !== 'none') applyWindowAction(visibility.afterExit)
    }
  })

  // If a modded version never prints the loader banner within 25s, say so instead
  // of letting the user guess why "Fabric" looks like vanilla.
  if ((instance?.loader?.type ?? 'vanilla') !== 'vanilla') {
    setTimeout(() => {
      if (!loaderReported) {
        log('system', `未检测到加载器启动信息（${instance?.loader?.type} ${instance?.loader?.version ?? ''}），可能装成了原版版本。`)
      }
    }, 25_000).unref?.()
  }
  running = { game, instanceId: instance?.id ?? 'default' }
  if (instance) await updateInstance(instance.id, { lastPlayed: new Date().toISOString() })
  emitLaunch({ status: 'running', instanceId: instance?.id, pid: game.child.pid })
  if (visibility.afterStart.action !== 'none') {
    // Let the renderer paint the "running" state before the window disappears.
    setTimeout(() => applyWindowAction(visibility.afterStart), 900).unref?.()
  }
  return ok({ pid: game.child.pid ?? null })
}

export function registerIpc(): void {
  // Push task snapshots to the window; the renderer never polls.
  onTasksChanged((tasks) => {
    if (mainWindow && !mainWindow.isDestroyed()) mainWindow.webContents.send(CH.eventTasks, tasks)
  })

  ipcMain.handle(CH.tasksList, () => ok(listTasks()))
  ipcMain.handle(CH.tasksClear, () => ok(clearTasks()))
  ipcMain.handle(CH.tasksCancel, (_e, id: string) => {
    if (typeof id !== 'string' || !id) return fail('INVALID_ARG', '缺少任务 ID')
    return ok(cancelTask(id))
  })

  ipcMain.handle(CH.appInfo, () =>
    ok({
      version: app.getVersion(),
      platform: process.platform,
      dataRoot: getPaths().root,
      gameDir: getPaths().gameDir,
      dataDir: getPaths().dataDir,
      electron: process.versions.electron
    })
  )

  ipcMain.handle(CH.settingsGet, async () => ok(await loadSettings()))
  ipcMain.handle(CH.settingsSet, async (_e, next: Settings) => {
    const saved = await saveSettings(next)
    // Proxy changes must take effect immediately, not after a restart.
    setDownloadSpeedLimit(saved.download?.speedLimitKb ?? 0)
    setVerifySsl(saved.verifySsl !== false)
    await applyProxy(saved.network?.proxy ?? '').catch(() => undefined)
    return ok(saved)
  })

  ipcMain.handle(CH.instanceList, async () => ok(await listInstances()))
  ipcMain.handle(CH.instanceCreate, async (_e, input: Parameters<typeof createInstance>[0]) => {
    // PCL2 applies the global 「版本隔离」 default to newly installed versions;
    // an explicit value (e.g. importing a modpack) always wins.
    const settings = await loadSettings()
    return ok(await createInstance({ ...input, isolation: input.isolation ?? settings.versionIsolation }))
  })
  ipcMain.handle(CH.instanceUpdate, async (_e, id: string, patch: Partial<Parameters<typeof updateInstance>[1]>) =>
    ok(await updateInstance(id, patch))
  )
  ipcMain.handle(CH.instanceDelete, async (_e, id: string) => ok(await deleteInstance(id)))

  ipcMain.handle(CH.versionList, async (_e, includeSnapshots = false) => {
    const manifest = await fetchManifest((await loadSettings()).download.versionSource)
    const list: VersionSummary[] = manifest.versions
      .filter((v) => includeSnapshots || v.type === 'release')
      .map((v) => ({ id: v.id, type: v.type, releaseTime: v.releaseTime }))
    return ok(list)
  })

  ipcMain.handle(CH.versionLocal, async () => ok<LocalVersionInfo[]>(await listLocalVersions()))

  ipcMain.handle(CH.versionDetail, async (_e, id: string) => {
    const detail = await readVersionDetail(id)
    return detail ? ok(detail) : fail('NOT_FOUND', `版本 ${id} 不在本地`)
  })

  ipcMain.handle(CH.versionUpdate, async (_e, id: string, patch: VersionSettingPatch) => {
    const detail = await updateVersionSettings(id, patch ?? {})
    return detail ? ok(detail) : fail('NOT_FOUND', `版本 ${id} 不在本地`)
  })

  ipcMain.handle(CH.versionToggleMod, async (_e, id: string, file: string, enabled: boolean) => {
    const mod = await toggleMod(id, file, enabled)
    if (!mod) return fail('INVALID_ARG', `无法切换 ${file}（文件不存在或重名）`)
    const detail = await readVersionDetail(id)
    return detail ? ok(detail) : fail('NOT_FOUND', `版本 ${id} 不在本地`)
  })

  // Mods / resource packs / shader packs / datapacks all live in their own folder
  // and are toggled the same way (rename to `.disabled`).
  ipcMain.handle(CH.versionFiles, async (_e, id: string, folder: ContentFolder) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    return ok(await listFolderFiles(detail.gameDir, folder))
  })

  // Thumbnails for `mods/`, `resourcepacks/` and `shaderpacks/` rows. Missing or
  // non-PNG archives come back as `null` so the UI can draw its fallback cube.
  ipcMain.handle(CH.versionFileIcons, async (_e, id: string, folder: IconFolder) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    return ok(await readFolderIcons(join(detail.gameDir, folder), folder))
  })

  // PCL's 「安装」 button on the resource-pack / shader / datapack pages: copy
  // archives picked from disk into that folder (same-name files are skipped).
  ipcMain.handle(CH.versionImportFiles, async (_e, id: string, folder: ContentFolder) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    const filter =
      folder === 'resourcepacks'
        ? [{ name: '资源包', extensions: ['zip'] }]
        : folder === 'shaderpacks'
          ? [{ name: '光影包', extensions: ['zip'] }]
          : [{ name: '数据包', extensions: ['zip', 'jar'] }]
    const picked = await dialog.showOpenDialog({
      title: '选择文件',
      properties: ['openFile', 'multiSelections'],
      filters: filter
    })
    if (picked.canceled || picked.filePaths.length === 0) {
      return ok({ copied: 0, files: await listFolderFiles(detail.gameDir, folder) })
    }
    const targetDir = join(detail.gameDir, folder)
    await mkdir(targetDir, { recursive: true })
    let copied = 0
    for (const source of picked.filePaths) {
      const target = join(targetDir, basename(source))
      if (await exists(target)) continue
      await copyFile(source, target)
      copied += 1
    }
    return ok({ copied, files: await listFolderFiles(detail.gameDir, folder) })
  })

  ipcMain.handle(
    CH.versionToggleFile,
    async (_e, id: string, folder: ContentFolder, file: string, enabled: boolean) => {
      const file2 = await toggleFolderFile(id, folder, file, enabled)
      if (!file2) return fail('INVALID_ARG', `无法切换 ${file}（文件不存在或重名）`)
      const detail = await readVersionDetail(id)
      return detail ? ok(detail) : fail('NOT_FOUND', `版本 ${id} 不在本地`)
    }
  )

  // PCL2-style Mod 管理: import jars picked from disk and bulk-toggle the whole
  // mods folder. Both return the refreshed detail so the renderer stays in sync.
  ipcMain.handle(CH.modsInstallFromFile, async (_e, id: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    const picked = await dialog.showOpenDialog({
      title: '选择要安装的 Mod',
      properties: ['openFile', 'multiSelections'],
      filters: [{ name: 'Mod', extensions: ['jar'] }]
    })
    if (picked.canceled || picked.filePaths.length === 0) {
      return ok({ copied: 0, detail })
    }
    const modsDir = join(detail.gameDir, 'mods')
    await mkdir(modsDir, { recursive: true })
    let copied = 0
    for (const source of picked.filePaths) {
      const target = join(modsDir, basename(source))
      if (await exists(target)) continue
      await copyFile(source, target)
      copied += 1
    }
    const next = await readVersionDetail(id)
    return ok({ copied, detail: next })
  })

  // PCL-style "click a row to see details": resolve one jar against Modrinth.
  ipcMain.handle(CH.modsLookup, async (_e, id: string, file: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    if (!detail.mods.some((mod) => mod.file === file)) {
      return fail('INVALID_ARG', `${file} 不在 mods 文件夹里`)
    }
    return ok(await lookupModInfo(join(detail.gameDir, 'mods', file)))
  })

  ipcMain.handle(CH.modsSetAllEnabled, async (_e, id: string, enabled: boolean) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    for (const mod of detail.mods) {
      if (mod.enabled === enabled) continue
      await toggleMod(id, mod.file, enabled)
    }
    const next = await readVersionDetail(id)
    return ok(next)
  })

  // Screenshots live in `<gameDir>/screenshots`; the main process sends 360px
  // JPEG thumbnails so the renderer never has to load multi-MB originals.
  ipcMain.handle(CH.versionScreenshots, async (_e, id: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    return ok(await listScreenshots(detail.gameDir))
  })

  // Delete a whole version folder (saves / mods / config included). The renderer
  // asks for a red confirmation first; this handler only refuses unsafe ids and a
  // version that is currently running.
  ipcMain.handle(CH.versionDelete, async (_e, id: string) => {
    if (typeof id !== 'string' || id.trim() === '') return fail('INVALID_ARG', '版本名不能为空')
    if (/[\\/]/.test(id) || id === '.' || id === '..') return fail('INVALID_ARG', '版本名包含非法字符')
    if (running?.instanceId === id) return fail('INVALID_ARG', '这个版本正在运行，先结束游戏再删除')
    const dir = join(getPaths().versionsDir, id)
    if (!exists(dir)) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    await rm(dir, { recursive: true, force: true })
    log('install', `deleted version ${id} (${dir})`)
    return ok(true)
  })

  // Export a version as a zip that the pack importer can read back: the archive
  // stores `versions/<id>/…`, so re-importing it recreates the same instance.
  ipcMain.handle(CH.versionExport, async (_e, id: string, request?: ExportRequest) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    const packName = (request?.name ?? detail.name ?? id).trim() || id
    const packVersion = (request?.packVersion ?? '1.0.0').trim() || '1.0.0'
    const format = request?.format === 'mrpack' ? 'mrpack' : 'zip'
    const result = await dialog.showSaveDialog({
      title: format === 'mrpack' ? '导出整合包（.mrpack）' : '导出整合包（.zip）',
      defaultPath: `${packName}-${packVersion}.${format}`,
      filters:
        format === 'mrpack'
          ? [{ name: 'Modrinth 整合包', extensions: ['mrpack'] }]
          : [{ name: '整合包压缩包', extensions: ['zip'] }]
    })
    if (result.canceled || !result.filePath) return ok<{ path: string } | null>(null)
    try {
      const exported = await exportModpack({
        modsDir: join(detail.gameDir, 'mods'),
        gameDir: detail.gameDir,
        outPath: result.filePath,
        name: packName,
        packVersion,
        format,
        mcVersion: detail.mcVersion,
        loader: detail.loader,
        iconPath: detail.icon,
        selection: request?.selection
      })
      log(
        'install',
        `exported modpack ${id} -> ${exported.path} (modrinth=${exported.resolved}, bundled=${exported.bundled}, disabled=${exported.skipped})`
      )
      return ok(exported)
    } catch (error) {
      return fail('INTERNAL', `导出失败：${String(error)}`)
    }
  })

  // 「读取配置 / 保存配置」 for the export page: kept in
  // `versions/<id>/CMC/export.json` so it travels with the instance folder.
  ipcMain.handle(CH.versionExportConfigGet, async (_e, id: string) => {
    const meta = metaPath(id)
    if (!meta) return ok<ExportRequest | null>(null)
    return ok(await readJson<ExportRequest | null>(join(dirname(meta), 'export.json'), null))
  })

  ipcMain.handle(CH.versionExportConfigSet, async (_e, id: string, request: ExportRequest) => {
    const meta = metaPath(id)
    if (!meta) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    await writeJson(join(dirname(meta), 'export.json'), request)
    return ok(true)
  })

  // Multiplayer list: `servers.dat` next to the version's game directory. Both
  // PCL and Minecraft read the same file, so editing it here stays in sync.
  ipcMain.handle(CH.versionServersRead, async (_e, id: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    try {
      return ok(await readServers(detail.gameDir))
    } catch (error) {
      return fail('INVALID_ARG', `servers.dat 读取失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.versionServersWrite, async (_e, id: string, list: ServerEntry[]) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    if (!Array.isArray(list)) return fail('INVALID_ARG', '服务器列表格式不对')
    if (list.length > 200) return fail('INVALID_ARG', '服务器列表太长（最多 200 条）')
    const clean: ServerEntry[] = []
    for (const item of list) {
      const name = String(item?.name ?? '').trim()
      const ip = String(item?.ip ?? '').trim()
      const invalid = validateServer(name, ip)
      if (invalid) return fail('INVALID_ARG', invalid)
      clean.push({
        name: name || ip,
        ip,
        ...(typeof item?.acceptTextures === 'boolean' ? { acceptTextures: item.acceptTextures } : {}),
        ...(item?.icon ? { icon: item.icon } : {})
      })
    }
    try {
      await writeServers(detail.gameDir, clean)
    } catch (error) {
      return fail('INTERNAL', `servers.dat 写入失败：${String(error)}`)
    }
    log('system', `wrote ${clean.length} server(s) for version ${id}`)
    return ok(clean)
  })

  // One TCP reachability probe; the renderer shows "—" when nothing answered.
  ipcMain.handle(CH.versionServersPing, async (_e, ip: string) => {
    if (typeof ip !== 'string' || ip.trim() === '') return fail('INVALID_ARG', '服务器地址不能为空')
    return ok({ ip, ms: await pingServer(ip) })
  })

  ipcMain.handle(CH.versionSkinGet, async (_e, accountId: string) => {
    if (typeof accountId !== 'string' || accountId === '') return fail('INVALID_ARG', '账户 id 不能为空')
    try {
      return ok(await readSkin(accountId))
    } catch (error) {
      return fail('INTERNAL', `皮肤读取失败：${String(error)}`)
    }
  })


  // ---- Cloud saves (P4) -------------------------------------------------
  const cloudConfig = async (): Promise<{ enabled: boolean; url: string; user: string; remoteDir: string }> => {
    const settings = await loadSettings()
    return settings.cloud
  }

  const cloudAuth = async (): Promise<ReturnType<typeof cloudAuthOf> | null> => {
    const config = await cloudConfig()
    if (!config.url.trim()) return null
    const password = await getCloudPassword()
    return cloudAuthOf({ url: config.url, user: config.user, password })
  }

  const requireInstance = async (versionId: string) => {
    const instance = await readVersionDetail(versionId)
    if (!instance) throw new Error(`版本 ${versionId} 不存在`)
    return instance
  }

  ipcMain.handle(CH.cloudPasswordHas, async () => ok({ has: await hasCloudPassword() }))

  ipcMain.handle(CH.cloudPasswordSet, async (_e, value: string) => {
    try {
      const result = await setCloudPassword(String(value ?? '').trim())
      if (!result.ok) return fail('INVALID_ARG', result.error ?? '密码保存失败')
      log('system', 'WebDAV credential updated')
      return ok({ ok: true })
    } catch (error) {
      return fail('INTERNAL', `保存 WebDAV 密码失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.cloudTest, async () => {
    const auth = await cloudAuth()
    if (!auth) return fail('INVALID_ARG', '先在设置里填写 WebDAV 地址')
    const result = await testConnection(auth)
    return result.ok ? ok(result) : fail('NETWORK', result.message)
  })

  ipcMain.handle(CH.saveListLocal, async (_e, versionId: string) => {
    try {
      const instance = await requireInstance(versionId)
      return ok(listLocalSaves(instanceGameDir(instance)))
    } catch (error) {
      return fail('INTERNAL', `读取本地存档失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.saveRemoteList, async (_e, versionId: string) => {
    const auth = await cloudAuth()
    if (!auth) return fail('INVALID_ARG', '先在设置里配置 WebDAV')
    try {
      const config = await cloudConfig()
      return ok(await listRemoteSaves(auth, config.remoteDir || 'mcsave', versionId))
    } catch (error) {
      return fail('NETWORK', `读取云端存档失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.saveUpload, async (_e, versionId: string, name: string) => {
    const auth = await cloudAuth()
    if (!auth) return fail('INVALID_ARG', '先在设置里配置 WebDAV')
    if (!name) return fail('INVALID_ARG', '存档名不能为空')
    try {
      const instance = await requireInstance(versionId)
      const config = await cloudConfig()
      const result = await uploadSave(auth, config.remoteDir || 'mcsave', instanceGameDir(instance), versionId, name)
      log('system', `cloud save uploaded: ${name} (${result.bytes} bytes)`)
      return ok(result)
    } catch (error) {
      return fail('NETWORK', `上传存档失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.saveDownload, async (_e, versionId: string, name: string) => {
    const auth = await cloudAuth()
    if (!auth) return fail('INVALID_ARG', '先在设置里配置 WebDAV')
    try {
      const instance = await requireInstance(versionId)
      const config = await cloudConfig()
      const result = await downloadSave(auth, config.remoteDir || 'mcsave', instanceGameDir(instance), versionId, name)
      log('system', `cloud save downloaded: ${name}${result.movedAside ? ` (local moved to ${result.movedAside})` : ''}`)
      return ok(result)
    } catch (error) {
      return fail('NETWORK', `下载存档失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.saveRemoteDelete, async (_e, versionId: string, name: string) => {
    const auth = await cloudAuth()
    if (!auth) return fail('INVALID_ARG', '先在设置里配置 WebDAV')
    try {
      const config = await cloudConfig()
      await deleteRemoteSave(auth, config.remoteDir || 'mcsave', versionId, name)
      return ok({ ok: true })
    } catch (error) {
      return fail('NETWORK', `删除云端存档失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.saveDuplicate, async (_e, versionId: string, name: string, nextName: string) => {
    try {
      const instance = await requireInstance(versionId)
      return ok({ name: await duplicateSave(instanceGameDir(instance), name, nextName) })
    } catch (error) {
      return fail('INTERNAL', `复制存档失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.saveOpenFolder, async (_e, versionId: string) => {
    const instance = await requireInstance(versionId)
    const dir = savesDir(instanceGameDir(instance))
    const opening = await openFolderOrExplain(dir)
    if (opening) return fail('INVALID_ARG', opening)
    return ok({ dir })
  })

  ipcMain.handle(CH.versionSkinPreset, async (_e, accountId: string, preset: string) => {
    if (typeof accountId !== 'string' || accountId === '') return fail('INVALID_ARG', '账户 id 不能为空')
    if (preset !== 'steve' && preset !== 'alex' && preset !== 'random') {
      return fail('INVALID_ARG', '未知的内置皮肤')
    }
    const picked = preset === 'random' ? (Math.random() < 0.5 ? 'steve' : 'alex') : preset
    try {
      await savePresetSkin(accountId, picked)
      log('system', `builtin skin ${picked} applied to account ${accountId}`)
      return ok(await readSkin(accountId))
    } catch (error) {
      return fail('INTERNAL', `内置皮肤写入失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.versionSkinChoose, async (_e, accountId: string) => {
    if (typeof accountId !== 'string' || accountId === '') return fail('INVALID_ARG', '账户 id 不能为空')
    const picked = await dialog.showOpenDialog({
      title: '选择皮肤 PNG（64×64 或旧版 64×32）',
      properties: ['openFile'],
      filters: [{ name: 'PNG 图片', extensions: ['png'] }]
    })
    if (picked.canceled || !picked.filePaths[0]) return ok(null)
    try {
      const file = await saveSkin(accountId, picked.filePaths[0])
      log('system', `skin saved for account ${accountId}: ${file}`)
      return ok(await readSkin(accountId))
    } catch (error) {
      return fail('INVALID_ARG', String(error instanceof Error ? error.message : error))
    }
  })

  ipcMain.handle(CH.versionSkinClear, async (_e, accountId: string) => {
    if (typeof accountId !== 'string' || accountId === '') return fail('INVALID_ARG', '账户 id 不能为空')
    await clearSkin(accountId)
    return ok(null)
  })

  ipcMain.handle(CH.versionSkinApply, async (_e, id: string, accountId: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    const accounts = await loadAccounts()
    const account = accounts.accounts.find((item) => item.id === accountId)
    if (!account) return fail('NOT_FOUND', '找不到这个账户')
    try {
      const applied = await applySkin(detail.gameDir, account.name, skinFile(accountId), detail.mcVersion)
      log('system', `skin applied to version ${id} for ${account.name}: ${JSON.stringify(applied)}`)
      return ok(applied)
    } catch (error) {
      return fail('INTERNAL', `皮肤应用失败：${String(error)}`)
    }
  })

  // Per-version icon: copy the picked image into `versions/<id>/CMC/icon.<ext>`
  // so the version stays self-contained (moving the launcher folder keeps it).
  ipcMain.handle(CH.versionPickIcon, async (_e, id: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    const result = await dialog.showOpenDialog({
      title: '选择版本图标',
      properties: ['openFile'],
      filters: [{ name: '图片', extensions: ['png', 'jpg', 'jpeg', 'webp', 'gif', 'bmp'] }]
    })
    const source = result.filePaths[0]
    if (result.canceled || !source) return ok(detail)

    const dir = join(detail.versionDir, 'CMC')
    await mkdir(dir, { recursive: true })
    // Drop any previous icon first so `icon.png` and `icon.jpg` never coexist.
    for (const name of await readdir(dir).catch(() => [] as string[])) {
      if (name.startsWith('icon.')) await rm(join(dir, name), { force: true })
    }
    const target = join(dir, `icon${extname(source).toLowerCase() || '.png'}`)
    await copyFile(source, target)
    const updated = await updateVersionSettings(id, { icon: target })
    return updated ? ok(updated) : fail('INTERNAL', `无法保存 ${id} 的图标`)
  })

  ipcMain.handle(CH.versionIcon, async (_e, id: string) => {
    const detail = await readVersionDetail(id)
    if (!detail?.icon) return ok<string | null>(null)
    try {
      const bytes = await readFile(detail.icon)
      // SVG must be `image/svg+xml`; `image/svg` is rejected by Chromium, which
      // shows a broken-image placeholder (the Forge/NeoForge built-in logos are SVG).
      const mime = IMAGE_MIME[extname(detail.icon).slice(1).toLowerCase()] ?? 'image/png'
      return ok<string | null>(`data:${mime};base64,${bytes.toString('base64')}`)
    } catch {
      return ok<string | null>(null)
    }
  })

  // Silent mod update check (P2-d): never opens a dialog, the renderer decides
  // how loud to be. Only Modrinth is queried because it needs no API key.
  ipcMain.handle(CH.modsCheckUpdates, async (_e, id: string) => {
    const instance = await readInstance(id)
    if (instance?.noModUpdate) {
      return fail('INVALID_ARG', '这个版本开启了「禁止更新 Mod」，可在 版本设置 → 设置 → 高级设置 里关掉')
    }
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    try {
      const report = await checkModUpdates({
        gameDir: detail.gameDir,
        mcVersion: detail.mcVersion,
        loader: detail.loader.type
      })
      return ok(report)
    } catch (error) {
      return fail('NETWORK', `检查模组更新失败：${String(error)}`)
    }
  })

  // Resource centre (P3): Modrinth-only catalogue. Search / project / versions
  // are read-only; `content:plan` resolves required dependencies and
  // `content:install` downloads the plan into the local version's folder.
  ipcMain.handle(CH.contentSearch, async (_e, input: unknown) => {
    const query = (input ?? {}) as Parameters<typeof searchContent>[0] & {
      source?: 'modrinth' | 'curseforge'
    }
    try {
      if (query.source === 'curseforge') {
        return ok(await searchCurseForge(query))
      }
      return ok(await searchContent(query))
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error)
      if (message.includes('CurseForge API Key')) return fail('AUTH_FAILED', message)
      return fail('NETWORK', `搜索失败：${message}`)
    }
  })

  ipcMain.handle(CH.contentProject, async (_e, idOrSlug: string) => {
    try {
      return ok(isCurseId(idOrSlug) ? await fetchCurseProject(idOrSlug) : await fetchProject(idOrSlug))
    } catch (error) {
      return fail('NETWORK', `读取项目失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.contentVersions, async (_e, projectId: string, filter: unknown) => {
    try {
      const range = (filter ?? {}) as { mcVersion?: string; loader?: string }
      return ok(
        isCurseId(projectId)
          ? await fetchCurseVersions(projectId, range)
          : await fetchVersions(projectId, range)
      )
    } catch (error) {
      return fail('NETWORK', `读取版本列表失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.contentPlan, async (_e, input: { projectVersionId: string; mcVersion: string; loader: string }) => {
    try {
      if (isCurseId(input.projectVersionId)) {
        const version = await fetchCurseVersion(input.projectVersionId)
        if (!version) return fail('NOT_FOUND', '这个文件在 CurseForge 上不存在了')
        return ok(await buildCursePlan(version, { mcVersion: input.mcVersion, loader: input.loader }))
      }
      const [version] = await fetchVersionsByIds([input.projectVersionId])
      if (!version) return fail('NOT_FOUND', '这个版本在 Modrinth 上不存在了')
      return ok(await buildInstallPlan(version, { mcVersion: input.mcVersion, loader: input.loader }))
    } catch (error) {
      return fail('NETWORK', `解析依赖失败：${String(error)}`)
    }
  })

  ipcMain.handle(
    CH.contentInstall,
    async (
      _e,
      input: {
        versionId: string
        projectVersionId: string
        target: ContentTarget
        /** When false the launcher installs exactly one file and lets the user
         *  pick the dependencies by hand from the 前置资源 list. */
        includeDependencies?: boolean
      }
    ) => {
      const detail = await readVersionDetail(input.versionId)
      if (!detail) return fail('NOT_FOUND', `版本 ${input.versionId} 不在本地`)
      try {
        const curseforge = isCurseId(input.projectVersionId)
        let fullPlan: Parameters<typeof installContentPlan>[0]['plan']
        if (curseforge) {
          const version = await fetchCurseVersion(input.projectVersionId)
          if (!version) return fail('NOT_FOUND', '这个文件在 CurseForge 上不存在了')
          fullPlan = await buildCursePlan(version, {
            mcVersion: detail.mcVersion,
            loader: detail.loader.type
          })
        } else {
          const [version] = await fetchVersionsByIds([input.projectVersionId])
          if (!version) return fail('NOT_FOUND', '这个版本在 Modrinth 上不存在了')
          fullPlan = await buildInstallPlan(version, {
            mcVersion: detail.mcVersion,
            loader: detail.loader.type
          })
        }
        const plan =
          input.includeDependencies === false
            ? { ...fullPlan, dependencies: [], unresolved: [] }
            : fullPlan
        await ensureInstance({ versionId: detail.id, mcVersion: detail.mcVersion })
        const result = await installContentPlan({
          versionId: detail.id,
          gameDir: detail.gameDir,
          target: input.target,
          plan,
          onProgress: (done, total, bytesDone, bytesTotal, label) =>
            emitProgress({
              phase: 'assets',
              done,
              total,
              bytesDone,
              bytesTotal,
              current: label
            })
        })
        return ok(result)
      } catch (error) {
        return fail('NETWORK', `安装失败：${String(error)}`)
      }
    }
  )

  ipcMain.handle(CH.modsApplyUpdates, async (_e, id: string, updates: ModUpdate[]) => {
    const instance = await readInstance(id)
    if (!instance) return fail('NOT_FOUND', '没有找到这个版本')
    const gameDir = instanceGameDir(instance)
    try {
      const result = await applyModUpdates(gameDir, updates ?? [])
      return ok(result)
    } catch (error) {
      return fail('NETWORK', `批量更新失败：${error instanceof Error ? error.message : String(error)}`)
    }
  })

  ipcMain.handle(CH.versionModpackUpdate, async (_e, id: string) => {
    const instance = await readInstance(id)
    if (!instance) return fail('NOT_FOUND', '没有找到这个版本')
    return ok(await checkModpackUpdate(instance))
  })

  ipcMain.handle(CH.curseTest, async (_e, key: string) => ok(await testCurseKey(key)))

  // Built-in icon library (shipped art + files dropped into CMC/icons/).
  ipcMain.handle(CH.iconList, async () => ok(await listPickerIcons()))

  // Pick one of the built-in icons for a version; `null` clears it again.
  ipcMain.handle(CH.versionSetIcon, async (_e, id: string, iconId: string | null) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    if (iconId === null) {
      const cleared = await updateVersionSettings(id, { icon: null })
      return cleared ? ok(cleared) : fail('INTERNAL', `无法清除 ${id} 的图标`)
    }
    const source = await iconFilePath(iconId)
    if (!source) return fail('NOT_FOUND', `找不到内置图标 ${iconId}`)
    const dir = join(detail.versionDir, 'CMC')
    await mkdir(dir, { recursive: true })
    for (const name of await readdir(dir).catch(() => [] as string[])) {
      if (name.startsWith('icon.')) await rm(join(dir, name), { force: true })
    }
    const target = join(dir, `icon${extname(source).toLowerCase()}`)
    await copyFile(source, target)
    const updated = await updateVersionSettings(id, { icon: target })
    return updated ? ok(updated) : fail('INTERNAL', `无法保存 ${id} 的图标`)
  })

  // Per-version shortcuts (version folder / mods / resourcepacks / … / logs).
  ipcMain.handle(CH.openInstanceFolder, async (_e, id: string, kind: string) => {
    const detail = await readVersionDetail(id)
    if (!detail) return fail('NOT_FOUND', `版本 ${id} 不在本地`)
    const named: Record<string, string> = {
      version: detail.versionDir,
      mods: join(detail.gameDir, 'mods'),
      resourcepacks: join(detail.gameDir, 'resourcepacks'),
      shaderpacks: join(detail.gameDir, 'shaderpacks'),
      datapacks: join(detail.gameDir, 'datapacks'),
      schematics: join(detail.gameDir, 'schematics'),
      screenshots: join(detail.gameDir, 'screenshots'),
      saves: join(detail.gameDir, 'saves'),
      config: join(detail.gameDir, 'config'),
      logs: join(detail.gameDir, 'logs')
    }
    const dir = named[kind] ?? detail.versionDir
    const opening = await openFolderOrExplain(dir)
    if (opening) return fail('INVALID_ARG', opening)
    return ok(dir)
  })

  // Open a http(s) link in the user's default browser (MC wiki, Modrinth, …).
  // Only http/https are forwarded so a renderer bug cannot launch local files.
  ipcMain.handle(CH.openUrl, async (_e, url: string) => {
    try {
      const parsed = new URL(String(url))
      if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
        return fail('INVALID_ARG', '只允许打开 http/https 链接')
      }
      await shell.openExternal(parsed.toString())
      return ok(true)
    } catch (error) {
      return fail('INVALID_ARG', `链接无效：${String(error)}`)
    }
  })

  /**
   * Renderer-side diagnostics: lets the UI push a line into the same log panel
   * and log file, so "nothing happened" cases leave a trace.
   */
  ipcMain.handle(CH.clientLog, async (_e, input: { text: string; stream?: string }) => {
    const text = String(input?.text ?? '').slice(0, 2000)
    if (!text) return ok(false)
    log(input?.stream === 'stderr' ? 'stderr' : 'system', text)
    return ok(true)
  })

  ipcMain.handle(CH.logExport, async (_e, input: { text: string; name?: string }) => {
    const text = String(input?.text ?? '')
    if (!text.trim()) return fail('INVALID_ARG', '日志还是空的，没有可导出的内容。')
    const stamp = new Date().toISOString().replace(/[-:]/g, '').slice(0, 15)
    const suggested = String(input?.name ?? `cmc-log-${stamp}.txt`).replace(/[\\/:*?"<>|]/g, '_')
    const pick = await dialog.showSaveDialog({
      title: '导出运行日志',
      defaultPath: join(getPaths().logsDir, suggested),
      filters: [{ name: '文本文件', extensions: ['txt', 'log'] }]
    })
    if (pick.canceled || !pick.filePath) return ok(false)
    await writeFile(pick.filePath, text, 'utf8')
    log('system', `日志已导出到 ${pick.filePath}`)
    return ok(pick.filePath)
  })

  ipcMain.handle(CH.loaderList, async (_e, type: LoaderType, mcVersion: string) => {
    try {
      return ok<LoaderVersionInfo[]>(await listLoaderVersions(type, mcVersion))
    } catch (error) {
      return fail('NETWORK', String(error))
    }
  })

  ipcMain.handle(CH.installVanilla, async (_e, input: string | { versionId: string; name?: string }) => {
    const versionId = typeof input === 'string' ? input : input.versionId
    const name = typeof input === 'string' ? '' : (input.name ?? '')
    const custom = name ? sanitizeVersionName(name) : ''
    const targetId = custom ? uniqueVersionId(custom) : versionId
    const taskId = beginTask(`Minecraft ${versionId}`, 'install', INSTALL_STEPS)
    const onProgress = (progress: Progress): void => {
      emitProgress(progress)
      updateTaskProgress(taskId, progress)
    }
    try {
      launchController?.abort()
      launchController = new AbortController()
      // 任务管理里的「取消」按钮走的就是这个 signal。
      bindTaskAbort(taskId, () => launchController?.abort())
      const result = await installVanilla(targetId, {
        aliasOf: targetId === versionId ? undefined : versionId,
        mcVersion: versionId,
        loader: null,
        onProgress,
        signal: launchController.signal
      })
      if (targetId !== versionId) {
        // A custom name means the user wants this to look like a pack.
        await ensureInstance({ versionId: targetId, name: targetId, mcVersion: versionId })
      }
      await applyDefaultIcon(targetId, 'vanilla')
      markStep(taskId, 'done', 'done')
      finishTask(taskId, 'done')
      return ok(result)
    } catch (error) {
      const cancelled = launchController?.signal.aborted === true
      finishTask(taskId, 'failed', cancelled ? '已取消' : String(error))
      if (cancelled) {
        log('install', `cancelled: ${taskId}`)
        return fail('CANCELLED', '已取消')
      }
      emitProgress({
        phase: 'error',
        done: 0,
        total: 0,
        bytesDone: 0,
        bytesTotal: 0,
        current: targetId,
        message: String(error)
      })
      return fail('INTERNAL', String(error))
    }
  })

  ipcMain.handle(
    CH.installLoader,
    async (_e, input: { mcVersion: string; type: LoaderType; version: string; name?: string }) => {
    const taskId = beginTask(
      `${input.mcVersion} + ${input.type} ${input.version}`,
      'install',
      INSTALL_STEPS
    )
    const onProgress = (progress: Progress): void => {
      emitProgress(progress)
      updateTaskProgress(taskId, progress)
    }
    try {
      launchController?.abort()
      launchController = new AbortController()
      // 任务管理里的「取消」按钮走的就是这个 signal。
      bindTaskAbort(taskId, () => launchController?.abort())
      const result = await installLoader({
        ...input,
        onProgress,
        signal: launchController.signal
      })
      // Record loader info right away so the version list shows the badge
      // before the first launch creates the instance metadata. The display name
      // lives in the metadata, so a Forge install that could not be renamed
      // still shows the user's chosen name.
      const displayName = input.name?.trim()
      await ensureInstance({
        versionId: result.versionId,
        ...(displayName ? { name: sanitizeVersionName(displayName) } : {}),
        mcVersion: input.mcVersion,
        loader: { type: input.type, version: input.version }
      })
      await applyDefaultIcon(result.versionId, input.type)
      markStep(taskId, 'done', 'done')
      finishTask(taskId, 'done')
      return ok(result)
    } catch (error) {
      const cancelled = launchController?.signal.aborted === true
      finishTask(taskId, 'failed', cancelled ? '已取消' : String(error))
      if (cancelled) {
        log('install', `cancelled: ${taskId}`)
        return fail('CANCELLED', '已取消')
      }
      emitProgress({
        phase: 'error',
        done: 0,
        total: 0,
        bytesDone: 0,
        bytesTotal: 0,
        current: `${input.mcVersion} + ${input.type}`,
        message: String(error)
      })
      return fail('INTERNAL', String(error))
    }
  })

  ipcMain.handle(CH.modpackPick, async () => {
    try {
      const picked = await dialog.showOpenDialog({
        title: '选择整合包',
        properties: ['openFile'],
        filters: [
          { name: '整合包', extensions: ['zip', 'mrpack', '7z'] },
          { name: '所有文件', extensions: ['*'] }
        ]
      })
      const file = picked.canceled ? undefined : picked.filePaths[0]
      if (!file) return ok<ModpackInfo | null>(null)
      const descriptor = await inspectPack(file)
      return ok(toModpackInfo(file, descriptor))
    } catch (error) {
      return fail('INTERNAL', `读取整合包失败：${String(error)}`)
    }
  })

  /** Folder-style packs ("懒人包") are picked through the directory dialog. */
  ipcMain.handle(CH.modpackPickFolder, async () => {
    try {
      const picked = await dialog.showOpenDialog({ title: '选择懒人包文件夹', properties: ['openDirectory'] })
      const folder = picked.canceled ? undefined : picked.filePaths[0]
      if (!folder) return ok<ModpackInfo | null>(null)
      const descriptor = await inspectPack(folder)
      return ok(toModpackInfo(folder, descriptor))
    } catch (error) {
      return fail('INTERNAL', `读取懒人包失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.modpackInspect, async (_e, input: { path: string }) => {
    try {
      if (!input?.path) return fail('INVALID_ARG', '缺少整合包路径')
      const descriptor = await inspectPack(input.path)
      return ok(toModpackInfo(input.path, descriptor))
    } catch (error) {
      return fail('INTERNAL', `读取整合包失败：${String(error)}`)
    }
  })

  /** Let the user pick where a fat pack should be extracted. */
  ipcMain.handle(CH.pickDirectory, async (_e, input: { title?: string; defaultPath?: string } | undefined) => {
    try {
      const picked = await dialog.showOpenDialog({
        title: input?.title ?? '选择存放位置',
        ...(input?.defaultPath ? { defaultPath: input.defaultPath } : {}),
        properties: ['openDirectory', 'createDirectory']
      })
      const folder = picked.canceled ? undefined : picked.filePaths[0]
      return ok<string | null>(folder ?? null)
    } catch (error) {
      return fail('INTERNAL', String(error))
    }
  })

  /**
   * Fallback for environments where `webUtils.getPathForFile` returns nothing:
   * the renderer sends the dropped file's bytes and we stage them on disk.
   */
  ipcMain.handle(CH.modpackBytes, async (_e, input: { name: string; data: ArrayBuffer }) => {
    try {
      const target = await stageDroppedPack(input?.name, input?.data)
      const descriptor = await inspectPack(target)
      return ok(toModpackInfo(target, descriptor))
    } catch (error) {
      return fail('INTERNAL', `读取整合包失败：${String(error)}`)
    }
  })

  ipcMain.handle(CH.modpackInstall, async (_e, input: { path: string; name?: string; destDir?: string }) => {
    const taskId = beginTask(input?.name || '整合包导入', 'install', [
      ...INSTALL_STEPS,
      { id: 'done', label: '导入完成' }
    ])
    const onProgress = (progress: Progress): void => {
      emitProgress(progress)
      updateTaskProgress(taskId, progress)
    }
    try {
      if (!input?.path) return fail('INVALID_ARG', '缺少整合包路径')
      launchController?.abort()
      launchController = new AbortController()
      // 任务管理里的「取消」按钮走的就是这个 signal。
      bindTaskAbort(taskId, () => launchController?.abort())
      const result = await installModpack({
        path: input.path,
        ...(input.name?.trim() ? { name: input.name.trim() } : {}),
        ...(input.destDir?.trim() ? { destDir: input.destDir.trim() } : {}),
        onProgress,
        signal: launchController.signal
      })
      if (result.loader) {
        await applyDefaultIcon(result.versionId, result.loader.type)
      } else {
        await applyDefaultIcon(result.versionId, 'vanilla')
      }
      markStep(taskId, 'done', 'done')
      finishTask(taskId, 'done')
      log('modpack', `imported ${result.name} -> ${result.versionId} (${result.installedFiles} files)`)
      return ok<ModpackInstallSummary>({
        versionId: result.versionId,
        format: result.format,
        name: result.name,
        mcVersion: result.mcVersion,
        loader: result.loader,
        installedFiles: result.installedFiles,
        failedFiles: result.failedFiles.length,
        unresolved: result.unresolved,
        warnings: result.warnings,
        destDir: result.destDir
      })
    } catch (error) {
      const cancelled = launchController?.signal.aborted === true
      finishTask(taskId, 'failed', cancelled ? '已取消' : String(error))
      if (cancelled) {
        log('install', `cancelled: ${taskId}`)
        return fail('CANCELLED', '已取消')
      }
      emitProgress({
        phase: 'error',
        done: 0,
        total: 0,
        bytesDone: 0,
        bytesTotal: 0,
        current: '整合包',
        message: String(error)
      })
      return fail('INTERNAL', String(error))
    }
  })

  ipcMain.handle(CH.launchStart, async (_e, input: LaunchStartInput) => {
    try {
      return await startLaunch(input)
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error)
      emitLaunch({ status: 'crashed', exitMessage: message })
      return fail('INTERNAL', message)
    }
  })

  ipcMain.handle(CH.launchStop, async () => {
    running?.game.stop()
    return ok(true)
  })

  ipcMain.handle(CH.javaList, async (_e, force = false) => {
    const list: JavaCandidate[] = await scanJava(force)
    return ok(list)
  })

  /**
   * Memory picture for the "内存分配" card: how much the machine has, how much is
   * already used, and how much the selected version would receive right now
   * (following the chosen mode, or its own override).
   */
  ipcMain.handle(CH.systemMemory, async (_e, versionId?: string) => {
    const settings = await loadSettings()
    const target = versionId ? await readVersionDetail(versionId) : null
    const modable = (target?.loader.type ?? 'vanilla') !== 'vanilla'
    const modCount = target ? await countMods(target.gameDir) : 0
    const { totalMB, availableMB, usedMB } = systemMemoryMB()
    const autoMB = autoMemoryMB({ availableMB, modCount, modable })
    const gameMB = target
      ? target.memoryMB
      : settings.memoryMode === 'custom'
        ? clampMemoryMB(settings.memoryMB)
        : autoMB

    return ok({
      totalMB,
      usedMB,
      availableMB,
      gameMB,
      followsGlobal: target ? target.memoryFollowsGlobal : true,
      autoMB,
      memoryMode: settings.memoryMode,
      customMB: clampMemoryMB(settings.memoryMB),
      memoryOptimize: settings.memoryOptimize,
      modCount,
      modable
    })
  })

  ipcMain.handle(CH.systemOptimizeMemory, async () => ok(await optimizeSystemMemory()))

  ipcMain.handle(CH.aiConfigGet, async () => ok(await aiConfigView()))

  ipcMain.handle(CH.aiConfigSet, async (_e, patch: ConfigPatch) => {
    try {
      return ok(await aiSaveConfig(patch))
    } catch (error) {
      return fail('INVALID_ARG', error instanceof Error ? error.message : String(error))
    }
  })

  ipcMain.handle(CH.aiTest, async (_e, provider?: 'http' | 'anthropic' | 'agent') => {
    return ok(await aiTest(provider))
  })

  ipcMain.handle(CH.aiAnalyze, async (_e, reportId: string) => {
    if (typeof reportId !== 'string' || !reportId.trim()) {
      return fail('INVALID_ARG', '缺少报告 id')
    }
    return ok(await analyzeStoredReport(reportId, emitAi))
  })

  ipcMain.handle(CH.aiReportsList, async () => ok(await aiReportList()))

  ipcMain.handle(CH.aiReportRead, async (_e, id: string) => ok(await aiReportRead(id)))

  ipcMain.handle(CH.aiReportDelete, async (_e, id: string) => ok(await aiReportDelete(id)))

  ipcMain.handle(CH.aiReportsOpen, async () => ok(await aiOpenReportsFolder()))

  ipcMain.handle(CH.aiContextPreview, async (_e, versionId: string) => {
    const instance = versionId ? await ensureInstance({ versionId, name: versionId, mcVersion: versionId, javaPath: null }) : null
    const gameDir = instance ? instanceGameDir(instance) : getPaths().gameDir
    const json = versionId ? await resolveVersion(versionId, (await loadSettings()).download.source) : null
    const requiredMajor = json?.javaVersion?.majorVersion ?? 21
    return ok(
      await previewContext({
        versionId: versionId || '',
        gameDir,
        startedAt: Date.now() - 60_000,
        java: {
          path: '(预览)',
          version: `Java ${requiredMajor}`,
          vendor: 'unknown',
          arch: process.arch
        }
      })
    )
  })

  /**
   * Keep "Steve"/"Alex" offline accounts on their matching default texture:
   * the avatar, the skin card and the in-game body then all agree.
   */
  async function syncNamePresets(file: AccountsFile, onlyMissing = false): Promise<void> {
    for (const account of file.accounts) {
      if (account.type !== 'offline') continue
      try {
        // On boot we only fill in accounts that never picked a skin; an explicit
        // choice (even "Alex on a Steve-named account") is left alone.
        if (onlyMissing && (await readSkin(account.id))) continue
        await ensureNamePreset(account.id, account.name)
      } catch {
        // A locked skin file must not break the account list.
      }
    }
  }

  ipcMain.handle(CH.accountsList, async () => {
    const file = await loadAccounts()
    await syncNamePresets(file, true)
    return ok(accountsView(file))
  })

  ipcMain.handle(CH.accountsSkins, async () => {
    const file = await loadAccounts()
    const out: Record<string, string | null> = {}
    for (const account of file.accounts) {
      const skin = account.type === 'offline' ? await readSkin(account.id) : null
      out[account.id] = skin?.dataUrl ?? null
    }
    return ok(out)
  })

  ipcMain.handle(CH.accountsAddOffline, async (_e, name: string) => {
    try {
      const file = await addOfflineAccount(name)
      await syncNamePresets(file)
      return ok(accountsView(file))
    } catch (error) {
      return fail('INVALID_ARG', error instanceof Error ? error.message : String(error))
    }
  })

  ipcMain.handle(CH.accountsSelect, async (_e, id: string) => ok(accountsView(await selectAccount(id))))

  ipcMain.handle(CH.accountsRename, async (_e, id: string, name: string) => {
    try {
      const file = await renameAccount(id, name)
      await syncNamePresets(file)
      return ok(accountsView(file))
    } catch (error) {
      return fail('INVALID_ARG', error instanceof Error ? error.message : String(error))
    }
  })

  ipcMain.handle(CH.accountsRemove, async (_e, id: string) => ok(accountsView(await removeAccount(id))))

  ipcMain.handle(CH.appearancePickBackground, async () => {
    const result = await dialog.showOpenDialog({
      title: '选择启动器背景图片',
      properties: ['openFile'],
      filters: [{ name: '图片', extensions: ['png', 'jpg', 'jpeg', 'webp', 'gif', 'bmp'] }]
    })
    const source = result.filePaths[0]
    if (result.canceled || !source) return ok(await loadSettings())

    const paths = getPaths()
    await clearWallpapers()
    const target = join(paths.backgroundDir, `wallpaper${extname(source).toLowerCase() || '.png'}`)
    await copyFile(source, target)
    // The copy lives in CMC/background so the launcher stays portable.
    return ok(await saveSettings({ ...(await loadSettings()), backgroundImage: target }))
  })

  ipcMain.handle(CH.appearanceClearBackground, async () => {
    await clearWallpapers()
    return ok(await saveSettings({ ...(await loadSettings()), backgroundImage: null }))
  })

  // The renderer must work both under the dev server (http) and a packaged
  // file:// page, so the wallpaper travels as a data URL instead of a path.
  ipcMain.handle(CH.appearanceBackgroundData, async () => {
    const { backgroundImage } = await loadSettings()
    if (!backgroundImage) return ok<string | null>(null)
    try {
      const bytes = await readFile(backgroundImage)
      const ext = extname(backgroundImage).slice(1).toLowerCase() || 'png'
      const mime = ext === 'jpg' ? 'jpeg' : ext
      return ok<string | null>(`data:image/${mime};base64,${bytes.toString('base64')}`)
    } catch {
      return ok<string | null>(null)
    }
  })

  /**
   * Explorer needs a normal user token (ShellExecute / COM). If the launcher was
   * spawned by a restricted parent — a CI job, a sandbox, a scheduler task — every
   * "open folder" button silently does nothing or fails with ERROR_ACCESS_DENIED.
   * Try the three usual routes and return the real reason so the UI can show it.
   */
  const openFolderOrExplain = async (dir: string): Promise<string | null> => {
    try {
      await mkdir(dir, { recursive: true })
    } catch (error) {
      return `无法创建目录 ${dir}：${error instanceof Error ? error.message : String(error)}`
    }

    // A Low-integrity launcher cannot start explorer.exe (0xC0000142) nor talk to
    // the shell (UIPI), so it hands the request to the optional Medium-integrity
    // helper (tools/folder-helper.ps1) through a small queue file.
    const helperPing = join(getPaths().dataDir, 'tmp', 'helper-alive.txt')
    const helperQueue = join(getPaths().dataDir, 'tmp', 'open-folder.txt')
    try {
      const ping = await stat(helperPing)
      if (Date.now() - ping.mtimeMs < 6000) {
        await writeFile(helperQueue, dir, 'utf8')
        for (let i = 0; i < 20; i += 1) {
          await new Promise((resolve) => setTimeout(resolve, 100))
          if (!existsSync(helperQueue)) {
            log('system', `open folder ${dir}: handed to folder helper`)
            return null
          }
        }
      }
    } catch {
      /* helper not running */
    }

    // In-process ShellExecute next: it launches the shell without creating a child
    // process, so it still works when spawning explorer.exe is blocked (some AV and
    // AppCompat shims kill children with STATUS_DLL_INIT_FAILED / 0xC0000142).
    const shellError = await shell.openPath(dir)
    log('system', `open folder ${dir}: shell.openPath=${shellError === '' ? 'ok' : shellError}`)
    if (shellError === '') return null

    // `/e,` forces "open this folder in a new Explorer window". A bare path can be
    // swallowed by the already-running shell (DDE hand-off) and look like a dead
    // button, while explorer itself exits 0.
    const syncTry = spawnSync('explorer.exe', [`/e,${dir}`], { timeout: 8000, stdio: 'ignore' })
    log(
      'system',
      `open folder ${dir}: explorer /e exit=${String(syncTry.status)} signal=${String(syncTry.signal)} error=${syncTry.error ? String(syncTry.error) : 'none'}`
    )
    if (!syncTry.error && (syncTry.status === 0 || syncTry.status === 1 || syncTry.status === null)) return null

    const launched = await new Promise<boolean>((resolve) => {
      const child = spawn('explorer.exe', [`/e,${dir}`], { detached: true, stdio: 'ignore' })
      const timer = setTimeout(() => resolve(true), 1500)
      child.once('error', () => {
        clearTimeout(timer)
        resolve(false)
      })
      child.once('spawn', () => {
        clearTimeout(timer)
        resolve(true)
        child.unref()
      })
    })
    log('system', `open folder ${dir}: async retry launched=${String(launched)}`)
    if (launched) return null

    clipboard.writeText(dir)
    const reason = syncTry.error ? String(syncTry.error) : `explorer exit ${String(syncTry.status)}`
    return `打不开 ${dir}（${reason}）。路径已复制到剪贴板，可直接粘贴到资源管理器的地址栏。`
  }

  ipcMain.handle(CH.openFolder, async (_e, target: string) => {
    const paths = getPaths()
    const map: Record<string, string> = {
      root: paths.root,
      instances: paths.instancesDir,
      minecraft: paths.gameDir,
      shared: paths.gameDir,
      logs: paths.logsDir,
      instancesData: paths.instancesDir
    }
    const dir = map[target] ?? paths.root
    const opening = await openFolderOrExplain(dir)
    if (opening) return fail('INVALID_ARG', opening)
    return ok(dir)
  })

  // Custom title bar (frame: false) — the renderer's header draws these buttons.
  ipcMain.handle(CH.windowMinimize, () => {
    mainWindow?.minimize()
    return ok(true)
  })

  ipcMain.handle(CH.windowClose, () => {
    mainWindow?.close()
    return ok(true)
  })

  // Edge resizing for the frameless window (no WS_THICKFRAME, so Windows will
  // not do it for us). The renderer's edge strips report the pointer position
  // and this moves the frame, clamped to the window minimum size.
  type ResizeEdge = 'n' | 's' | 'e' | 'w' | 'ne' | 'nw' | 'se' | 'sw'
  const RESIZE_EDGES = new Set<string>(['n', 's', 'e', 'w', 'ne', 'nw', 'se', 'sw'])
  let resizeDrag:
  | {
      win: BrowserWindow
      edge: ResizeEdge
      bounds: Electron.Rectangle
      origin: Electron.Point
      minWidth: number
      minHeight: number
    }
  | null = null
// Deliberately not win.getMinimumSize(): on Windows Electron reports the
// *current* size there while the window is non-resizable, which pins the drag
// at the current size.
const MIN_WINDOW_SIZE = { width: 940, height: 620 }
let resizeTimer: NodeJS.Timeout | null = null

function stopResizeDrag(): void {
  if (resizeTimer) clearInterval(resizeTimer)
  resizeTimer = null
  resizeDrag = null
}

function stepResizeDrag(): void {
  const drag = resizeDrag
  if (!drag || drag.win.isDestroyed()) {
    stopResizeDrag()
    return
  }
  const cursor = screen.getCursorScreenPoint()
  const dx = cursor.x - drag.origin.x
  const dy = cursor.y - drag.origin.y
  const start = drag.bounds
  const next = { x: start.x, y: start.y, width: start.width, height: start.height }
  if (drag.edge.includes('e')) next.width = Math.max(drag.minWidth, start.width + dx)
  if (drag.edge.includes('s')) next.height = Math.max(drag.minHeight, start.height + dy)
  if (drag.edge.includes('w')) {
    next.width = Math.max(drag.minWidth, start.width - dx)
    next.x = start.x + (start.width - next.width)
  }
  if (drag.edge.includes('n')) {
    next.height = Math.max(drag.minHeight, start.height - dy)
    next.y = start.y + (start.height - next.height)
  }
  drag.win.setBounds({
    x: Math.round(next.x),
    y: Math.round(next.y),
    width: Math.round(next.width),
    height: Math.round(next.height)
  })
}

  // Custom window resizing.
  //
  // The window has no WS_THICKFRAME (that frame is what Windows paints the 1px
  // accent outline on), so the OS no longer offers edge resizing. Instead the
  // renderer's invisible edge handles ask us to start a drag, and *we* follow
  // the cursor here: screen.getCursorScreenPoint() and win.getBounds() both use
  // DIP, so the maths never mixes units (renderer screenX has been seen to
  // report physical pixels after a DPI change).
  ipcMain.handle(CH.windowResizeStart, (event, edge: unknown) => {
    const win = BrowserWindow.fromWebContents(event.sender) ?? mainWindow
    if (!win || typeof edge !== 'string' || !RESIZE_EDGES.has(edge)) {
      return fail('INVALID_ARG', '未知的缩放方向')
    }
    stopResizeDrag()
    const bounds = win.getBounds()
    const cursor = screen.getCursorScreenPoint()
    resizeDrag = {
      win,
      edge: edge as ResizeEdge,
      bounds,
      origin: cursor,
      minWidth: MIN_WINDOW_SIZE.width,
      minHeight: MIN_WINDOW_SIZE.height
    }
    resizeTimer = setInterval(stepResizeDrag, 16)
    return ok(true)
  })

  ipcMain.handle(CH.windowResizeEnd, () => {
    stopResizeDrag()
    return ok(true)
  })

}

/**
 * When the user picks "游戏启动后立即关闭", the launcher quits while the game must
 * survive: `window-all-closed` / `before-quit` call `stopGame()`, so that path has
 * to skip killing the child exactly once.
 */
let keepGameOnQuit = false

export function stopGame(): void {
  if (launchSession) launchSession.stoppedByUser = true
  if (keepGameOnQuit) {
    log('launch', '启动器关闭，游戏继续运行')
    keepGameOnQuit = false
    running = null
    return
  }
  running?.game.stop()
}



