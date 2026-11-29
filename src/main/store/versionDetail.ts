import { readdir, rename, stat } from 'node:fs/promises'
import { basename, join } from 'node:path'
import type {
  LoaderInfo,
  LoaderType,
  ModFileInfo,
  VersionDetailView,
  VersionSettingPatch,
  WindowPreference
} from '@shared/types'
import { getPaths, instanceGameDir } from '../paths'
import { exists } from '../util/fsx'
import { listLocalVersions } from '../core/localVersions'
import { autoMemoryMB, clampMemoryMB, countMods, systemMemoryMB } from '../core/memory'
import {
  DEFAULT_WINDOW_HEIGHT,
  DEFAULT_WINDOW_WIDTH,
  clampWindowSize,
  normalizeWindowMode
} from '../core/windowSize'
import { ensureInstance, readInstance, updateInstance } from './instances'
import { defaultMemoryMB, loadSettings } from './settings'

const LOADER_TYPES: LoaderType[] = ['vanilla', 'fabric', 'forge', 'neoforge', 'quilt']

function toLoaderInfo(loader: { type: string; version: string | null } | null): LoaderInfo {
  if (!loader) return { type: 'vanilla', version: null }
  const type = LOADER_TYPES.includes(loader.type as LoaderType) ? (loader.type as LoaderType) : 'vanilla'
  return { type, version: loader.version }
}

/** `sodium.jar.disabled` → `sodium`, `create.jar` → `create`. */
export function modDisplayName(file: string): string {
  return file.replace(/\.jar(\.disabled)?$/i, '')
}

/** True when a directory entry is a mod the launcher can toggle. */
export function isModFile(file: string): boolean {
  return /\.jar(\.disabled)?$/i.test(file)
}

/** Read `<gameDir>/mods`; returns [] when the folder does not exist yet. */
export async function listMods(gameDir: string): Promise<ModFileInfo[]> {
  const dir = join(gameDir, 'mods')
  let names: string[] = []
  try {
    names = await readdir(dir)
  } catch {
    return []
  }
  const mods: ModFileInfo[] = []
  for (const file of names) {
    if (!isModFile(file)) continue
    let size = 0
    try {
      size = (await stat(join(dir, file))).size
    } catch {
      continue
    }
    mods.push({ file, name: modDisplayName(file), size, enabled: !/\.disabled$/i.test(file) })
  }
  // Enabled first, then alphabetically: the list mirrors what the game loads.
  return mods.sort((a, b) => (a.enabled === b.enabled ? a.name.localeCompare(b.name) : a.enabled ? -1 : 1))
}

export function versionDirOf(id: string): string {
  return join(getPaths().versionsDir, id)
}

/**
 * Heap size the *global* settings would hand to a version right now.
 *
 * In `auto` mode this depends on the free physical memory and on how many mods
 * the version actually has installed, so it is recomputed on every read instead
 * of being stored.
 */
export async function globalMemoryMBFor(modable: boolean, gameDir: string): Promise<number> {
  const settings = await loadSettings()
  if (settings.memoryMode === 'custom') return clampMemoryMB(settings.memoryMB)
  const modCount = await countMods(gameDir)
  const { availableMB } = systemMemoryMB()
  return autoMemoryMB({ availableMB, modCount, modable })
}

/**
 * Per-version settings, PCL-style: memory / Java / extra JVM args live next to
 * the version files (`versions/<id>/CMC/instance.json`), so exporting a version
 * folder carries its settings along.
 */
export async function readVersionDetail(id: string): Promise<VersionDetailView | null> {
  const local = (await listLocalVersions()).find((version) => version.id === id)
  if (!local) return null

  const meta = await readInstance(id)
  const loader = toLoaderInfo(local.loader)
  const isolation = meta?.isolation ?? loader.type !== 'vanilla'
  const gameDir = instanceGameDir({ id, isolation })
  const mods = await listMods(gameDir)
  const modable = loader.type !== 'vanilla'
  const globalMemoryMB = await globalMemoryMBFor(modable, gameDir)
  // `null` in the metadata means "follow the global memory setting".
  const override = typeof meta?.memoryMB === 'number' ? clampMemoryMB(meta.memoryMB) : null
  const globalWindow = await globalWindowPreference()
  const windowOverride = meta?.window ? normalizeWindowPreference(meta.window) : null

  return {
    id,
    name: meta?.name?.trim() || local.name || id,
    description: meta?.description ?? '',
    mcVersion: local.mcVersion,
    loader,
    installed: local.installed,
    requiredJavaMajor: local.requiredJavaMajor,
    memoryMB: override ?? globalMemoryMB,
    memoryFollowsGlobal: override === null,
    globalMemoryMB,
    javaPath: meta?.javaPath ?? null,
    jvmArgs: meta?.jvmArgs ?? [],
    isolation,
    window: windowOverride ?? globalWindow,
    windowFollowsGlobal: windowOverride === null,
    globalWindow,
    icon: meta?.icon && exists(meta.icon) ? meta.icon : null,
    versionDir: versionDirOf(id),
    gameDir,
    mods
  }
}

