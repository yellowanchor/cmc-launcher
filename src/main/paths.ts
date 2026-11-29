import { join, dirname, isAbsolute } from 'node:path'
import { existsSync, mkdirSync, readdirSync, renameSync, statSync } from 'node:fs'
import { electronApp } from './electron'

export interface Paths {
  /** Launcher root: the folder the launcher lives in (portable, PCL-style). */
  root: string
  /** Launcher-private data: sits next to `.minecraft`, like PCL's own folder. */
  dataDir: string
  /** The `.minecraft` folder: every version, library, asset and world lives here. */
  gameDir: string
  minecraftDir: string
  settingsFile: string
  /** Accounts (offline / Microsoft / skin-site) persisted as JSON. */
  accountsFile: string
  /** Custom launcher backgrounds picked by the user. */
  backgroundDir: string
  /** Legacy per-instance metadata; new instances live inside their version folder. */
  instancesDir: string
  assetsDir: string
  objectsDir: string
  librariesDir: string
  versionsDir: string
  jdkDir: string
  logsDir: string
  /** Cache for catalogue JSON (CurseForge responses etc.). */
  cacheDir: string
}

interface ElectronAppLike {
  isPackaged: boolean
  getAppPath(): string
  getPath(name: 'exe' | 'userData'): string
}

let cached: Paths | null = null

/**
 * Root resolution order (the launcher is portable by design):
 *  1. `CMC_DATA_DIR` environment variable (absolute paths only)
 *  2. packaged build   -> the folder containing the executable
 *  3. Electron dev     -> the repository root
 *  4. plain Node       -> current working directory
 *
 * Everything the game needs is created on first run under `<root>/.minecraft`,
 * so the resulting tree matches what PCL / the official launcher produce and can
 * be copied around as one folder.
 */
export function resolveDataRoot(): string {
  if (cached) return cached.root

  const app = electronApp()
  const envDir = process.env['CMC_DATA_DIR']
  let root: string
  if (envDir && isAbsolute(envDir)) {
    root = envDir
  } else if (app?.isPackaged) {
    root = dirname(app.getPath('exe'))
  } else if (app) {
    root = app.getAppPath()
  } else {
    root = process.cwd()
  }

  cached = buildPaths(root)
  migrateLegacyLayout(root)
  return cached.root
}

function buildPaths(root: string): Paths {
  const dataDir = join(root, 'CMC')
  const gameDir = join(root, '.minecraft')
  return {
    root,
    dataDir,
    gameDir,
    minecraftDir: gameDir,
    settingsFile: join(dataDir, 'settings.json'),
    accountsFile: join(dataDir, 'accounts.json'),
    backgroundDir: join(dataDir, 'background'),
    instancesDir: join(dataDir, 'instances'),
    assetsDir: join(gameDir, 'assets'),
    objectsDir: join(gameDir, 'assets', 'objects'),
    librariesDir: join(gameDir, 'libraries'),
    versionsDir: join(gameDir, 'versions'),
    jdkDir: join(gameDir, 'jdk'),
    logsDir: join(dataDir, 'logs'),
    cacheDir: join(dataDir, 'cache')
  }
}

/** Folders the vanilla launcher / PCL would also create, so mods behave. */
const GAME_SUBDIRS = [
  'mods',
  'resourcepacks',
  'shaderpacks',
  'saves',
  'config',
  'defaultconfigs',
  'logs',
  'crash-reports',
  'screenshots'
]

export function getPaths(): Paths {
  resolveDataRoot()
  const p = cached as Paths
  for (const dir of [
    p.root,
    p.dataDir,
    p.gameDir,
    p.backgroundDir,
    p.instancesDir,
    p.assetsDir,
    p.objectsDir,
    p.librariesDir,
    p.versionsDir,
    p.jdkDir,
    p.logsDir,
    p.cacheDir,
    join(p.dataDir, 'tmp', 'proc')
  ]) {
    mkdirSync(dir, { recursive: true })
  }
  for (const name of GAME_SUBDIRS) mkdirSync(join(p.gameDir, name), { recursive: true })
  return p
}

/** Metadata folder for one instance (settings live here; worlds do not). */
export function instanceDir(id: string): string {
  const dir = join(getPaths().instancesDir, id)
  mkdirSync(dir, { recursive: true })
  return dir
}

