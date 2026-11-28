import { join, dirname, isAbsolute } from 'node:path'
import { existsSync, mkdirSync } from 'node:fs'
import { electronApp } from './electron'

export interface Paths {
  root: string
  settingsFile: string
  accountsFile: string
  instancesDir: string
  sharedDir: string
  assetsDir: string
  objectsDir: string
  librariesDir: string
  versionsDir: string
  jdkDir: string
  logsDir: string
}

interface ElectronAppLike {
  isPackaged: boolean
  getAppPath(): string
  getPath(name: 'exe' | 'userData'): string
}

let cached: Paths | null = null

/**
 * Data root resolution order:
 *  1. CMC_DATA_DIR environment variable (absolute paths only)
 *  2. Electron dev build   -> <project>/devdata
 *  3. portable flag file   -> <exe dir>/CMCData
 *  4. installed default    -> %APPDATA%/CMC (electron userData)
 *  5. plain Node fallback  -> <cwd>/devdata
 */
export function resolveDataRoot(): string {
  if (cached) return cached.root

  const app = electronApp()
  const envDir = process.env['CMC_DATA_DIR']
  let root: string
  if (envDir && isAbsolute(envDir)) {
    root = envDir
  } else if (app && !app.isPackaged) {
    root = join(app.getAppPath(), 'devdata')
  } else if (app) {
    const exeDir = dirname(app.getPath('exe'))
    root = existsSync(join(exeDir, 'portable.flag')) ? join(exeDir, 'CMCData') : app.getPath('userData')
  } else {
    root = join(process.cwd(), 'devdata')
  }

  const shared = join(root, 'shared')
  cached = {
    root,
    settingsFile: join(root, 'settings.json'),
    accountsFile: join(root, 'accounts.bin'),
    instancesDir: join(root, 'instances'),
    sharedDir: shared,
    assetsDir: join(shared, 'assets'),
    objectsDir: join(shared, 'assets', 'objects'),
    librariesDir: join(shared, 'libraries'),
    versionsDir: join(shared, 'versions'),
    jdkDir: join(shared, 'jdk'),
    logsDir: join(root, 'logs')
  }
  return cached.root
}

export function getPaths(): Paths {
  resolveDataRoot()
  const p = cached as Paths
  for (const dir of [
    p.root,
    p.instancesDir,
    p.sharedDir,
    p.assetsDir,
    p.objectsDir,
    p.librariesDir,
    p.versionsDir,
    p.jdkDir,
    p.logsDir
  ]) {
    mkdirSync(dir, { recursive: true })
  }
  return p
}

export function instanceDir(id: string): string {
  const dir = join(getPaths().instancesDir, id)
  mkdirSync(dir, { recursive: true })
  return dir
}

export function instanceFiles(id: string) {
  const dir = instanceDir(id)
  return {
    dir,
    meta: join(dir, 'instance.json'),
    gameDir: dir,
    natives: join(dir, 'natives'),
    mods: join(dir, 'mods'),
    logs: join(dir, 'logs')
  }
}
