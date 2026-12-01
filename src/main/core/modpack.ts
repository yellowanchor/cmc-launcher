import { appendFileSync, copyFileSync, existsSync, mkdirSync, rmSync } from 'node:fs'
import { readdir, stat } from 'node:fs/promises'
import * as fsp from 'node:fs/promises'
import { basename, join } from 'node:path'
import type { LoaderType, ModpackFormat, ModpackInfo, Progress } from '@shared/types'
import { defaultVersionName } from '@shared/loaders'
import { ensureDir, exists, writeJson } from '../util/fsx'
import { log } from '../util/log'
import { downloadMany, type DownloadTask } from '../net/download'
import { getPaths, instanceGameDir, versionMetaDir } from '../paths'
import { ensureInstance } from '../store/instances'
import { installLoader, installVanilla, sanitizeVersionName, uniqueVersionId } from './install'
import {
  assertSafeEntries,
  copyTree,
  extractAll,
  extractEntryTo,
  listEntries,
  readEntryText,
  type ArchiveEntry,
  type ExtractProgress
} from './archive'
import { updateVersionSettings } from '../store/versionDetail'

/**
 * Modpack import.
 *
 * Two families of packs exist in the wild:
 *
 * 1. **Index packs** – tiny archives that list downloads:
 *    `modrinth.index.json` (Modrinth), `manifest.json` (CurseForge),
 *    `mmc-pack.json` (MultiMC/Prism), `modpack.json` (HMCL).
 * 2. **Fat packs / 懒人包** – a whole prepared game tree (`versions/`,
 *    `mods/`, `assets/`, `libraries/`, sometimes wrapped in `.minecraft/`).
 *    Those are extracted as-is into the chosen game directory.
 *
 * Archives are read with bsdtar (see `archive.ts`): `adm-zip` blows up on the
 * 2 GiB+ packs people actually share.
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

export type ModpackLayout = 'version' | 'game'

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
  /** Copy every entry except the metadata files (used by fat packs). */
  copyEverything: boolean
  /** Path prefix inside the archive that has to be stripped (e.g. `包名/.minecraft/`). */
  packRoot: string
  /** `version` = build a launcher version; `game` = extract into a game dir. */
  layout: ModpackLayout
  /** Version id shipped inside the pack, when it carries `versions/<id>/<id>.json`. */
  shippedVersion: string | null
  /** CurseForge only: raw file ids, resolved at install time (each lookup is ~3 MB). */
  curseForge?: { files: Array<{ projectID: number; fileID: number }> }
  warnings: string[]
}

