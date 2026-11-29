import { readdir } from 'node:fs/promises'
import { join } from 'node:path'
import type { LoaderType, Progress, ProgressPhase } from '@shared/types'
import { getPaths } from '../paths'
import { downloadMany, type DownloadTask } from '../net/download'
import { SourceMode, vanillaCandidates } from '../net/urls'
import { currentContext } from './rules'
import { resolveLibraries, type ResolvedLibrary } from './maven'
import { resolveVersion, saveVersionJson, type VersionJson } from './version'
import { downloadAssets, ensureAssetIndex } from './assets'
import { extractNativeBinaries, extractNativeJar } from './natives'
import { loaderProfile } from './loader'
import { detectInstalledVersion, listVersionIds, renameVersion, runInstaller } from './forge'
import { ensureJava } from './java'
import { defaultVersionName } from '@shared/loaders'
import { ensureDir, exists, readJson, removeIfExists, writeJson } from '../util/fsx'
import { log } from '../util/log'

export interface InstallOptions {
  mode?: SourceMode
  onProgress?: (p: Progress) => void
  signal?: AbortSignal
  /** Re-download even when local files already exist. */
  verify?: boolean
  /** Minecraft version this install is based on (loader installs pass the parent). */
  mcVersion?: string
  /** Loader recorded into the install marker so the UI can badge the version. */
  loader?: { type: string; version: string | null } | null
  /**
   * Remote version id to copy when the version folder uses a custom name.
   * `installVanilla('落幕曲', { aliasOf: '1.20.1' })` installs 1.20.1 into the
   * folder `versions/落幕曲/`, which is how PCL names packs.
   */
  aliasOf?: string
}

export interface InstallResult {
  versionId: string
  mainClass: string
  requiredJavaMajor: number
  libraries: number
  natives: number
  assets: number
  assetFailures: number
}

export interface InstalledMarker {
  versionId: string
  installedAt: string
  mainClass: string
  requiredJavaMajor: number
  /** Minecraft version this install is based on (loader installs differ). */
  mcVersion?: string
  /** Mod loader baked into this version, when any. */
  loader?: { type: string; version: string | null } | null
}

export function versionDir(id: string): string {
  return join(getPaths().versionsDir, id)
}

export function versionNativesDir(id: string): string {
  return join(versionDir(id), 'natives')
}

/** Libraries whose file is a native archive for this platform. */
function nativeJars(json: VersionJson): string[] {
  const libs = resolveLibraries(json.libraries ?? [], currentContext())
  return libs
    .filter((lib) => lib.kind === 'native' || /(?::|-)natives-/.test(lib.name))
    .map((lib) => libraryPath(lib.download.path))
    .filter((path) => exists(path))
}

/**
 * Clear the directories LWJGL / JNA / netty extract into on every launch.
 *
 * `SharedLibraryLoader.canWrite` rejects an *existing* directory when
 * `Files.isWritable(dir)` is false — which happens on some volumes even though
 * writes succeed — so a stale extraction dir makes the next launch die with
 * "Failed to extract lwjgl library". Removing the contents forces the
 * create-directory branch, which succeeds.
 */
async function resetExtractDirs(nativesDir: string): Promise<void> {
  for (const sub of ['lwjgl', 'jna', 'netty']) {
    const dir = join(nativesDir, sub)
    let entries: string[] = []
    try {
      entries = await readdir(dir)
    } catch {
      continue
    }
    for (const entry of entries) {
      try {
        await removeIfExists(join(dir, entry))
      } catch (error) {
        // A game that is still running keeps its native libraries mapped, so the
        // unlink fails with EPERM. Our pre-extracted DLLs already cover
        // `java.library.path`, so skipping the stale copy is safe.
        log('natives', `skip locked ${sub}/${entry}: ${(error as Error).message}`)
      }
    }
  }
}

/**
 * Make sure the platform's native DLLs sit in `<natives>/java` (the directory the
 * 26.x version JSON points `java.library.path` at) and in `<natives>` for older
 * layouts. Idempotent for the binaries, but always resets the runtime extract
 * directories (see `resetExtractDirs`).
 */
