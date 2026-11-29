import AdmZip from 'adm-zip'
import { copyFileSync, mkdirSync, readdirSync, writeFileSync } from 'node:fs'
import * as fsp from 'node:fs/promises'
import { basename, dirname, join } from 'node:path'
import type { LoaderType, ModpackFormat, ModpackInfo, Progress } from '@shared/types'
import { defaultVersionName } from '@shared/loaders'
import { ensureDir, exists, writeJson } from '../util/fsx'
import { log } from '../util/log'
import { downloadMany, type DownloadTask } from '../net/download'
import { getPaths, instanceGameDir, versionMetaDir } from '../paths'
import { ensureInstance, readInstance } from '../store/instances'
import { installLoader, installVanilla } from './install'

/**
 * Modpack import.
 *
 * Recognised containers (all are plain ZIP files, only the metadata differs):
 *
 * | format      | marker file            | MC / loader from                       |
 * | ----------- | ---------------------- | -------------------------------------- |
 * | `modrinth`  | `modrinth.index.json`  | `dependencies` (`minecraft` + loader)  |
 * | `curseforge`| `manifest.json`        | `minecraft.version` / `modLoaders[0]`  |
 * | `multimc`   | `mmc-pack.json`        | `components` list                      |
 * | `hmcl`      | `modpack.json`         | `versions/<id>/<id>.json` in the pack   |
 * | `generic`   | –                      | same as HMCL, or unknown               |
 */


export interface ModpackFile {
  /** Path inside the game directory, e.g. `mods/sodium.jar`. */
  path: string
  urls: string[]
  sha1?: string
  size?: number
  required: boolean
  /** Set when the file could not be resolved to a download URL. */
  unresolved?: string
}

export interface ModpackDescriptor {
  format: ModpackFormat
  name: string
  packVersion: string | null
  author: string | null
  mcVersion: string | null
  loader: { type: LoaderType; version: string } | null
  files: ModpackFile[]
  /** Directories inside the archive whose contents are copied as-is. */
  overrideDirs: string[]
  /** Copy every entry except the metadata files (used by generic packs). */
  copyEverything: boolean
  warnings: string[]
}

export interface ModpackInstallRequest {
  zipPath: string
  /** Display name for the created version; defaults to the pack name. */
  name?: string
  descriptor?: ModpackDescriptor
  onProgress?: (progress: Progress) => void
  signal?: AbortSignal
  mode?: 'official' | 'mirror'
}

export interface ModpackInstallResult {
  versionId: string
  format: ModpackFormat
  name: string
  mcVersion: string
  loader: { type: LoaderType; version: string } | null
  installedFiles: number
  failedFiles: { path: string; error: string }[]
  unresolved: string[]
  warnings: string[]
}

const METADATA_FILES = new Set([
  'modrinth.index.json',
  'manifest.json',
  'mmc-pack.json',
  'instance.cfg',
  'modpack.json',
  'icon.png'
])

/** Loader ids used by the different pack formats. */
const LOADER_COMPONENTS: Record<string, LoaderType> = {
  'net.fabricmc.fabric-loader': 'fabric',
  'org.quiltmc.quilt-loader': 'quilt',
  'net.minecraftforge': 'forge',
  'net.neoforged': 'neoforge',
  forge: 'forge',
  neoforge: 'neoforge',
  'fabric-loader': 'fabric',
  'quilt-loader': 'quilt'
}

function parseJson<T>(zip: AdmZip, entry: string): T | null {
  try {
    const file = zip.getEntry(entry)
    if (!file) return null
    return JSON.parse(zip.readAsText(file)) as T
  } catch {
    return null
  }
}

/** `fabric-loader-0.15.11` / `forge-47.2.0` / `neoforge-21.1.80` / just the version. */
function splitLoaderId(raw: string): { type: LoaderType; version: string } | null {
  const value = raw.trim()
  if (!value) return null
  const match = /^(fabric|quilt|forge|neoforge)[-_: ]?(.+)$/i.exec(value)
  if (match) {
    return { type: match[1].toLowerCase() as LoaderType, version: match[2] }
  }
  return null
}

/** CurseForge loader id looks like `forge-47.2.0` or `fabric-0.15.11`. */
function parseCurseForgeLoader(id: string): { type: LoaderType; version: string } | null {
  const split = splitLoaderId(id)
  if (split) return split
  // Some packs use `1.20.1-forge-47.2.0`.
  const tail = /-(forge|neoforge|fabric|quilt)-(.+)$/i.exec(id)
  return tail ? { type: tail[1].toLowerCase() as LoaderType, version: tail[2] } : null
}