export interface ModpackInstallRequest {
  path: string
  /** Display name for the created version; defaults to the pack name. */
  name?: string
  descriptor?: ModpackDescriptor
  /** Where a fat pack is extracted; defaults to this launcher's `.minecraft`. */
  destDir?: string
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
  /** Directory the pack content ended up in. */
  destDir: string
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

/** `fabric-loader-0.15.11` / `forge-47.2.0` / `neoforge-21.1.80` / just the version. */
function splitLoaderId(raw: string): { type: LoaderType; version: string } | null {
  const value = raw.trim()
  if (!value) return null
  const match = /^(fabric|quilt|forge|neoforge)[-_: ]?(.+)$/i.exec(value)
  if (match) return { type: match[1].toLowerCase() as LoaderType, version: match[2] }
  return null
}

/** CurseForge loader id looks like `forge-47.2.0` or `1.20.1-forge-47.2.0`. */
function parseCurseForgeLoader(id: string): { type: LoaderType; version: string } | null {
  const split = splitLoaderId(id)
  if (split) return split
  const tail = /-(forge|neoforge|fabric|quilt)-(.+)$/i.exec(id)
  return tail ? { type: tail[1].toLowerCase() as LoaderType, version: tail[2] } : null
}

/** Root prefix of a marker file, e.g. `包名/` for `包名/modrinth.index.json`. */
function anchorRoot(names: string[], anchor: string): string | null {
  const hit = names.find((name) => name === anchor || name.endsWith(`/${anchor}`))
  return hit ? hit.slice(0, hit.length - anchor.length) : null
}

/**
 * Find where the actual game tree starts inside a fat pack.
 * Returns the number of leading path segments to strip.
 */
function detectGameRoot(names: string[]): { strip: number; shippedVersion: string | null } | null {
  const versionEntry = (list: string[]): string | null => {
    const hit = list.find((name) => /(^|\/)versions\/[^/]+\/[^/]+\.json$/.test(name) && !name.endsWith('content-lock.json'))
    if (!hit) return null
    const parts = hit.split('/')
    const index = parts.lastIndexOf('versions')
    return index >= 0 ? parts[index + 1] : null
  }

  // `.minecraft/` may sit at the root or inside one wrapper folder.
  const minecraftEntry = names.find((name) => name.split('/').includes('.minecraft'))
  if (minecraftEntry) {
    const segments = minecraftEntry.split('/')
    const strip = segments.indexOf('.minecraft') + 1
    return { strip, shippedVersion: versionEntry(names) }
  }

  if (names.some((name) => /^versions\/[^/]+\/[^/]+\.json$/.test(name)) || names.some((name) => /^mods\/[^/]+\.jar$/i.test(name))) {
    return { strip: 0, shippedVersion: versionEntry(names) }
  }

  // One wrapper folder such as `超限征伐1.6/.minecraft/...`.
  const tops = [...new Set(names.map((name) => name.split('/')[0]).filter(Boolean))]
  for (const top of tops) {
    const sub = names.filter((name) => name.startsWith(`${top}/`)).map((name) => name.slice(top.length + 1))
    const nested = sub.find((name) => name.split('/').includes('.minecraft'))
    if (nested) {
      const strip = nested.split('/').indexOf('.minecraft') + 1 + top.split('/').length
      return { strip, shippedVersion: versionEntry(sub) }
    }
    if (sub.some((name) => /^mods\/[^/]+\.jar$/i.test(name) || /^versions\/[^/]+\/[^/]+\.json$/.test(name))) {
      return { strip: top.split('/').length, shippedVersion: versionEntry(sub) }
    }
  }
  return null
}

/** Read MC version / loader from a version JSON shipped by the pack. */
async function inferFromVersionJson(
  readText: (entry: string) => Promise<string | null>,
  entry: string,
  warnings: string[]
): Promise<{ mcVersion: string | null; loader: { type: LoaderType; version: string } | null }> {
  const raw = await readText(entry)
  if (!raw) return { mcVersion: null, loader: null }
  try {
    const json = JSON.parse(raw) as {
      id?: string
      inheritsFrom?: string
      mainClass?: string
      libraries?: Array<{ name?: string }>
    }
    const id = json.id ?? entry.replace(/\.json$/, '').split('/').pop() ?? ''
    const libraryNames = (json.libraries ?? []).map((item) => item.name ?? '').join('\n')
    const loaderMatch = /(fabric-loader|quilt-loader|forge|neoforge)[:-]?([\d][\w.+-]*)?/.exec(libraryNames + '\n' + id)
    let loader: { type: LoaderType; version: string } | null = null
    if (loaderMatch) {
      const type = loaderMatch[1].replace('-loader', '') as LoaderType
      const version = loaderMatch[2] ?? ''
      if (version) loader = { type, version }
    }
    const folder = entry.split('/').slice(-2, -1)[0] ?? ''
    const mcVersion = json.inheritsFrom ?? /\d+\.\d+(?:\.\d+)?/.exec(id)?.[0] ?? /\d+\.\d+(?:\.\d+)?/.exec(folder)?.[0] ?? null
    if (!mcVersion) warnings.push('整合包里的版本 JSON 没有写明 Minecraft 版本。')
    return { mcVersion, loader }
  } catch {
    warnings.push(`读取 ${entry} 失败，可能不是有效的版本 JSON。`)
    return { mcVersion: null, loader: null }
  }
}

/** Read `modrinth.index.json`. */
async function readModrinth(
  readText: (entry: string) => Promise<string | null>,
  root: string,
  index: ModrinthIndex
): Promise<ModpackDescriptor> {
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
      files.push({ path: file.path, urls: [], required: true, unresolved: '没有下载地址' })
      continue
    }
    files.push({ path: file.path, urls: [url], sha1: file.hashes?.sha1, size: file.fileSize, required: true })
  }

  return {
    format: 'modrinth',
    name: index.name || 'Modrinth 整合包',
    packVersion: index.versionId ?? null,
    author: null,
    mcVersion,
    loader,
    files,
    overrideDirs: ['overrides', 'client-overrides'].map((dir) => `${root}${dir}`),
    copyEverything: false,
    packRoot: root,
    layout: 'version',
    shippedVersion: null,
    warnings
  }
}

