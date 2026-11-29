import { copyFile, mkdir, readdir, rm, stat, writeFile } from 'node:fs/promises'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { DEFAULT_EXPORT_SELECTION, type ExportFormat, type ExportSelection } from '@shared/types'
import { createArchive } from './archive'
import { sha1File } from '../util/fsx'
import { getPaths } from '../paths'

/**
 * PCL-style "export modpack" but in the Modrinth `.mrpack` dialect.
 *
 * Every jar under `mods/` gets its SHA-1 looked up on Modrinth: known mods stay
 * as download entries (the pack stays tiny), unknown ones are copied into
 * `overrides/` so the archive still reproduces the exact instance. Config and
 * `options.txt` always land in overrides.
 */
export interface ModpackExportOptions {
  modsDir: string
  gameDir: string
  outPath: string
  name: string
  /** 整合包版本号（mrpack 的 `versionId`），与 Minecraft 版本无关。 */
  packVersion?: string
  mcVersion: string
  loader: { type: string; version: string | null }
  /** Absolute icon path; omitted → `<gameDir>/icon.png`. */
  iconPath?: string | null
  /** 输出格式：普通 zip（默认，解压即用）或 Modrinth .mrpack. */
  format?: ExportFormat
  selection?: Partial<ExportSelection>
}

export interface ModpackExportResult {
  path: string
  /** Pack version written into the index. */
  versionId: string
  /** Mods taken from Modrinth as download links. */
  resolved: number
  /** Mods bundled into overrides because Modrinth did not know the hash. */
  bundled: number
  /** Mods skipped because they are disabled. */
  skipped: number
}

interface ModrinthFile {
  url: string
  filename: string
  hashes: { sha1?: string; sha512?: string }
  size?: number
}

interface ModrinthVersion {
  project_id: string
  version_number: string
  files: ModrinthFile[]
}

const MODRINTH_BATCH = 'https://api.modrinth.com/v2/version_files'

async function lookupModrinth(hashes: string[]): Promise<Record<string, ModrinthVersion>> {
  if (hashes.length === 0) return {}
  const response = await fetch(MODRINTH_BATCH, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'User-Agent': 'CMC-Launcher/0.1 (modpack export)' },
    body: JSON.stringify({ hashes, algorithm: 'sha1' }),
    signal: AbortSignal.timeout(12_000)
  })
  if (!response.ok) throw new Error(`Modrinth API 返回 ${response.status}`)
  return (await response.json()) as Record<string, ModrinthVersion>
}

/** Copy a directory tree (used for `config/`). */
async function copyTree(from: string, to: string): Promise<void> {
  if (!existsSync(from)) return
  await mkdir(to, { recursive: true })
  for (const entry of await readdir(from, { withFileTypes: true })) {
    const source = join(from, entry.name)
    const target = join(to, entry.name)
    if (entry.isDirectory()) await copyTree(source, target)
    else if (entry.isFile()) await copyFile(source, target)
  }
}

