import { copyFile, mkdir, readdir, rm, stat, writeFile } from 'node:fs/promises'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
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
  mcVersion: string
  loader: { type: string; version: string | null }
}

export interface ModpackExportResult {
  path: string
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
  const scratch = join(getPaths().dataDir, 'tmp', 'modpack')
  await rm(scratch, { recursive: true, force: true })
  await mkdir(join(scratch, 'overrides'), { recursive: true })

  const jars = existsSync(modsDir)
    ? (await readdir(modsDir)).filter((file) => file.toLowerCase().endsWith('.jar'))
    : []

  const hashes = new Map<string, string>() // file name -> sha1
  for (const file of jars) hashes.set(file, await sha1File(join(modsDir, file)))

  let lookup: Record<string, ModrinthVersion> = {}
  try {
    lookup = await lookupModrinth([...hashes.values()])
  } catch {
    // Offline or rate-limited: still produce a valid pack, just fully bundled.
    lookup = {}
  }

  const files: unknown[] = []
  let resolved = 0
  let bundled = 0
  let skipped = 0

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
    const targetDir = join(scratch, 'overrides', 'mods')
    await mkdir(targetDir, { recursive: true })
    await copyFile(jar, join(targetDir, file))
    bundled += 1
  }

  // Disabled mods (`*.jar.disabled`) are user choices, not part of the pack.
  if (existsSync(modsDir)) {
    skipped = (await readdir(modsDir)).filter((file) => file.toLowerCase().endsWith('.jar.disabled')).length
  }

  const index = {
    formatVersion: 1,
    game: 'minecraft',
    versionId: mcVersion,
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
  await writeFile(join(scratch, 'modrinth.index.json'), `${JSON.stringify(index, null, 2)}\n`, 'utf8')

  // Instance-level settings and configs travel in overrides.
  await copyTree(join(gameDir, 'config'), join(scratch, 'overrides', 'config'))
  for (const extra of ['options.txt', 'servers.dat']) {
    const source = join(gameDir, extra)
    if (existsSync(source)) await copyFile(source, join(scratch, 'overrides', extra))
  }
  const thumb = join(getPaths().versionsDir, name, 'icon.png')
  if (existsSync(thumb)) await copyFile(thumb, join(scratch, 'icon.png'))

  await rm(outPath, { force: true })
  await createArchive(outPath, {
    cwd: scratch,
    entries: (await readdir(scratch)).sort()
  })

  return { path: outPath, resolved, bundled, skipped }
}

/** Small helper for the UI: read a version's mod count without loading detail. */
export async function countJars(modsDir: string): Promise<number> {
  if (!existsSync(modsDir)) return 0
  const entries = await readdir(modsDir)
  return entries.filter((file) => file.toLowerCase().endsWith('.jar')).length
}