/** CurseForge export: metadata only carries ids, so files need resolving. */
async function readCurseForge(
  readText: (entry: string) => Promise<string | null>,
  root: string,
  manifest: CurseForgeManifest,
  archivePath: string
): Promise<ModpackDescriptor> {
  const warnings: string[] = []
  const minecraft = manifest.minecraft ?? {}
  const mcVersion = minecraft.version ?? null
  const primary = minecraft.modLoaders?.find((item) => item.primary) ?? minecraft.modLoaders?.[0]
  const loader = primary?.id ? parseCurseForgeLoader(primary.id) : null

  const entries = (manifest.files ?? []).filter((file) => file.required !== false)
  // Each CurseForge lookup downloads a ~3 MB project dump, so a 300-mod pack
  // would take a gigabyte just to *inspect*. Resolve them during install.
  warnings.push(`CurseForge 的文件（${entries.length} 个）会在开始导入时逐个解析下载地址，预览阶段不联网。`)
  void readText
  void archivePath

  return {
    format: 'curseforge',
    name: manifest.name || 'CurseForge 整合包',
    packVersion: manifest.version ?? null,
    author: manifest.author ?? null,
    mcVersion,
    loader,
    files: [],
    overrideDirs: [`${root}${manifest.overrides || 'overrides'}`],
    copyEverything: false,
    packRoot: root,
    layout: 'version',
    shippedVersion: null,
    curseForge: { files: entries.map((entry) => ({ projectID: entry.projectID, fileID: entry.fileID })) },
    warnings
  }
}

/** MultiMC / Prism export uses `mmc-pack.json`. */
function readMultiMc(root: string, pack: MultiMcPack, cfg: string | null): ModpackDescriptor {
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

  let name = 'MultiMC 整合包'
  const match = cfg ? /^name=(.+)$/m.exec(cfg) : null
  if (match) name = match[1].trim()

  return {
    format: 'multimc',
    name,
    packVersion: null,
    author: null,
    mcVersion,
    loader,
    files: [],
    overrideDirs: [`${root}.minecraft`],
    copyEverything: false,
    packRoot: root,
    layout: 'version',
    shippedVersion: null,
    warnings
  }
}

/** Fat pack (懒人包): whole game tree shipped inside the archive. */
function readFatPack(
  names: string[],
  gameRoot: { strip: number; shippedVersion: string | null },
  hint: { name?: string; version?: string; author?: string; format?: ModpackFormat },
  base: { mcVersion: string | null; loader: { type: LoaderType; version: string } | null }
): ModpackDescriptor {
  const warnings: string[] = []
  const hasMods = names.some((name) => /(^|\/)mods\/[^/]+\.jar$/i.test(name))
  if (!gameRoot.shippedVersion && !hasMods) {
    warnings.push('这个压缩包里没找到 versions/ 或 mods/，可能不是整合包。')
  }
  if (!gameRoot.shippedVersion) {
    warnings.push('包里没有自带版本 JSON，会尝试按识别到的版本/加载器重新下载本体。')
  }
  return {
    format: hint.format ?? 'generic',
    name: hint.name || '未命名整合包',
    packVersion: hint.version ?? null,
    author: hint.author ?? null,
    mcVersion: base.mcVersion,
    loader: base.loader,
    files: [],
    overrideDirs: [],
    copyEverything: true,
    packRoot: '',
    layout: 'game',
    shippedVersion: gameRoot.shippedVersion,
    warnings
  }
}

export interface InspectResult {
  descriptor: ModpackDescriptor
  /** Suggested extraction target for fat packs. */
  suggestedDest: string
}

/** Inspect an archive (zip / mrpack / 7z) without installing anything. */
export async function inspectModpack(archivePath: string): Promise<ModpackDescriptor> {
  if (!exists(archivePath)) throw new Error(`整合包不存在：${archivePath}`)
  const entries: ArchiveEntry[] = await listEntries(archivePath)
  assertSafeEntries(entries)
  const names = entries.filter((entry) => !entry.isDir).map((entry) => entry.name)
  const readText = async (entry: string): Promise<string | null> => {
    try {
      return await readEntryText(archivePath, entry)
    } catch (error) {
      log('modpack', `read ${entry} failed: ${String(error)}`)
      return null
    }
  }
  const parse = async <T,>(entry: string): Promise<T | null> => {
    const raw = await readText(entry)
    if (!raw) return null
    try {
      return JSON.parse(raw) as T
    } catch {
      return null
    }
  }

  const modrinthRoot = anchorRoot(names, 'modrinth.index.json')
  if (modrinthRoot !== null) {
    const index = await parse<ModrinthIndex>(`${modrinthRoot}modrinth.index.json`)
    if (index) return readModrinth(readText, modrinthRoot, index)
  }

  const curseRoot = anchorRoot(names, 'manifest.json')
  if (curseRoot !== null) {
    const manifest = await parse<CurseForgeManifest>(`${curseRoot}manifest.json`)
    if (manifest?.minecraft) return readCurseForge(readText, curseRoot, manifest, archivePath)
  }

  const mmcRoot = anchorRoot(names, 'mmc-pack.json')
  if (mmcRoot !== null) {
    const mmc = await parse<MultiMcPack>(`${mmcRoot}mmc-pack.json`)
    if (mmc) {
      const cfg = await readText(`${mmcRoot}instance.cfg`)
      return readMultiMc(mmcRoot, mmc, cfg)
    }
  }

  const hmclRoot = anchorRoot(names, 'modpack.json')
  const hmcl = hmclRoot !== null ? await parse<{ name?: string; version?: string; author?: string }>(`${hmclRoot}modpack.json`) : null

  const gameRoot = detectGameRoot(names)
  if (!gameRoot) {
    throw new Error('这个压缩包里没找到 mods/、versions/ 或 .minecraft/，看起来不是整合包。')
  }
  const warnings: string[] = []
  const versionEntry = names.find((name) => /(^|\/)versions\/[^/]+\/[^/]+\.json$/.test(name) && !name.endsWith('content-lock.json'))
  const inferred = versionEntry
    ? await inferFromVersionJson(async (entry) => readText(entry), versionEntry, warnings)
    : { mcVersion: null, loader: null }
  const descriptor = readFatPack(
    names,
    gameRoot,
    { name: basename(archivePath).replace(/\.(zip|mrpack|7z)$/i, '') },
    inferred
  )
  descriptor.warnings.unshift(...warnings)
  return descriptor
}

