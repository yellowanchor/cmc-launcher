import { fetchJson, fetchText } from '../net/download'
import { BMCLAPI, LOADERS } from '../net/urls'
import type { LoaderType } from '@shared/types'
import type { VersionJson } from './version'

export interface LoaderVersion {
  type: LoaderType
  version: string
  /** `false` for beta / snapshot loader builds (Fabric & Quilt expose this). */
  stable: boolean
  /** Release timestamp when the metadata service provides one. */
  releasedAt: string | null
}

interface FabricLoaderEntry {
  loader: { version: string; stable?: boolean }
  intermediary?: { version: string }
}

interface QuiltLoaderEntry {
  loader: { version: string }
}

/**
 * NeoForge versions are `{mcMinor}.{mcPatch}.{build}` (1.21.4 → 21.4.x,
 * 1.20.6 → 20.6.x, plain 1.21 → 21.0.x).
 */
export function neoforgePrefix(mcVersion: string): string | null {
  const parts = /^(\d+)\.(\d+)(?:\.(\d+))?$/.exec(mcVersion)
  if (!parts) return null
  const minor = parts[2]
  const patch = parts[3] ?? '0'
  return `${minor}.${patch}.`
}

export function matchesNeoforge(mcVersion: string, neoforgeVersion: string): boolean {
  const prefix = neoforgePrefix(mcVersion)
  return prefix ? neoforgeVersion.startsWith(prefix) : false
}

/** Extract `<version>` entries from a maven `maven-metadata.xml` document. */
export function parseMavenVersions(xml: string): string[] {
  const found = xml.match(/<version>([^<]+)<\/version>/g) ?? []
  return found.map((tag) => tag.replace(/<\/?version>/g, '').trim()).filter(Boolean)
}

/** Newest first; stable builds float above beta ones of the same loader. */
export function sortLoaderVersions(versions: LoaderVersion[]): LoaderVersion[] {
  return [...versions].sort((a, b) => {
    if (a.stable !== b.stable) return a.stable ? -1 : 1
    return compareLoose(b.version, a.version)
  })
}

function compareLoose(a: string, b: string): number {
  const pa = a.split(/[.-]/)
  const pb = b.split(/[.-]/)
  for (let i = 0; i < Math.max(pa.length, pb.length); i += 1) {
    const na = Number(pa[i] ?? 0)
    const nb = Number(pb[i] ?? 0)
    if (Number.isFinite(na) && Number.isFinite(nb)) {
      if (na !== nb) return na - nb
    } else {
      const cmp = (pa[i] ?? '').localeCompare(pb[i] ?? '')
      if (cmp !== 0) return cmp
    }
  }
  return 0
}

async function fabricVersions(mcVersion: string): Promise<LoaderVersion[]> {
  const list = await fetchJson<FabricLoaderEntry[]>([`${LOADERS.fabricMeta}/v2/versions/loader/${mcVersion}`])
  return list.map((entry) => ({
    type: 'fabric' as const,
    version: entry.loader.version,
    stable: entry.loader.stable !== false,
    releasedAt: null
  }))
}

async function quiltVersions(mcVersion: string): Promise<LoaderVersion[]> {
  const list = await fetchJson<QuiltLoaderEntry[]>([`${LOADERS.quiltMeta}/v3/versions/loader/${mcVersion}`])
  return list.map((entry) => ({
    type: 'quilt' as const,
    version: entry.loader.version,
    // Quilt marks pre-releases in the version string rather than a flag.
    stable: !/-beta|-pre|-rc/i.test(entry.loader.version),
    releasedAt: null
  }))
}

/**
 * Forge builds from its maven metadata (`<version>1.20.1-47.2.0</version>`).
 *
 * The old BMCLAPI shortcut `/forge/minecraft/{mc}` now answers 500, and the
 * artifact is versioned `<mc>-<loader>`, so filtering the metadata prefix is
 * both cheaper and future-proof. BMCL's maven mirror is tried first because the
 * official host is flaky from mainland networks; the official URL is the fallback.
 */
async function forgeVersions(mcVersion: string): Promise<LoaderVersion[]> {
  const xml = await fetchText(
    [
      `${BMCLAPI}/maven/net/minecraftforge/forge/maven-metadata.xml`,
      `${LOADERS.forgeMaven}/net/minecraftforge/forge/maven-metadata.xml`
    ],
    20000
  )
  const prefix = `${mcVersion}-`
  return parseMavenVersions(xml)
    .filter((version) => version.startsWith(prefix))
    .map((version) => ({
      type: 'forge' as const,
      version: version.slice(prefix.length),
      stable: !/-beta|-rc/i.test(version),
      releasedAt: null
    }))
}

async function neoforgeVersions(mcVersion: string): Promise<LoaderVersion[]> {
  const xml = await fetchText(
    [
      `${BMCLAPI}/maven/net/neoforged/neoforge/maven-metadata.xml`,
      `${LOADERS.neoforgeMaven}/net/neoforged/neoforge/maven-metadata.xml`
    ],
    20000
  )
  return parseMavenVersions(xml)
    .filter((version) => matchesNeoforge(mcVersion, version))
    .map((version) => ({
      type: 'neoforge' as const,
      version,
      stable: !/-beta|-rc/i.test(version),
      releasedAt: null
    }))
}

/** Loader builds available for one Minecraft version, newest first. */
export async function listLoaderVersions(type: LoaderType, mcVersion: string): Promise<LoaderVersion[]> {
  switch (type) {
    case 'fabric':
      return sortLoaderVersions(await fabricVersions(mcVersion))
    case 'quilt':
      return sortLoaderVersions(await quiltVersions(mcVersion))
    case 'forge':
      return sortLoaderVersions(await forgeVersions(mcVersion))
    case 'neoforge':
      return sortLoaderVersions(await neoforgeVersions(mcVersion))
    default:
      return []
  }
}

/**
 * Loader version JSON, already merged onto its vanilla parent by Fabric / Quilt.
 * Forge and NeoForge need their installer jar processed instead, which the
 * installer step does separately.
 */
export async function loaderProfile(
  type: LoaderType,
  mcVersion: string,
  loaderVersion: string
): Promise<VersionJson> {
  if (type === 'fabric') {
    return fetchJson<VersionJson>([
      `${LOADERS.fabricMeta}/v2/versions/loader/${mcVersion}/${loaderVersion}/profile/json`
    ])
  }
  if (type === 'quilt') {
    return fetchJson<VersionJson>([
      `${LOADERS.quiltMeta}/v3/versions/loader/${mcVersion}/${loaderVersion}/profile/json`
    ])
  }
  throw new Error(`loader profile for ${type} requires processing its installer jar`)
}

/** Version id used for a loader install, e.g. `fabric-loader-0.16.14-1.21.4`. */
export function loaderVersionId(type: LoaderType, mcVersion: string, loaderVersion: string): string {
  return type === 'fabric' || type === 'quilt'
    ? `${type}-loader-${loaderVersion}-${mcVersion}`
    : `${mcVersion}-${type}-${loaderVersion}`
}

