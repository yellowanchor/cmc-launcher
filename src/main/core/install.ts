import { join } from 'node:path'
import type { Progress, ProgressPhase } from '@shared/types'
import { getPaths } from '../paths'
import { downloadMany, type DownloadTask } from '../net/download'
import { SourceMode, vanillaCandidates } from '../net/urls'
import { currentContext } from './rules'
import { resolveLibraries, type ResolvedLibrary } from './maven'
import { resolveVersion, saveVersionJson, type VersionJson } from './version'
import { downloadAssets, ensureAssetIndex } from './assets'
import { extractNativeJar } from './natives'
import { ensureDir, exists, readJson, writeJson } from '../util/fsx'
import { log } from '../util/log'

export interface InstallOptions {
  mode?: SourceMode
  onProgress?: (p: Progress) => void
  signal?: AbortSignal
  /** Re-download even when local files already exist. */
  verify?: boolean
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
}

export function versionDir(id: string): string {
  return join(getPaths().versionsDir, id)
}

export function versionNativesDir(id: string): string {
  return join(versionDir(id), 'natives')
}

export function markerFile(id: string): string {
  return join(versionDir(id), 'install.json')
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

  emit(onProgress, 'version', 0, 1, versionId)
  const json = await resolveVersion(versionId, mode)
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

function libExcludes(lib: ResolvedLibrary): string[] | undefined {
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