/** Inspect a folder-style pack ("懒人包" exported as a directory). */
export async function inspectFolderPack(folderPath: string): Promise<ModpackDescriptor> {
  const info = await stat(folderPath).catch(() => null)
  if (!info?.isDirectory()) throw new Error(`文件夹不存在：${folderPath}`)
  const names: string[] = []
  const walk = async (dir: string, prefix: string): Promise<void> => {
    const entries = await readdir(dir, { withFileTypes: true })
    for (const entry of entries) {
      const next = prefix ? `${prefix}/${entry.name}` : entry.name
      if (entry.isDirectory()) await walk(join(dir, entry.name), next)
      else names.push(next)
    }
  }
  await walk(folderPath, '')

  const gameRoot = detectGameRoot(names)
  if (!gameRoot) {
    // People often drop the folder that *holds* the pack archive (a downloaded
    // "客户端" directory with one .zip somewhere inside). Follow it.
    const archives: string[] = []
    const scan = async (dir: string, prefix: string, depth: number): Promise<void> => {
      if (depth > 3) return
      const entries = await readdir(dir, { withFileTypes: true }).catch(() => [])
      for (const entry of entries) {
        const next = prefix ? `${prefix}/${entry.name}` : entry.name
        if (entry.isDirectory()) await scan(join(dir, entry.name), next, depth + 1)
        else if (/\.(zip|mrpack|7z)$/i.test(entry.name)) archives.push(next)
      }
    }
    await scan(folderPath, '', 0)
    if (archives.length === 1) {
      const candidate = join(folderPath, ...archives[0].split('/'))
      log('modpack', `folder ${folderPath} only wraps ${archives[0]}, inspecting that archive instead`)
      return inspectModpack(candidate)
    }
    if (archives.length > 1) {
      throw new Error(`这个文件夹里有 ${archives.length} 个压缩包，请直接把想要的那个拖进来或点「选择整合包…」。`)
    }
    throw new Error('这个文件夹里没找到 mods/、versions/ 或 .minecraft/，看起来不是懒人包。')
  }
  const warnings: string[] = []
  const versionEntry = names.find((name) => /(^|\/)versions\/[^/]+\/[^/]+\.json$/.test(name) && !name.endsWith('content-lock.json'))
  let inferred: { mcVersion: string | null; loader: { type: LoaderType; version: string } | null } = {
    mcVersion: null,
    loader: null
  }
  if (versionEntry) {
    const readText = async (entry: string): Promise<string | null> => {
      try {
        return await fsp.readFile(join(folderPath, ...entry.split('/')), 'utf8')
      } catch {
        return null
      }
    }
    inferred = await inferFromVersionJson(readText, versionEntry, warnings)
  }
  const descriptor = readFatPack(
    names,
    gameRoot,
    { name: basename(folderPath) },
    inferred
  )
  descriptor.format = 'hmcl'
  descriptor.packRoot = folderPath
  descriptor.warnings.unshift(...warnings)
  return descriptor
}

/** Inspect either an archive or a folder. */
export async function inspectPack(path: string): Promise<ModpackDescriptor> {
  const info = await stat(path).catch(() => null)
  if (!info) throw new Error(`路径不存在：${path}`)
  return info.isDirectory() ? inspectFolderPack(path) : inspectModpack(path)
}