/** Find a version JSON shipped inside the pack and read MC version / loader from it. */
function inferFromVersionJson(
  zip: AdmZip,
  warnings: string[]
): { mcVersion: string | null; loader: { type: LoaderType; version: string } | null } {
  const entry = zip
    .getEntries()
    .map((item) => item.entryName)
    .find((name) => /^(?:\.minecraft\/)?versions\/[^/]+\/[^/]+\.json$/.test(name))
  if (!entry) return { mcVersion: null, loader: null }

  const json = parseJson<{ id?: string; inheritsFrom?: string }>(zip, entry)
  const id = json?.id ?? entry.replace(/\.json$/, '').split('/').pop() ?? ''
  const inherited = json?.inheritsFrom ?? null
  const loader = splitLoaderId(id.replace(/^\d+\.\d+(?:\.\d+)?-?/, '')) ?? parseCurseForgeLoader(id)
  const mcVersion = inherited ?? /\d+\.\d+(?:\.\d+)?/.exec(id)?.[0] ?? null
  if (!mcVersion) warnings.push('整合包里没有可识别的 Minecraft 版本。')
  return { mcVersion, loader }
}

/** Read `modrinth.index.json`. */
function readModrinth(zip: AdmZip, index: ModrinthIndex): ModpackDescriptor {
  const warnings: string[] = []
  const deps = index.dependencies ?? {}
  const mcVersion = deps.minecraft ?? null
  const loaderKey = ['fabric-loader', 'quilt-loader', 'forge', 'neoforge'].find((key) =>
    Object.prototype.hasOwnProperty.call(deps, key)
  )
  let loader: { type: LoaderType; version: string } | null = null
  if (loaderKey) {
    const type = loaderKey === 'fabric-loader' ? 'fabric' : loaderKey === 'quilt-loader' ? 'quilt' : (loaderKey as LoaderType)
    const version = String(deps[loaderKey])
    if (version) loader = { type, version }
  }

  const files: ModpackFile[] = []
  for (const file of index.files ?? []) {
    if (file.env?.client === 'unsupported') continue
    const url = file.downloads?.[0]
    if (!url) {
      // Keep it in the list so the import dialog can say "N 个没能解析地址"
      // instead of silently shipping an incomplete pack.
      files.push({ path: file.path, urls: [], required: true, unresolved: '没有下载地址' })
      continue
    }
    files.push({
      path: file.path,
      urls: [url],
      sha1: file.hashes?.sha1,
      size: file.fileSize,
      required: true
    })
  }

  return {
    format: 'modrinth',
    name: index.name || 'Modrinth 整合包',
    packVersion: index.versionId ?? null,
    author: null,
    mcVersion,
    loader,
    files,
    overrideDirs: ['overrides', 'client-overrides'],
    copyEverything: false,
    warnings
  }
}

/** CurseForge export: metadata only carries ids, so files need resolving. */
async function readCurseForge(zip: AdmZip, manifest: CurseForgeManifest): Promise<ModpackDescriptor> {
  const warnings: string[] = []
  const minecraft = manifest.minecraft ?? {}
  const mcVersion = minecraft.version ?? null
  const primary = minecraft.modLoaders?.find((item) => item.primary) ?? minecraft.modLoaders?.[0]
  const loader = primary?.id ? parseCurseForgeLoader(primary.id) : null

  const entries = (manifest.files ?? []).filter((file) => file.required !== false)
  const resolver = new CurseForgeResolver()
  const files: ModpackFile[] = []
  for (const entry of entries) {
    const resolved = await resolver.resolve(entry.projectID, entry.fileID)
    if (!resolved) {
      files.push({ path: `mods/<curseforge-${entry.projectID}-${entry.fileID}>.jar`, urls: [], required: true, unresolved: 'CurseForge 上找不到这个文件' })
      continue
    }
    files.push({ path: `mods/${resolved.name}`, urls: resolved.urls, size: resolved.size, required: true })
  }

  const unresolved = files.filter((file) => file.unresolved).length
  if (unresolved > 0) {
    warnings.push(`${unresolved} 个 CurseForge 文件没能解析出下载地址，可以稍后在资源中心手动补。`)
  }

  return {
    format: 'curseforge',
    name: manifest.name || 'CurseForge 整合包',
    packVersion: manifest.version ?? null,
    author: manifest.author ?? null,
    mcVersion,
    loader,
    files,
    overrideDirs: [manifest.overrides || 'overrides'],
    copyEverything: false,
    warnings
  }
}

