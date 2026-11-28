import { ipcMain, shell, app } from 'electron'
import { join } from 'node:path'
import {
  CH,
  fail,
  ok,
  type ApiResult,
  type Instance,
  type JavaCandidate,
  type Progress,
  type LocalVersionInfo,
  type LoaderVersionInfo,
  type Settings,
  type VersionSummary,
  type LoaderType
} from '@shared/types'
import { getPaths, instanceGameDir } from './paths'
import { loadSettings, saveSettings } from './store/settings'
import { createInstance, deleteInstance, listInstances, readInstance, updateInstance } from './store/instances'
import { fetchManifest } from './core/version'
import { ensureJava, scanJava } from './core/java'
import { buildLaunchPlan, spawnGame, type LaunchAccount, type RunningGame } from './core/launch'
import { resolveVersion } from './core/version'
import { ensureNativesExtracted, installVanilla } from './core/install'
import { listLocalVersions } from './core/localVersions'
import { listLoaderVersions } from './core/loader'
import { currentContext } from './core/rules'
import { offlineAccount } from './auth/offline'
import { log } from './util/log'

let mainWindow: Electron.BrowserWindow | null = null
let running: { game: RunningGame; instanceId: string } | null = null
let launchController: AbortController | null = null

export function setMainWindow(win: Electron.BrowserWindow): void {
  mainWindow = win
}

function emitProgress(progress: Progress): void {
  mainWindow?.webContents.send(CH.eventProgress, progress)
}

function emitLaunch(state: unknown): void {
  mainWindow?.webContents.send(CH.eventLaunch, state)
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

  const instance: Instance | null = input.instanceId ? await readInstance(input.instanceId) : null
  // PCL-style: every instance shares <root>/.minecraft unless it opts into
  // version isolation, in which case its files live under versions/<name>.
  const gameDir = instance ? instanceGameDir(instance) : getPaths().gameDir
  const versionId = input.versionId || instance?.mcVersion || ''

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
  const plan = buildLaunchPlan({
    instanceId: instance?.id ?? 'default',
    versionId,
    json,
    account,
    gameDir,
    javaPath,
    javaMajor: requiredMajor,
    memoryMB: input.memoryMB ?? instance?.memoryMB ?? settings.memoryMB,
    jvmArgs: [...(settings.jvmArgs ?? []), ...(instance?.jvmArgs ?? [])],
    ctx: currentContext(),
    extraGameArgs: ['--width', '1280', '--height', '720']
  })

  const game = spawnGame(plan, {
    onLog: (stream, text) => log(stream === 'system' ? 'stdout' : stream, text),
    onExit: (code, error) => {
      running = null
      if (error) {
        emitLaunch({ status: 'crashed', instanceId: instance?.id, exitMessage: error.message })
        log('system', `启动失败: ${error.message}`)
        return
      }
      emitLaunch({
        status: code === 0 ? 'exited' : 'crashed',
        instanceId: instance?.id,
        code,
        exitMessage: code === 0 ? undefined : `游戏异常退出 (code ${code})`
      })
    }
  })

  running = { game, instanceId: instance?.id ?? 'default' }
  if (instance) await updateInstance(instance.id, { lastPlayed: new Date().toISOString() })
  emitLaunch({ status: 'running', instanceId: instance?.id, pid: game.child.pid })
  return ok({ pid: game.child.pid ?? null })
}

export function registerIpc(): void {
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
  ipcMain.handle(CH.settingsSet, async (_e, next: Settings) => ok(await saveSettings(next)))

  ipcMain.handle(CH.instanceList, async () => ok(await listInstances()))
  ipcMain.handle(CH.instanceCreate, async (_e, input: Parameters<typeof createInstance>[0]) =>
    ok(await createInstance(input))
  )
  ipcMain.handle(CH.instanceUpdate, async (_e, id: string, patch: Partial<Instance>) =>
    ok(await updateInstance(id, patch))
  )
  ipcMain.handle(CH.instanceDelete, async (_e, id: string) => ok(await deleteInstance(id)))

  ipcMain.handle(CH.versionList, async (_e, includeSnapshots = false) => {
    const manifest = await fetchManifest('official-first')
    const list: VersionSummary[] = manifest.versions
      .filter((v) => includeSnapshots || v.type === 'release')
      .map((v) => ({ id: v.id, type: v.type, releaseTime: v.releaseTime }))
    return ok(list)
  })

  ipcMain.handle(CH.versionLocal, async () => ok<LocalVersionInfo[]>(await listLocalVersions()))

  ipcMain.handle(CH.loaderList, async (_e, type: LoaderType, mcVersion: string) => {
    try {
      return ok<LoaderVersionInfo[]>(await listLoaderVersions(type, mcVersion))
    } catch (error) {
      return fail('NETWORK', String(error))
    }
  })

  ipcMain.handle(CH.installVanilla, async (_e, versionId: string) => {
    try {
      launchController?.abort()
      launchController = new AbortController()
      const result = await installVanilla(versionId, {
        onProgress: emitProgress,
        signal: launchController.signal
      })
      return ok(result)
    } catch (error) {
      emitProgress({
        phase: 'error',
        done: 0,
        total: 0,
        bytesDone: 0,
        bytesTotal: 0,
        current: versionId,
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
    await shell.openPath(dir)
    return ok(dir)
  })
}

export function stopGame(): void {
  running?.game.stop()
}