interface DownloadTaskWithLabel extends DownloadTask {
  label: string
}

/**
 * Install an inspected pack.
 *
 * Index packs: game + loader → download listed files → copy overrides.
 * Fat packs: extract/copy straight into the destination game directory and
 * register the version JSON the pack ships.
 */
export async function installModpack(request: ModpackInstallRequest): Promise<ModpackInstallResult> {
  const descriptor = request.descriptor ?? (await inspectPack(request.path))
  const emit = (progress: Progress): void => request.onProgress?.(progress)
  const isFolder = descriptor.packRoot === request.path || (descriptor.layout === 'game' && !/\.[a-z0-9]{2,4}$/i.test(request.path))

  log(
    'modpack',
    `import ${descriptor.format} "${descriptor.name}" mc=${descriptor.mcVersion ?? '?'} loader=${descriptor.loader ? `${descriptor.loader.type} ${descriptor.loader.version}` : 'vanilla'} layout=${descriptor.layout} files=${descriptor.files.length}`
  )

  // ── Fat packs ────────────────────────────────────────────────────────────
  if (descriptor.layout === 'game') {
    const destDir = request.destDir?.trim() || getPaths().gameDir
    await ensureDir(destDir)
    const before = descriptor.shippedVersion ? null : await listVersionIds()
    emit({ phase: 'modpack', done: 0, total: 1, bytesDone: 0, bytesTotal: 0, current: '整合包', message: '正在解压整合包…' })

    let copied = 0
    const diskProgress = (files: number, bytes: number, filesTotal: number, bytesTotal: number): void => {
      emit({
        phase: 'modpack',
        done: files,
        total: Math.max(filesTotal, files),
        bytesDone: bytes,
        bytesTotal: Math.max(bytesTotal, bytes),
        current: '整合包',
        message: `解压整合包 ${files}${filesTotal > 0 ? `/${filesTotal}` : ''} 个文件`
      })
    }
    if (isFolder) {
      const source = descriptor.packRoot || request.path
      copied = copyTree(source, destDir, (files, bytes) => diskProgress(files, bytes, 0, 0))
      log('modpack', `copied ${copied} file(s) from ${source} into ${destDir}`)
    } else {
      const gameRoot = detectGameRoot(await archiveNames(request.path))
      await extractAll(request.path, destDir, {
        stripComponents: gameRoot?.strip ?? 0,
        onProgress: (info) => diskProgress(info.files, info.bytes, info.filesTotal, info.bytesTotal)
      })
      log('modpack', `extracted archive into ${destDir} (strip=${gameRoot?.strip ?? 0})`)
    }

    const versionId = descriptor.shippedVersion ?? (await pickNewVersion(before ?? []))
    if (!versionId) {
      throw new Error('整合包解压完成，但没有在里面找到可用的版本 JSON（versions/<版本>/<版本>.json）。')
    }
    const mcVersion = descriptor.mcVersion ?? (await readVersionBase(versionId)) ?? ''
    const versionId2 = versionId
    // Launchers list versions by scanning `.minecraft/versions`, so mirror the
    // pack's version JSON there when the pack was unzipped somewhere else.
    const registryDir = join(getPaths().versionsDir, versionId2)
    if (!exists(join(registryDir, `${versionId2}.json`))) {
      await ensureDir(registryDir)
      const sourceJson = join(destDir, 'versions', versionId2, `${versionId2}.json`)
      if (exists(sourceJson)) copyFileSync(sourceJson, join(registryDir, `${versionId2}.json`))
    }
    // Fat packs ship their own `versions/<名字>`; that name IS the pack name.
    // Never overwrite it with the archive title — the folder on disk is what the
    // user sees in PCL and in the game, so the two must stay identical.
    await ensureInstance({
      versionId,
      name: versionId,
      mcVersion,
      ...(descriptor.loader ? { loader: descriptor.loader } : {}),
      isolation: false,
      gameDir: destDir === getPaths().gameDir ? null : destDir
    })
    await writePackMarker(versionId, descriptor, request.path, copied || 0)
    await applyPackIcon(versionId, destDir, isFolder ? null : request.path)
    emit({ phase: 'done', done: 1, total: 1, bytesDone: 0, bytesTotal: 0, current: versionId, message: `已导入 ${descriptor.name}` })
    return {
      versionId,
      format: descriptor.format,
      name: descriptor.name,
      mcVersion,
      loader: descriptor.loader,
      installedFiles: copied,
      failedFiles: [],
      unresolved: [],
      warnings: descriptor.warnings,
      destDir
    }
  }

  // ── Index packs ──────────────────────────────────────────────────────────
  if (!descriptor.mcVersion) {
    throw new Error('这个整合包里没有可识别的 Minecraft 版本，无法自动安装。请先在下载页装好对应版本，再手动把 mods/ 解压进去。')
  }
  const mcVersion = descriptor.mcVersion

  // Name the version folder after the pack (PCL does the same: `versions/落幕曲`),
  // instead of the loader default like `1.20.1-Forge 47.4.29`. Sorting a pack out
  // of a folder full of loader builds is what made the list unreadable.
  const packName = (request.name || descriptor.name || '').trim()
  let versionId: string
  if (descriptor.loader) {
    const result = await installLoader({
      mcVersion,
      type: descriptor.loader.type,
      version: descriptor.loader.version,
      ...(packName ? { name: packName } : {}),
      onProgress: emit,
      signal: request.signal
    })
    versionId = result.versionId
  } else {
    // A vanilla pack still needs its own folder; `uniqueVersionId` keeps it from
    // merging into an existing `versions/1.20.1` that the user already has.
    const label = uniqueVersionId(sanitizeVersionName(packName) || mcVersion)
    const result = await installVanilla(label, {
      mcVersion,
      aliasOf: label === mcVersion ? undefined : mcVersion,
      loader: null,
      onProgress: emit,
      signal: request.signal
    })
    versionId = result.versionId
  }

  const displayName = versionId
  await ensureInstance({
    versionId,
    name: displayName,
    mcVersion,
    ...(descriptor.loader ? { loader: descriptor.loader } : {}),
    isolation: true
  })
  // Index packs (Modrinth / CurseForge / MultiMC / HMCL) are per-version bundles:
  // their overrides must live next to the version, never in the shared game root,
  // or two packs would overwrite each other's mods and configs. The destination
  // picker only applies to fat packs (a whole .minecraft shipped as-is).
  const gameDir = instanceGameDir({ id: versionId, isolation: true })
  await ensureDir(gameDir)

  const downloadTasks: DownloadTaskWithLabel[] = []
  for (const file of descriptor.files) {
    if (file.unresolved || file.urls.length === 0) continue
    downloadTasks.push({ urls: file.urls, dest: join(gameDir, file.path), sha1: file.sha1, size: file.size, label: file.path })
  }

  // CurseForge packs only carry ids; resolve them now that the user committed.
  if (descriptor.curseForge && descriptor.curseForge.files.length > 0) {
    const resolver = new CurseForgeResolver()
    const entries = descriptor.curseForge.files
    let index = 0
    for (const entry of entries) {
      index += 1
      emit({
        phase: 'modpackDownload',
        done: index,
        total: entries.length,
        bytesDone: 0,
        bytesTotal: 0,
        current: 'CurseForge',
        message: `解析 CurseForge 文件 ${index}/${entries.length}`
      })
      const resolved = await resolver.resolve(entry.projectID, entry.fileID)
      if (!resolved) {
        descriptor.files.push({
          path: `mods/<curseforge-${entry.projectID}-${entry.fileID}>.jar`,
          urls: [],
          required: true,
          unresolved: 'CurseForge 上找不到这个文件'
        })
        continue
      }
      downloadTasks.push({
        urls: resolved.urls,
        dest: join(gameDir, 'mods', resolved.name),
        ...(resolved.size ? { size: resolved.size } : {}),
        label: `mods/${resolved.name}`
      })
    }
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
        emit({ phase: 'modpackDownload', done, total, bytesDone, bytesTotal, current: label, message: `下载整合包文件 ${done}/${total}` })
      }
    })
    installedFiles = total - failed.length
    for (const item of failed) failedFiles.push({ path: item.task.label ?? '', error: item.error.message })
  }

  const copiedOverrides = await extractOverrides(request.path, descriptor, gameDir, emit)
  log('modpack', `overrides copied: ${copiedOverrides} entries into ${gameDir}`)

  await writePackMarker(versionId, descriptor, request.path, copiedOverrides)
  await applyPackIcon(versionId, gameDir, request.path)
  const unresolved = descriptor.files.filter((file) => file.unresolved).map((file) => file.path)
  emit({ phase: 'done', done: 1, total: 1, bytesDone: 0, bytesTotal: 0, current: versionId, message: `已导入 ${displayName}` })

  return {
    versionId,
    format: descriptor.format,
    name: displayName,
    mcVersion,
    loader: descriptor.loader,
    installedFiles,
    failedFiles,
    unresolved,
    warnings: descriptor.warnings,
    destDir: gameDir
  }
}