export async function exportModpack(options: ModpackExportOptions): Promise<ModpackExportResult> {
  const { modsDir, gameDir, outPath, name, mcVersion, loader } = options
  const selection: ExportSelection = { ...DEFAULT_EXPORT_SELECTION, ...options.selection }
  const format: ExportFormat = options.format ?? 'zip'
  const packVersion = (options.packVersion ?? '').trim() || '1.0.0'
  const scratch = join(getPaths().dataDir, 'tmp', 'modpack')
  await rm(scratch, { recursive: true, force: true })
  // A plain zip unpacks straight into .minecraft, so its folders sit at the
  // archive root; a .mrpack keeps everything mod-related under overrides/.
  const root = format === 'mrpack' ? join(scratch, 'overrides') : scratch
  await mkdir(root, { recursive: true })

  const jars = selection.mods && existsSync(modsDir)
    ? (await readdir(modsDir)).filter((file) => file.toLowerCase().endsWith('.jar'))
    : []

  const files: unknown[] = []
  let resolved = 0
  let bundled = 0

  if (format === 'zip') {
    if (selection.mods) {
      for (const file of jars) {
        await mkdir(join(root, 'mods'), { recursive: true })
        await copyFile(join(modsDir, file), join(root, 'mods', file))
      }
    }
  } else if (selection.bundleAll) {
    // PCL's 「打包资源文件，以免导入时下载」: ship every jar, skip the API entirely.
    for (const file of jars) {
      const targetDir = join(root, 'mods')
      await mkdir(targetDir, { recursive: true })
      await copyFile(join(modsDir, file), join(targetDir, file))
      bundled += 1
    }
  } else {
    const hashes = new Map<string, string>() // file name -> sha1
    for (const file of jars) hashes.set(file, await sha1File(join(modsDir, file)))

    let lookup: Record<string, ModrinthVersion> = {}
    try {
      lookup = await lookupModrinth([...hashes.values()])
    } catch {
      // Offline or rate-limited: still produce a valid pack, just fully bundled.
      lookup = {}
    }

    for (const file of jars) {
      const jar = join(modsDir, file)
      const sha1 = hashes.get(file) ?? ''
      const version = lookup[sha1]
      const primary = version?.files.find((item) => item.filename.toLowerCase().endsWith('.jar')) ?? version?.files[0]
      if (primary?.url) {
        files.push({
          path: `mods/${file}`,
          hashes: { sha1, ...(primary.hashes.sha512 ? { sha512: primary.hashes.sha512 } : {}) },
          downloads: [primary.url],
          fileSize: primary.size ?? (await stat(jar)).size
        })
        resolved += 1
        continue
      }
      // 「仅从 Modrinth 下载资源文件」: unknown jars cannot be fetched there, so skip them.
      if (selection.onlyModrinth) continue
      const targetDir = join(root, 'mods')
      await mkdir(targetDir, { recursive: true })
      await copyFile(jar, join(targetDir, file))
      bundled += 1
    }
  }

  // Disabled mods (`*.jar.disabled`) are user choices, not part of the pack.
  const skipped = existsSync(modsDir)
    ? (await readdir(modsDir)).filter((file) => file.toLowerCase().endsWith('.jar.disabled')).length
    : 0

  const index = {
    formatVersion: 1,
    game: 'minecraft',
    versionId: packVersion,
    name,
    summary: `${name} · 由 CMC 启动器导出`,
    files,
    dependencies: {
      minecraft: mcVersion,
      ...(loader.type === 'forge' && loader.version ? { forge: loader.version } : {}),
      ...(loader.type === 'fabric' && loader.version ? { 'fabric-loader': loader.version } : {}),
      ...(loader.type === 'neoforge' && loader.version ? { neoforge: loader.version } : {}),
      ...(loader.type === 'quilt' && loader.version ? { quilt: loader.version } : {})
    }
  }
  if (format === 'mrpack') {
    await writeFile(join(scratch, 'modrinth.index.json'), `${JSON.stringify(index, null, 2)}\n`, 'utf8')
  }

  // Game settings / worlds / packs travel in overrides, exactly where the pack
  // importer (and Prism) look for them.
  const copyIf = async (enabled: boolean, ...names: string[]): Promise<void> => {
    if (!enabled) return
    for (const name_ of names) {
      const source = join(gameDir, name_)
      if (!existsSync(source)) continue
      const info = await stat(source)
      if (info.isDirectory()) await copyTree(source, join(root, name_))
      else await copyFile(source, join(root, name_))
    }
  }
  // Whole-folder switches copy a folder entry; the picker switches copy only the
  // selected entries so users can keep a big pack out of the archive.
  const copyPicked = async (enabled: boolean, folder: string, picks: string[]): Promise<void> => {
    if (!enabled) return
    const base = join(gameDir, folder)
    if (!existsSync(base)) return
    if (picks.length === 0) {
      await copyTree(base, join(root, folder))
      return
    }
    const wanted = new Set(picks)
    for (const entry of await readdir(base, { withFileTypes: true })) {
      if (!wanted.has(entry.name)) continue
      const source = join(base, entry.name)
      const target = join(root, folder, entry.name)
      if (entry.isDirectory()) await copyTree(source, target)
      else if (entry.isFile()) {
        await mkdir(join(target, '..'), { recursive: true })
        await copyFile(source, target)
      }
    }
  }
  await copyIf(selection.modData, 'kubejs', 'scripts', 'defaultconfigs')
  await copyIf(selection.config, 'config')
  await copyIf(selection.tacz, 'tacz')
  await copyIf(selection.maps, 'XaeroWorldMap', 'XaeroWaypoints', 'journeymap', 'xaero')
  await copyIf(selection.jei, join('config', 'jei'))
  await copyIf(selection.patchouli, 'patchouli_data.json')
  await copyIf(selection.options, 'options.txt')
  await copyIf(selection.servers, 'servers.dat')
  await copyPicked(selection.resourcepacks, 'resourcepacks', selection.resourcepackPicks ?? [])
  await copyPicked(selection.shaderpacks, 'shaderpacks', selection.shaderpackPicks ?? [])
  await copyIf(selection.screenshots, 'screenshots')
  await copyIf(selection.structures, 'schematics')
  await copyIf(selection.saves, 'saves')

  if (selection.icon) {
    const icon = options.iconPath ?? join(gameDir, 'icon.png')
    if (existsSync(icon)) await copyFile(icon, join(root, 'icon.png'))
  }

  await rm(outPath, { force: true })
  await createArchive(outPath, {
    cwd: scratch,
    entries: (await readdir(scratch)).sort()
  })

  return { path: outPath, versionId: packVersion, resolved, bundled, skipped }
}

/** Small helper for the UI: read a version's mod count without loading detail. */
export async function countJars(modsDir: string): Promise<number> {
  if (!existsSync(modsDir)) return 0
  const entries = await readdir(modsDir)
  return entries.filter((file) => file.toLowerCase().endsWith('.jar')).length
}
