import { join } from 'node:path'
import { fetchJson, fetchText } from '../net/download'
import { ENDPOINTS, SourceMode, versionJsonCandidates } from '../net/urls'
import { getPaths } from '../paths'
import { readJson, writeJson } from '../util/fsx'
import type { Library } from './maven'
import { libraryKey } from './maven'
import type { Rule } from './rules'

export type ArgEntry = string | { rules?: Rule[]; value: string | string[] }

export interface VersionJson {
  id: string
  type?: string
  mainClass?: string
  assets?: string
  assetIndex?: { id: string; sha1?: string; size?: number; totalSize?: number; url: string }
  downloads?: {
    client?: { sha1: string; size: number; url: string }
    server?: { sha1: string; size: number; url: string }
  }
  libraries?: Library[]
  arguments?: { game?: ArgEntry[]; jvm?: ArgEntry[] }
  minecraftArguments?: string
  javaVersion?: { component: string; majorVersion: number }
  inheritsFrom?: string
  logging?: unknown
  releaseTime?: string
  complianceLevel?: number
  minimumLauncherVersion?: number
  [key: string]: unknown
}

interface ManifestEntry {
  id: string
  type: string
  url: string
  sha1: string
  releaseTime: string
}

interface ManifestFile {
  latest: { release: string; snapshot: string }
  versions: ManifestEntry[]
}

const MANIFEST_TTL_MS = 5 * 60 * 1000
let manifestCache: { fetchedAt: number; data: ManifestFile } | null = null

export async function fetchManifest(mode: SourceMode = 'official-first'): Promise<ManifestFile> {
  const paths = getPaths()
  const cacheFile = join(paths.versionsDir, 'version_manifest_v2.json')
  if (manifestCache && Date.now() - manifestCache.fetchedAt < MANIFEST_TTL_MS) return manifestCache.data

  try {
    const fresh = await fetchJson<ManifestFile>(ENDPOINTS.manifest(mode))
    manifestCache = { fetchedAt: Date.now(), data: fresh }
    // The disk cache is a convenience only: a failed write (another launcher
    // holding the file, antivirus) must not fail the whole version list.
    try {
      await writeJson(cacheFile, fresh)
    } catch {
      /* ignore cache write failures */
    }
    return fresh
  } catch (error) {
    const cached = await readJson<ManifestFile | null>(cacheFile, null)
    if (cached) {
      manifestCache = { fetchedAt: Date.now(), data: cached }
      return cached
    }
    throw error
  }
}

export function localVersionJsonPath(id: string): string {
  return join(getPaths().versionsDir, id, `${id}.json`)
}

/** Version JSON from disk if present, otherwise from Mojang (mirror-aware). */
export async function getVersionJson(id: string, mode: SourceMode = 'official-first'): Promise<VersionJson> {
  const local = await readJson<VersionJson | null>(localVersionJsonPath(id), null)
  if (local) return local

  const manifest = await fetchManifest(mode)
  const entry = manifest.versions.find((v) => v.id === id)
  if (!entry) throw new Error(`unknown version id: ${id}`)

  const json = await fetchJson<VersionJson>(versionJsonCandidates(entry.url, id, mode))
  try {
    await writeJson(localVersionJsonPath(id), json)
  } catch {
    /* cache write is best effort */
  }
  return json
}

export async function saveVersionJson(json: VersionJson): Promise<void> {
  await writeJson(localVersionJsonPath(json.id), json)
}

function mergeArguments(
  child: VersionJson,
  parent: VersionJson
): { game: ArgEntry[]; jvm: ArgEntry[] } {
  return {
    game: [...(parent.arguments?.game ?? []), ...(child.arguments?.game ?? [])],
    jvm: [...(parent.arguments?.jvm ?? []), ...(child.arguments?.jvm ?? [])]
  }
}

function dedupeLibraries(libs: Library[]): Library[] {
  const seen = new Set<string>()
  const out: Library[] = []
  for (const lib of libs) {
    const key = libraryKey(lib.name)
    if (seen.has(key)) continue
    seen.add(key)
    out.push(lib)
  }
  return out
}

/**
 * Fold `inheritsFrom` chains (Fabric/Forge/NeoForge) into a single version.
 * Child libraries win on conflicts; arguments append parent-first so that
 * loader flags such as `--launchTarget` stay at the end.
 */
export function mergeVersions(child: VersionJson, parent: VersionJson): VersionJson {
  return {
    ...parent,
    ...child,
    inheritsFrom: undefined,
    libraries: dedupeLibraries([...(child.libraries ?? []), ...(parent.libraries ?? [])]),
    arguments: mergeArguments(child, parent),
    minecraftArguments: child.minecraftArguments ?? parent.minecraftArguments,
    assetIndex: child.assetIndex ?? parent.assetIndex,
    assets: child.assets ?? parent.assets,
    downloads: { ...(parent.downloads ?? {}), ...(child.downloads ?? {}) },
    javaVersion: child.javaVersion ?? parent.javaVersion,
    mainClass: child.mainClass ?? parent.mainClass,
    logging: child.logging ?? parent.logging
  }
}

/** Resolve the full version JSON with all parents merged in (max depth 8). */
export async function resolveVersion(id: string, mode: SourceMode = 'official-first'): Promise<VersionJson> {
  let current = await getVersionJson(id, mode)
  let depth = 0
  while (current.inheritsFrom && depth < 8) {
    const parent = await getVersionJson(current.inheritsFrom, mode)
    current = mergeVersions(current, parent)
    depth++
  }
  return current
}

export async function fetchVersionText(url: string): Promise<string> {
  return fetchText([url])
}

export type { ManifestEntry, ManifestFile }