async function archiveNames(path: string): Promise<string[]> {
  const entries = await listEntries(path)
  return entries.filter((entry) => !entry.isDir).map((entry) => entry.name)
}

async function listVersionIds(): Promise<string[]> {
  const dir = getPaths().versionsDir
  const entries = await readdir(dir, { withFileTypes: true }).catch(() => [])
  return entries.filter((entry) => entry.isDirectory()).map((entry) => entry.name)
}

async function pickNewVersion(before: string[]): Promise<string | null> {
  const after = await listVersionIds()
  const fresh = after.filter((id) => !before.includes(id))
  if (fresh.length === 0) return null
  const scored = await Promise.all(
    fresh.map(async (id) => ({ id, time: (await stat(join(getPaths().versionsDir, id))).mtimeMs }))
  )
  scored.sort((a, b) => b.time - a.time)
  return scored[0]?.id ?? null
}

async function readVersionBase(versionId: string): Promise<string | null> {
  try {
    const raw = await fsp.readFile(join(getPaths().versionsDir, versionId, `${versionId}.json`), 'utf8')
    const json = JSON.parse(raw) as { inheritsFrom?: string; id?: string }
    return json.inheritsFrom ?? /\d+\.\d+(?:\.\d+)?/.exec(json.id ?? versionId)?.[0] ?? null
  } catch {
    return null
  }
}