export async function ensureNativesExtracted(versionId: string, json: VersionJson): Promise<number> {
  const nativesDir = versionNativesDir(versionId)
  const javaDir = join(nativesDir, 'java')
  await ensureDir(nativesDir)
  const jars = nativeJars(json)
  for (const sub of ['java', 'lwjgl', 'jna', 'netty']) {
    await ensureDir(join(nativesDir, sub))
  }
  await resetExtractDirs(nativesDir)
  if (jars.length === 0) return 0

  const markerPath = join(nativesDir, '.cmc-natives')
  const signature = jars.map((p) => p.slice(p.lastIndexOf('\\') + 1)).join('|')
  const previous = await readJson<string>(markerPath, '')
  const probe = process.platform === 'win32' ? 'lwjgl.dll' : process.platform === 'darwin' ? 'liblwjgl.dylib' : 'liblwjgl.so'
  if (previous === signature && exists(join(javaDir, probe))) return 0

  let extracted = 0
  for (const jar of jars) {
    try {
      extracted += await extractNativeBinaries(jar, javaDir)
      // Legacy versions point java.library.path straight at <natives>.
      extracted += await extractNativeBinaries(jar, nativesDir)
    } catch (error) {
      log('natives', `extract failed for ${jar}: ${String(error)}`)
    }
  }
  await writeJson(markerPath, signature)
  log('natives', `extracted ${extracted} native file(s) into ${javaDir}`)
  return extracted
}

export function markerFile(id: string): string {
  return join(versionDir(id), 'install.json')
}

/**
 * Turn whatever the user typed into a folder-safe version name.
 *
 * Windows forbids `<>:"/\|?*` and control characters in file names, and a name
 * ending in a dot/space silently breaks `mkdir`. Empty results fall back to the
 * caller's default id.
 */