export function instanceFiles(id: string) {
  const dir = instanceDir(id)
  return {
    dir,
    meta: join(dir, 'instance.json')
  }
}

/**
 * Per-version settings folder, mirroring PCL's `versions/<id>/PCL/`.
 * Created lazily: only versions the player actually launches get one.
 */
export function versionMetaDir(versionId: string): string {
  const dir = join(getPaths().versionsDir, versionId, 'CMC')
  mkdirSync(dir, { recursive: true })
  return dir
}

export function versionMetaFile(versionId: string): string {
  return join(versionMetaDir(versionId), 'instance.json')
}

/**
 * Where a launch writes worlds / config / mods.
 *
 * Non-isolated instances share `<root>/.minecraft` exactly like the official
 * launcher; isolated ones keep their files in `versions/<id>` next to the jar,
 * which is also what PCL does for modpacks.
 */
export function instanceGameDir(instance: { isolation: boolean; id: string; gameDir?: string | null }): string {
  const paths = getPaths()
  if (instance.gameDir) {
    mkdirSync(instance.gameDir, { recursive: true })
    return instance.gameDir
  }
  if (!instance.isolation) return paths.gameDir
  const dir = join(paths.versionsDir, instance.id)
  mkdirSync(dir, { recursive: true })
  return dir
}

/**
 * Move a pre-0.2 layout (`<root>/devdata/shared/...`) into the PCL-style tree.
 * Only runs when the old folder exists and the new one does not, so it is safe
 * to call on every start.
 */
function migrateLegacyLayout(root: string): void {
  const legacy = join(root, 'devdata')
  const legacyShared = join(legacy, 'shared')
  if (!existsSync(legacyShared)) return

  const gameDir = join(root, '.minecraft')
  const dataDir = join(root, 'CMC')
  mkdirSync(gameDir, { recursive: true })
  mkdirSync(dataDir, { recursive: true })

  for (const name of ['versions', 'libraries', 'assets', 'jdk']) {
    const from = join(legacyShared, name)
    const to = join(gameDir, name)
    if (existsSync(from) && !existsSync(to)) moveDir(from, to)
  }

  for (const name of ['instances', 'logs']) {
    const from = join(legacy, name)
    const to = join(dataDir, name)
    if (existsSync(from) && !existsSync(to)) moveDir(from, to)
  }

  for (const name of ['settings.json', 'accounts.bin', 'accounts.json', 'java-scan.json']) {
    const from = join(legacy, name)
    const filename = name === 'accounts.bin' ? 'accounts.json' : name
    const to = join(dataDir, filename)
    if (existsSync(from) && !existsSync(to)) {
      try {
        renameSync(from, to)
      } catch {
        /* best effort */
      }
    }
  }

  // Worlds that used to live in the per-instance folders land in `.minecraft`.
  const instances = join(dataDir, 'instances')
  if (existsSync(instances)) {
    for (const entry of safeReaddir(instances)) {
      const dir = join(instances, entry)
      if (!safeIsDir(dir)) continue
      for (const name of ['saves', 'config', 'mods', 'resourcepacks', 'shaderpacks', 'logs']) {
        const from = join(dir, name)
        if (!existsSync(from)) continue
        const to = join(gameDir, name)
        mkdirSync(to, { recursive: true })
        for (const child of safeReaddir(from)) {
          const target = join(to, child)
          if (existsSync(target)) continue
          try {
            renameSync(join(from, child), target)
          } catch {
            /* best effort */
          }
        }
      }
      const options = join(dir, 'options.txt')
      if (existsSync(options) && !existsSync(join(gameDir, 'options.txt'))) {
        try {
          renameSync(options, join(gameDir, 'options.txt'))
        } catch {
          /* best effort */
        }
      }
    }
  }
}

function moveDir(from: string, to: string): void {
  try {
    renameSync(from, to)
  } catch {
    /* rename can fail across devices; leaving the old folder is not fatal */
  }
}

function safeReaddir(dir: string): string[] {
  try {
    return readdirSync(dir)
  } catch {
    return []
  }
}

function safeIsDir(dir: string): boolean {
  try {
    return statSync(dir).isDirectory()
  } catch {
    return false
  }
}