async function writePackMarker(versionId: string, descriptor: ModpackDescriptor, source: string, copied: number): Promise<void> {
  const metaDir = versionMetaDir(versionId)
  mkdirSync(metaDir, { recursive: true })
  writeJson(join(metaDir, 'modpack.json'), {
    format: descriptor.format,
    name: descriptor.name,
    version: descriptor.packVersion,
    author: descriptor.author,
    mcVersion: descriptor.mcVersion,
    loader: descriptor.loader,
    layout: descriptor.layout,
    source,
    importedAt: new Date().toISOString(),
    files: descriptor.files.length,
    overrides: copied
  })
}

/** Pack-supplied icons, in the order Chinese packs usually ship them. */
const PACK_ICON_NAMES = [
  'icon.png',
  'icon.jpg',
  'icon.jpeg',
  'icon.webp',
  'pack.png',
  'logo.png',
  'Logo.png',
  join('PCL', 'Logo.png'),
  join('PCL', 'logo.png')
]

/**
 * Use the icon that ships inside the pack (very common for 懒人包: `icon.png`
 * or `PCL/Logo.png` at the game root) instead of the generic loader icon.
 *
 * Without this an imported pack showed the Forge/Fabric tile even though it
 * brought its own artwork.
 */
async function applyPackIcon(versionId: string, gameDir: string, archivePath: string | null): Promise<string | null> {
  const metaDir = versionMetaDir(versionId)
  for (const name of PACK_ICON_NAMES) {
    const source = join(gameDir, name)
    if (!existsSync(source)) continue
    const ext = name.slice(name.lastIndexOf('.')).toLowerCase()
    const target = join(metaDir, `icon${ext}`)
    try {
      mkdirSync(metaDir, { recursive: true })
      copyFileSync(source, target)
      await updateVersionSettings(versionId, { icon: target })
      log('modpack', `pack icon: ${name} -> ${target}`)
      return target
    } catch (error) {
      log('modpack', `pack icon copy failed (${name}): ${String(error)}`)
    }
  }

  // Index packs rarely carry the icon in overrides, but a root-level icon.png
  // next to modrinth.index.json is common enough to check.
  if (archivePath && existsSync(archivePath)) {
    const entries = await listEntries(archivePath).catch(() => [] as ArchiveEntry[])
    const hit = entries.find((entry) => !entry.isDir && /^(icon|pack|logo)\.(png|jpe?g|webp)$/i.test(entry.name))
    if (hit) {
      const ext = hit.name.slice(hit.name.lastIndexOf('.')).toLowerCase()
      const target = join(metaDir, `icon${ext}`)
      mkdirSync(metaDir, { recursive: true })
      if (await extractEntryTo(archivePath, hit.name, target)) {
        await updateVersionSettings(versionId, { icon: target })
        log('modpack', `pack icon: ${hit.name} -> ${target}`)
        return target
      }
    }
  }
  return null
}

/**
 * Extract only the override folders into the instance directory.
 *
 * The old implementation extracted the *whole* archive into a scratch folder and
 * then copied the overrides out of it — for a 1.2 GB pack with three override
 * folders that meant 3× decompression plus a copy, which is why 解压整合包 sat
 * at 99% for minutes. bsdtar can filter while extracting (`--include`), so we
 * write straight into the game directory and stream progress to 任务管理.
 */