/** MultiMC / Prism export uses `mmc-pack.json`. */
function readMultiMc(zip: AdmZip, pack: MultiMcPack): ModpackDescriptor {
  const warnings: string[] = []
  let mcVersion: string | null = null
  let loader: { type: LoaderType; version: string } | null = null
  for (const component of pack.components ?? []) {
    if (component.uid === 'net.minecraft') {
      mcVersion = component.version ?? null
      continue
    }
    const type = component.uid ? LOADER_COMPONENTS[component.uid] : undefined
    if (type && component.version) loader = { type, version: component.version }
  }
  if (!mcVersion) warnings.push('mmc-pack.json 里没有 net.minecraft 组件，无法确定游戏版本。')

  // Instance name lives in instance.cfg; fall back to the folder name.
  const cfg = zip.getEntry('instance.cfg')
  let name = 'MultiMC 整合包'
  if (cfg) {
    const match = /^name=(.+)$/m.exec(zip.readAsText(cfg))
    if (match) name = match[1].trim()
  }

  return {
    format: 'multimc',
    name,
    packVersion: null,
    author: null,
    mcVersion,
    loader,
    files: [],
    overrideDirs: ['.minecraft'],
    copyEverything: true,
    warnings
  }
}

/** HMCL / plain `.minecraft`-style packs: metadata is optional. */
function readGeneric(zip: AdmZip, hint: { name?: string; version?: string; author?: string }): ModpackDescriptor {
  const warnings: string[] = []
  const inferred = inferFromVersionJson(zip, warnings)
  const modsDir = zip.getEntries().some((entry) => /^(\.minecraft\/)?mods\/[^/]+\.jar$/i.test(entry.entryName))
  const hasMinecraftDir = zip.getEntries().some((entry) => entry.entryName.startsWith('.minecraft/'))
  const hasVersionDir = zip.getEntries().some((entry) => /^(\.minecraft\/)?versions\//.test(entry.entryName))

  if (!modsDir && !hasMinecraftDir && !hasVersionDir) {
    warnings.push('这个压缩包里没找到 mods/、versions/ 或 .minecraft/，可能不是整合包。')
  }

  return {
    format: hint.name ? 'hmcl' : 'generic',
    name: hint.name || '未命名整合包',
    packVersion: hint.version ?? null,
    author: hint.author ?? null,
    mcVersion: inferred.mcVersion,
    loader: inferred.loader,
    files: [],
    overrideDirs: ['.minecraft'],
    copyEverything: true,
    warnings
  }
}

/** Inspect an archive without installing anything. */
export async function inspectModpack(zipPath: string): Promise<ModpackDescriptor> {
  if (!exists(zipPath)) throw new Error(`整合包不存在：${zipPath}`)
  const zip = new AdmZip(zipPath)

  const index = parseJson<ModrinthIndex>(zip, 'modrinth.index.json')
  if (index) return readModrinth(zip, index)

  const manifest = parseJson<CurseForgeManifest>(zip, 'manifest.json')
  if (manifest && manifest.minecraft) return await readCurseForge(zip, manifest)

  const mmc = parseJson<MultiMcPack>(zip, 'mmc-pack.json')
  if (mmc) return readMultiMc(zip, mmc)

  const hmcl = parseJson<{ name?: string; version?: string; author?: string }>(zip, 'modpack.json')
  if (hmcl) return readGeneric(zip, { name: hmcl.name, version: hmcl.version, author: hmcl.author })

  return readGeneric(zip, {})
}

interface DownloadTaskWithLabel extends DownloadTask {
  label: string
}

/**
 * Install an inspected pack: game + loader first, then pack files, then overrides.
 *
 * Progress phases: `prepare` (inspect) → `version`/`installer`/`libraries`
 * (delegated to installVanilla / installLoader) → `modpack` (pack files) →
 * `done`.
 */
export async function installModpack(request: ModpackInstallRequest): Promise<ModpackInstallResult> {
  const descriptor = request.descriptor ?? (await inspectModpack(request.zipPath))
  const emit = (progress: Progress): void => request.onProgress?.(progress)

  if (!descriptor.mcVersion) {
    throw new Error('这个整合包里没有可识别的 Minecraft 版本，无法自动安装。请先在下载页装好对应版本，再手动把 mods/ 解压进去。')
  }
  const mcVersion = descriptor.mcVersion

  log('modpack', `import ${descriptor.format} "${descriptor.name}" mc=${mcVersion} loader=${descriptor.loader ? `${descriptor.loader.type} ${descriptor.loader.version}` : 'vanilla'} files=${descriptor.files.length}`)

  // 1. Game + loader.
  let versionId: string
  if (descriptor.loader) {
    const result = await installLoader({
      mcVersion,
      type: descriptor.loader.type,
      version: descriptor.loader.version,
      onProgress: emit,
      signal: request.signal
    })
    versionId = result.versionId
  } else {
    const result = await installVanilla(mcVersion, {
      mcVersion,
      loader: null,
      onProgress: emit,
      signal: request.signal
    })
    versionId = result.versionId
  }

  // 2. Instance metadata: packs are self-contained (own mods/config/saves).
  const displayName = (request.name || descriptor.name || defaultVersionName(mcVersion, 'vanilla', '')).trim()
  await ensureInstance({
    versionId,
    name: displayName,
    mcVersion,
    ...(descriptor.loader ? { loader: descriptor.loader } : {}),
    isolation: true
  })
  const gameDir = instanceGameDir({ id: versionId, isolation: true })
  await ensureDir(gameDir)

  // 3. Pack files (mods etc. listed in the index).
  const downloadTasks: DownloadTaskWithLabel[] = []
  for (const file of descriptor.files) {
    if (file.unresolved || file.urls.length === 0) continue
    downloadTasks.push({
      urls: file.urls,
      dest: join(gameDir, file.path),
      sha1: file.sha1,
      size: file.size,
      label: file.path
    })
  }

  let installedFiles = 0
  const failedFiles: { path: string; error: string }[] = []
  if (downloadTasks.length > 0) {
    const total = downloadTasks.length
    let done = 0
    const { failed } = await downloadMany(downloadTasks, {
      concurrency: 8,
      signal: request.signal,
      onProgress: (_done, _total, bytesDone, bytesTotal, label) => {
        done = Math.max(done, _done)
        emit({
          phase: 'modpack',
          done,
          total,
          bytesDone,
          bytesTotal,
          current: label,
          message: `下载整合包文件 ${done}/${total}`
        })
      }
    })
    installedFiles = total - failed.length
    for (const item of failed) {
      failedFiles.push({ path: item.task.label ?? '', error: item.error.message })
    }
  }

  // 4. Overrides.
  const zip = new AdmZip(request.zipPath)
  const copied = copyOverrides(zip, descriptor, gameDir)
  log('modpack', `overrides copied: ${copied} file(s) into ${gameDir}`)

  // 5. Marker so the pack can be identified later (cloud sync / reinstall).
  const metaDir = versionMetaDir(versionId)
  mkdirSync(metaDir, { recursive: true })
  writeJson(join(metaDir, 'modpack.json'), {
    format: descriptor.format,
    name: descriptor.name,
    version: descriptor.packVersion,
    author: descriptor.author,
    mcVersion,
    loader: descriptor.loader,
    source: request.zipPath,
    importedAt: new Date().toISOString(),
    files: descriptor.files.length,
    overrides: copied
  })

  const unresolved = descriptor.files.filter((file) => file.unresolved).map((file) => file.path)
  emit({
    phase: 'done',
    done: 1,
    total: 1,
    bytesDone: 0,
    bytesTotal: 0,
    current: versionId,
    message: `已导入 ${displayName}`
  })

  return {
    versionId,
    format: descriptor.format,
    name: displayName,
    mcVersion,
    loader: descriptor.loader,
    installedFiles,
    failedFiles,
    unresolved,
    warnings: descriptor.warnings
  }
}

/** Copy the pack's data folders into the instance game dir. Returns file count. */
function copyOverrides(zip: AdmZip, descriptor: ModpackDescriptor, gameDir: string): number {
  let copied = 0
  for (const entry of zip.getEntries()) {
    if (entry.isDirectory) continue
    const name = entry.entryName.replace(/\\/g, '/')
    if (METADATA_FILES.has(name)) continue

    let relative: string | null = null
    if (descriptor.copyEverything) {
      relative = name.startsWith('.minecraft/') ? name.slice('.minecraft/'.length) : name
      // Skip the version JSON / jar: those live in versions/, not the game dir.
      if (/^versions\//.test(relative)) continue
    } else {
      for (const dir of descriptor.overrideDirs) {
        const prefix = dir.endsWith('/') ? dir : `${dir}/`
        if (name.startsWith(prefix)) {
          relative = name.slice(prefix.length)
          break
        }
      }
    }
    if (!relative || !relative.trim()) continue

    const dest = join(gameDir, relative)
    try {
      mkdirSync(dirname(dest), { recursive: true })
      writeFileSync(dest, entry.getData())
      copied++
    } catch (error) {
      log('modpack', `skip ${relative}: ${String(error)}`)
    }
  }
  return copied
}

/** Minimal cache around `api.cfwidget.com` so a 200-mod pack is not 200×2.8 MB. */
class CurseForgeResolver {
  private readonly cache = new Map<number, Promise<Record<string, unknown> | null>>()

  async resolve(projectId: number, fileId: number): Promise<{ name: string; urls: string[]; size?: number } | null> {
    const project = await this.project(projectId)
    if (!project) return null
    const files = project.files
    if (!Array.isArray(files)) return null
    const match = (files as Array<Record<string, unknown>>).find((item) => Number(item.id) === fileId)
    if (!match) return null
    const name = String(match.name ?? '')
    if (!name) return null
    const size = typeof match.filesize === 'number' ? match.filesize : undefined
    const folder = Math.floor(fileId / 1000)
    const rest = fileId % 1000
    return {
      name,
      urls: [
        `https://mediafilez.forgecdn.net/files/${folder}/${rest}/${encodeURIComponent(name)}`,
        `https://edge.forgecdn.net/files/${folder}/${rest}/${encodeURIComponent(name)}`
      ],
      size
    }
  }

  private project(projectId: number): Promise<Record<string, unknown> | null> {
    const cached = this.cache.get(projectId)
    if (cached) return cached
    const promise = (async (): Promise<Record<string, unknown> | null> => {
      try {
        const response = await fetch(`https://api.cfwidget.com/${projectId}`, {
          signal: AbortSignal.timeout(30000)
        })
        if (!response.ok) return null
        return (await response.json()) as Record<string, unknown>
      } catch {
        return null
      }
    })()
    this.cache.set(projectId, promise)
    return promise
  }
}

interface ModrinthIndex {
  formatVersion?: number
  name?: string
  versionId?: string
  files?: Array<{
    path: string
    hashes?: { sha1?: string }
    env?: { client?: string }
    downloads?: string[]
    fileSize?: number
  }>
  dependencies?: Record<string, string>
}

interface CurseForgeManifest {
  name?: string
  version?: string
  author?: string
  overrides?: string
  minecraft?: { version?: string; modLoaders?: Array<{ id?: string; primary?: boolean }> }
  files?: Array<{ projectID: number; fileID: number; required?: boolean }>
}

interface MultiMcPack {
  components?: Array<{ uid?: string; version?: string }>
}

/** Staged copies of dropped packs, used when the renderer cannot read a path. */
export function packsStagingDir(): string {
  return join(getPaths().dataDir, 'tmp', 'packs')
}

/**
 * Persist bytes that arrived from a drop event.
 *
 * Electron removed `File.path` in v32 and `webUtils.getPathForFile` can still
 * come back empty (permissions, some shell integrations), so the renderer can
 * hand us the raw bytes instead.
 */
export async function stageDroppedPack(name: string, data: ArrayBuffer): Promise<string> {
  const safe = String(name ?? '').replace(/[\\/:*?"<>|]/g, '_').trim() || 'dropped-pack.zip'
  if (!/\.(zip|mrpack)$/i.test(safe)) throw new Error('只支持 .zip / .mrpack 整合包')
  if (!data || data.byteLength === 0) throw new Error('拖入的文件是空的')
  const dir = packsStagingDir()
  await ensureDir(dir)
  const target = join(dir, `${Date.now()}-${safe}`)
  await fsp.writeFile(target, Buffer.from(data))
  log('modpack', `staged dropped pack ${safe} (${data.byteLength} bytes) -> ${target}`)
  return target
}

/** Convert a descriptor into the shape the renderer needs (no absolute child paths). */
export function toModpackInfo(zipPath: string, descriptor: ModpackDescriptor): ModpackInfo {  return {
    path: zipPath,
    fileName: basename(zipPath),
    format: descriptor.format,
    name: descriptor.name,
    packVersion: descriptor.packVersion,
    author: descriptor.author,
    mcVersion: descriptor.mcVersion,
    loader: descriptor.loader ? { type: descriptor.loader.type, version: descriptor.loader.version } : null,
    fileCount: descriptor.files.length,
    unresolvedCount: descriptor.files.filter((file) => file.unresolved).length,
    overrideDirs: descriptor.overrideDirs,
    copyEverything: descriptor.copyEverything,
    warnings: descriptor.warnings
  }
}