export function sanitizeVersionName(raw: string): string {
  return raw
    .replace(/[<>:"/\\|?*\u0000-\u001f]/g, '_')
    .replace(/[. ]+$/, '')
    .trim()
    .slice(0, 64)
}

/** `名字` → `名字`, `名字 (2)`, `名字 (3)` … the first folder that does not exist yet. */
export function uniqueVersionId(base: string): string {
  if (!exists(versionDir(base))) return base
  for (let n = 2; n < 100; n += 1) {
    const candidate = `${base} (${n})`
    if (!exists(versionDir(candidate))) return candidate
  }
  return `${base} (${Date.now()})`
}

export async function isInstalled(id: string): Promise<boolean> {
  return exists(markerFile(id))
}

function emit(
  onProgress: InstallOptions['onProgress'],
  phase: ProgressPhase,
  done: number,
  total: number,
  current: string,
  bytes?: { done: number; total: number }
): void {
  onProgress?.({
    phase,
    done,
    total,
    bytesDone: bytes?.done ?? 0,
    bytesTotal: bytes?.total ?? 0,
    current
  })
}

/** Absolute cache path for a library artifact. */
export function libraryPath(relPath: string): string {
  return join(getPaths().librariesDir, relPath)
}

function clientJarPath(id: string): string {
  return join(versionDir(id), `${id}.jar`)
}

/**
 * Download everything a vanilla version needs: client jar, libraries, natives,
 * assets. Files already present and matching sha1 are skipped, which makes the
 * same routine usable for "verify/repair".
 */
export async function installVanilla(versionId: string, options: InstallOptions = {}): Promise<InstallResult> {
  const mode: SourceMode = options.mode ?? 'official-first'
  const onProgress = options.onProgress
  const ctx = currentContext()
  // A custom version name means "this folder is a copy of another version".
  const sourceId = options.aliasOf ?? versionId

  emit(onProgress, 'version', 0, 1, sourceId)
  const sourceJson = await resolveVersion(sourceId, mode)
  const json: VersionJson = sourceJson.id === versionId ? sourceJson : { ...sourceJson, id: versionId }
  await saveVersionJson(json)
  await ensureDir(versionDir(versionId))

  // --- client jar -------------------------------------------------------
  const client = json.downloads?.client
  if (!client) throw new Error(`${versionId} 缺少 client 下载信息，可能是非常规版本`)
  emit(onProgress, 'client', 0, 1, `${versionId}.jar`)
  const clientResult = await downloadMany(
    [
      {
        urls: vanillaCandidates(client.url, mode),
        dest: clientJarPath(versionId),
        sha1: client.sha1,
        size: client.size,
        label: `${versionId}.jar`
      }
    ],
    { concurrency: 1, signal: options.signal }
  )
  if (clientResult.failed.length) {
    throw new Error(`客户端 jar 下载失败: ${clientResult.failed[0].error.message}`)
  }

  // --- libraries --------------------------------------------------------
  const resolved = resolveLibraries(json.libraries ?? [], ctx)
  const jarLibs = resolved.filter((l) => l.kind === 'jar')
  const nativeLibs = resolved.filter((l) => l.kind === 'native')

  emit(onProgress, 'libraries', 0, jarLibs.length, 'libraries')
  const libTasks: DownloadTask[] = jarLibs.map((lib) => ({
    urls: downloadUrls(lib, mode),
    dest: libraryPath(lib.download.path),
    sha1: lib.download.sha1 || undefined,
    size: lib.download.size || undefined,
    label: lib.name
  }))
  const libResult = await downloadMany(libTasks, {
    concurrency: 12,
    signal: options.signal,
    onProgress: (done, total, bytesDone, bytesTotal, label) =>
      emit(onProgress, 'libraries', done, total, label, { done: bytesDone, total: bytesTotal })
  })
  if (libResult.failed.length) {
    log('install', `${libResult.failed.length} librar(ies) failed, first: ${libResult.failed[0].task.label}`)
  }

  // --- natives ----------------------------------------------------------
  emit(onProgress, 'natives', 0, nativeLibs.length, 'natives')
  const nativesDir = versionNativesDir(versionId)
  for (const lib of nativeLibs) {
    try {
      await extractNativeJar(libraryPath(lib.download.path), nativesDir, lib.excludes)
    } catch (error) {
      log('install', `native extract failed for ${lib.name}: ${String(error)}`)
    }
  }
  await ensureNativesExtracted(versionId, json)

  // --- assets -----------------------------------------------------------
  emit(onProgress, 'assets', 0, 1, 'asset index')
  const { indexId, index } = await ensureAssetIndex(json)
  const assetResult = await downloadAssets(
    index,
    (done, total) => emit(onProgress, 'assets', done, total, `assets (${indexId})`),
    options.signal
  )
  emit(onProgress, 'assets', assetResult.total, assetResult.total, `assets (${indexId})`)

  const marker: InstalledMarker = {
    versionId,
    installedAt: new Date().toISOString(),
    mainClass: json.mainClass ?? 'net.minecraft.client.main.Main',
    requiredJavaMajor: json.javaVersion?.majorVersion ?? 8
  }
  if (options.mcVersion) marker.mcVersion = options.mcVersion
  if (options.loader !== undefined) marker.loader = options.loader
  await writeJson(markerFile(versionId), marker)

  emit(onProgress, 'done', 1, 1, versionId)
  log('install', `installed ${versionId} (libs=${jarLibs.length}, natives=${nativeLibs.length}, assets=${assetResult.total})`)

  return {
    versionId,
    mainClass: marker.mainClass,
    requiredJavaMajor: marker.requiredJavaMajor,
    libraries: jarLibs.length,
    natives: nativeLibs.length,
    assets: assetResult.total,
    assetFailures: assetResult.failed.length
  }
}

export async function readMarker(id: string): Promise<InstalledMarker | null> {
  return readJson<InstalledMarker | null>(markerFile(id), null)
}

export interface LoaderInstallRequest {
  /** Vanilla version the loader is attached to. */
  mcVersion: string
  type: LoaderType
  /** Loader build, e.g. `0.19.3` for Fabric. */
  version: string
  /** Optional player-facing version name, used as the folder name (`落幕曲`). */
  name?: string
  mode?: SourceMode
  onProgress?: (p: Progress) => void
  signal?: AbortSignal
}

/**
 * One-click Fabric / Quilt install.
 *
 * Their metadata service hands back an already merged version JSON that only
 * *inherits* the vanilla one (`inheritsFrom`), so the launcher writes both files
 * and then runs the normal vanilla pipeline against the combined document:
 * client jar, shared libraries (Fabric's maven artifacts included), natives and
 * assets. Forge / NeoForge ship an installer jar instead and need P2-c.
 */
/**
 * Forge / NeoForge have no metadata endpoint: the only supported way to get a
 * launchable version JSON is running their official installer jar, which
 * writes `versions/<its-own-id>/` and libraries straight into `.minecraft`.
 *
 * We therefore adopt whatever version directory the installer produced (the id
 * differs per loader — Forge uses `<mc>-forge-<build>`, NeoForge uses
 * `neoforge-<build>`), optionally rename it to the user's custom name, and then
 * let `installVanilla` fill in the vanilla jar, assets and the install marker.
 */
async function installForgeLike(
  request: LoaderInstallRequest & { type: Extract<LoaderType, 'forge' | 'neoforge'> }
): Promise<InstallResult> {
  const { mcVersion, type, version } = request
  const mode: SourceMode = request.mode ?? 'official-first'
  const before = await listVersionIds()

  // The installer itself runs on any modern JVM, but the parent version JSON
  // tells us which Java the game will need anyway, so reuse it.
  emit(request.onProgress, 'prepare', 0, 2, `Java for Minecraft ${mcVersion}`)
  const parent = await resolveVersion(mcVersion, mode)
  const javaMajor = parent.javaVersion?.majorVersion ?? 17
  const javaPath = await ensureJava(javaMajor)
  emit(request.onProgress, 'prepare', 2, 2, `Java ${javaMajor}`)

  await runInstaller({
    mcVersion,
    type,
    version,
    javaPath,
    onProgress: request.onProgress,
    signal: request.signal,
    onLog: (line) => log('installer', line)
  })

  const installed = await detectInstalledVersion(mcVersion, type, before)
  if (!installed) {
    throw new Error('安装器没有生成版本 JSON，详情见 .minecraft/logs/installer-*.log')
  }

  const base = request.name
    ? sanitizeVersionName(request.name)
    : sanitizeVersionName(defaultVersionName(mcVersion, type, version))
  const desired = uniqueVersionId(base)
  let id = installed
  if (desired !== installed) {
    try {
      await renameVersion(installed, desired)
      id = desired
    } catch (error) {
      // Renaming is cosmetic: the version id only has to be unique. If Windows
      // keeps the freshly written files locked, keep the installer's own id and
      // let the instance metadata carry the user's display name instead.
      log('install', `rename skipped (${String(error)}); keeping ${installed}`)
    }
  }
  log('install', `installer produced ${installed} -> using ${id}`)

  return installVanilla(id, {
    mode,
    onProgress: request.onProgress,
    signal: request.signal,
    mcVersion,
    loader: { type, version }
  })
}

export async function installLoader(request: LoaderInstallRequest): Promise<InstallResult> {
  const { mcVersion, type, version } = request
  if (type === 'forge' || type === 'neoforge') {
    return installForgeLike({ ...request, type })
  }
  if (type !== 'fabric' && type !== 'quilt') {
    throw new Error(`未知的加载器类型：${type}`)
  }
  const mode: SourceMode = request.mode ?? 'official-first'
  // Empty name falls back to the PCL-style default (`26.3-Fabric 0.20.1`), which
  // also keeps two loaders on one Minecraft version from overwriting each other.
  const base = request.name
    ? sanitizeVersionName(request.name)
    : sanitizeVersionName(defaultVersionName(mcVersion, type, version))
  const id = uniqueVersionId(base)

  // The loader JSON inherits from vanilla: persist the parent so `inheritsFrom`
  // resolves locally instead of hitting the network on every launch.
  emit(request.onProgress, 'version', 0, 2, `Minecraft ${mcVersion}`)
  const parent = await resolveVersion(mcVersion, mode)
  await saveVersionJson({ ...parent, id: mcVersion })
  emit(request.onProgress, 'version', 1, 2, id)

  const profile = await loaderProfile(type, mcVersion, version)
  await ensureDir(versionDir(id))
  await writeJson(join(versionDir(id), `${id}.json`), { ...profile, id })
  log('install', `loader profile ${type}:${version} on ${mcVersion} -> ${id}`)

  return installVanilla(id, {
    mode,
    onProgress: request.onProgress,
    signal: request.signal,
    mcVersion,
    loader: { type, version }
  })
}function libExcludes(lib: ResolvedLibrary): string[] | undefined {
  return lib.kind === 'native' ? lib.excludes : undefined
}

/** Ordered candidate URLs for one library jar (official first, mirror fallback). */
function downloadUrls(lib: ResolvedLibrary, mode: SourceMode): string[] {
  const fallback = `${'https://libraries.minecraft.net'}/${lib.download.path}`
  const primary = lib.download.url || fallback
  return vanillaCandidates(primary, mode)
}

export function clientJarFor(id: string): string {
  return clientJarPath(id)
}