async function extractOverrides(
  archivePath: string,
  descriptor: ModpackDescriptor,
  gameDir: string,
  emit?: (progress: Progress) => void
): Promise<number> {
  let copied = 0
  for (const [index, dir] of descriptor.overrideDirs.entries()) {
    const prefix = dir.endsWith('/') ? dir : `${dir}/`
    const entries = await listEntries(archivePath).catch(() => [] as ArchiveEntry[])
    const count = entries.filter((entry) => !entry.isDir && entry.name.startsWith(prefix)).length
    if (count === 0) continue
    const depth = prefix.split('/').filter(Boolean).length
    log('modpack', `extracting ${prefix} into ${gameDir} (${count} entries)`)
    await extractAll(archivePath, gameDir, {
      stripComponents: depth,
      include: [`${prefix}*`],
      ...(emit
        ? {
            onProgress: (info: ExtractProgress) => {
              emit({
                phase: 'modpack',
                done: index * 1_000_000 + info.files,
                total: index * 1_000_000 + Math.max(info.filesTotal, info.files) + 999_999,
                bytesDone: info.bytes,
                bytesTotal: Math.max(info.bytesTotal, info.bytes),
                current: prefix,
                message: `解压覆盖文件 ${info.files}/${info.filesTotal}`
              })
            }
          }
        : {})
    })
    copied += count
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
        const response = await fetch(`https://api.cfwidget.com/${projectId}`, { signal: AbortSignal.timeout(30000) })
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
  minecraft?: { version?: string; mods?: unknown; modLoaders?: Array<{ id?: string; primary?: boolean }> }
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
  if (!/\.(zip|mrpack|7z)$/i.test(safe)) throw new Error('只支持 .zip / .mrpack / .7z 整合包')
  if (!data || data.byteLength === 0) throw new Error('拖入的文件是空的')
  const dir = packsStagingDir()
  await ensureDir(dir)
  const target = join(dir, `${Date.now()}-${safe}`)
  await fsp.writeFile(target, Buffer.from(data))
  log('modpack', `staged dropped pack ${safe} (${data.byteLength} bytes) -> ${target}`)
  return target
}

/**
 * Chunked staging for drops whose path we cannot read.
 *
 * A 1 GB pack cannot be handed over as one `ArrayBuffer` (the renderer would
 * hold it all in memory and the IPC message would be enormous), so the renderer
 * streams 32 MB slices into a file we own and then inspects that file.
 */
const stagingTokens = new Map<string, string>()

export function beginStaging(name: string): { token: string; path: string } {
  const safe = String(name ?? '').replace(/[\\/:*?"<>|]/g, '_').trim() || 'dropped-pack.zip'
  if (!/\.(zip|mrpack|7z)$/i.test(safe)) throw new Error('只支持 .zip / .mrpack / .7z 整合包')
  const dir = packsStagingDir()
  mkdirSync(dir, { recursive: true })
  const target = join(dir, `${Date.now()}-${safe}`)
  rmSync(target, { force: true })
  const token = `${Date.now()}-${Math.random().toString(16).slice(2)}`
  stagingTokens.set(token, target)
  return { token, path: target }
}

export function appendStaging(token: string, data: ArrayBuffer): number {
  const target = stagingTokens.get(token)
  if (!target) throw new Error('暂存会话已失效，请重新拖入')
  const buffer = Buffer.from(data)
  appendFileSync(target, buffer)
  return buffer.length
}

export function endStaging(token: string): string {
  const target = stagingTokens.get(token)
  stagingTokens.delete(token)
  if (!target) throw new Error('暂存会话已失效，请重新拖入')
  log('modpack', `staged dropped pack -> ${target}`)
  return target
}

/** Convert a descriptor into the shape the renderer needs. */
export function toModpackInfo(sourcePath: string, descriptor: ModpackDescriptor): ModpackInfo {  return {
    path: sourcePath,
    fileName: basename(sourcePath),
    format: descriptor.format,
    kind: descriptor.layout === 'game' ? 'fat' : 'index',
    name: descriptor.name,
    packVersion: descriptor.packVersion,
    author: descriptor.author,
    mcVersion: descriptor.mcVersion,
    loader: descriptor.loader ? { type: descriptor.loader.type, version: descriptor.loader.version } : null,
    fileCount: descriptor.files.length,
    unresolvedCount: descriptor.files.filter((file) => file.unresolved).length,
    overrideDirs: descriptor.overrideDirs,
    copyEverything: descriptor.copyEverything,
    shippedVersion: descriptor.shippedVersion,
    suggestedDest: getPaths().gameDir,
    warnings: descriptor.warnings
  }
}