/** The window preference from the global settings, in per-version shape. */
export async function globalWindowPreference(): Promise<WindowPreference> {
  const settings = await loadSettings()
  return {
    mode: normalizeWindowMode(settings.windowMode),
    width: clampWindowSize(settings.windowWidth, DEFAULT_WINDOW_WIDTH),
    height: clampWindowSize(settings.windowHeight, DEFAULT_WINDOW_HEIGHT)
  }
}

/** Accept anything shaped like a window preference and return a clean copy. */
export function normalizeWindowPreference(raw: Partial<WindowPreference> | null | undefined): WindowPreference {
  return {
    mode: normalizeWindowMode(raw?.mode),
    width: clampWindowSize(raw?.width, DEFAULT_WINDOW_WIDTH),
    height: clampWindowSize(raw?.height, DEFAULT_WINDOW_HEIGHT)
  }
}

/** Clamp a memory value to something a JVM actually accepts on desktop machines. */
export function normalizeMemoryMB(value: number): number {
  if (!Number.isFinite(value)) return defaultMemoryMB()
  return clampMemoryMB(value)
}

/** Split a free-form JVM argument string (`-Xmx2G -Dfoo=bar`) into an array. */
export function parseJvmArgs(text: string): string[] {
  return text
    .split(/\s+/)
    .map((part) => part.trim())
    .filter(Boolean)
}

/** Apply a settings patch; creates the instance metadata on first edit. */
export async function updateVersionSettings(
  id: string,
  patch: VersionSettingPatch
): Promise<VersionDetailView | null> {
  const local = (await listLocalVersions()).find((version) => version.id === id)
  if (!local) return null

  const loader = toLoaderInfo(local.loader)
  await ensureInstance({
    versionId: id,
    name: local.name,
    mcVersion: local.mcVersion,
    loader,
    isolation: loader.type !== 'vanilla'
  })

  const update: Record<string, unknown> = {}
  if (typeof patch.name === 'string') {
    const name = patch.name.trim().slice(0, 64)
    if (name) update['name'] = name
  }
  if (typeof patch.description === 'string') update['description'] = patch.description.trim().slice(0, 200)
  if (patch.memoryMB === null) update['memoryMB'] = null
  else if (typeof patch.memoryMB === 'number') update['memoryMB'] = clampMemoryMB(patch.memoryMB)
  if (patch.javaPath === null || typeof patch.javaPath === 'string') {
    update['javaPath'] = patch.javaPath ? patch.javaPath.trim() || null : null
  }
  if (Array.isArray(patch.jvmArgs)) {
    update['jvmArgs'] = patch.jvmArgs.map((arg) => arg.trim()).filter(Boolean).slice(0, 64)
  }
  if (typeof patch.isolation === 'boolean') update['isolation'] = patch.isolation
  if (patch.window === null) update['window'] = null
  else if (patch.window) update['window'] = normalizeWindowPreference(patch.window)
  if (patch.icon === null) update['icon'] = null
  else if (typeof patch.icon === 'string' && patch.icon.trim()) update['icon'] = patch.icon.trim()

  if (Object.keys(update).length > 0) await updateInstance(id, update)
  return readVersionDetail(id)
}

/**
 * Enable / disable one mod by renaming it, which is what the game itself reads
 * (`.jar` loads, `.jar.disabled` does not). Returns the new file state or null
 * when the file is missing or the target name is already taken.
 */
export async function toggleMod(id: string, file: string, enabled: boolean): Promise<ModFileInfo | null> {
  const detail = await readVersionDetail(id)
  if (!detail) return null
  const modsDir = join(detail.gameDir, 'mods')
  const target = join(modsDir, basename(file))
  if (!exists(target)) return null
  const nextName = enabled ? basename(file).replace(/\.disabled$/i, '') : `${basename(file).replace(/\.disabled$/i, '')}.disabled`
  if (nextName === basename(file)) return (await listMods(detail.gameDir)).find((m) => m.file === file) ?? null
  const nextPath = join(modsDir, nextName)
  if (exists(nextPath)) return null
  await rename(target, nextPath)
  return (await listMods(detail.gameDir)).find((m) => m.file === nextName) ?? null
}
