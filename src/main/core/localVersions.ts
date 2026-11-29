import { readdir } from 'node:fs/promises'
import { join } from 'node:path'
import { getPaths } from '../paths'
import { exists, readJson } from '../util/fsx'
import { localVersionJsonPath } from './version'
import type { InstalledMarker } from './install'

export interface LocalVersion {
  /** Version id (= directory name), e.g. `1.21.4` or `fabric-loader-0.16.14-1.21.4`. */
  id: string
  /** Player-facing name: the version's saved instance name, else the id. */
  name: string
  /** True when the launcher finished installing every file for it. */
  installed: boolean
  mainClass: string | null
  requiredJavaMajor: number | null
  mcVersion: string
  loader: { type: string; version: string | null } | null
  /** Client jar present on disk. */
  hasJar: boolean
  installedAt: string | null
  /** Custom icon path from `<versions>/<id>/CMC/instance.json`, else `null`. */
  icon: string | null
}

/** Detect the loader from an install marker, falling back to the id pattern. */
export function detectLoader(
  id: string,
  marker: InstalledMarker | null
): { type: string; version: string | null } | null {
  if (marker?.loader?.type && marker.loader.type !== 'vanilla') {
    return { type: marker.loader.type, version: marker.loader.version }
  }
  const patterns: [RegExp, string][] = [
    [/^fabric-loader-(.+?)-(\d+\.\d+(?:\.\d+)?(?:-snapshot-\d+)?)$/i, 'fabric'],
    [/^quilt-loader-(.+?)-(\d+\.\d+(?:\.\d+)?(?:-snapshot-\d+)?)$/i, 'quilt'],
    [/^(.+?)-forge-(.+)$/i, 'forge'],
    [/^(.+?)-neoforge-(.+)$/i, 'neoforge']
  ]
  for (const [pattern, type] of patterns) {
    const match = pattern.exec(id)
    if (match) {
      const loaderVersion = type === 'fabric' || type === 'quilt' ? match[1] : match[2]
      return { type, version: loaderVersion }
    }
  }
  if (marker?.loader?.type === 'vanilla') return null
  // Plain Minecraft versions look like `1.21.4` or `26.3`.
  return null
}

/** Minecraft version that owns a loader install (`fabric-loader-0.16.14-1.21.4` → `1.21.4`). */
export function baseMcVersion(id: string, marker: InstalledMarker | null): string {
  if (marker?.mcVersion) return marker.mcVersion
  const loader = detectLoader(id, marker)
  if (!loader) return id
  const patterns: [RegExp, string][] = [
    [/^fabric-loader-(.+?)-(.+)$/i, 'tail'],
    [/^quilt-loader-(.+?)-(.+)$/i, 'tail'],
    [/^(.+?)-forge-.+$/i, 'head'],
    [/^(.+?)-neoforge-.+$/i, 'head']
  ]
  for (const [pattern, side] of patterns) {
    const match = pattern.exec(id)
    if (!match) continue
    return side === 'tail' ? match[2] : match[1]
  }
  return id
}

/**
 * Every version directory under `<启动器目录>/.minecraft/versions`, i.e. what the user
 * can launch right now. The launcher deliberately does not list remote versions
 * on the home screen (downloads live on their own page).
 */
export async function listLocalVersions(): Promise<LocalVersion[]> {
  const dir = getPaths().versionsDir
  let entries: string[] = []
  try {
    entries = await readdir(dir, { withFileTypes: true }).then((list) =>
      list.filter((entry) => entry.isDirectory()).map((entry) => entry.name)
    )
  } catch {
    return []
  }

  const versions: LocalVersion[] = []
  for (const id of entries) {
    const jsonPath = localVersionJsonPath(id)
    if (!exists(jsonPath)) continue
    const marker = await readJson<InstalledMarker | null>(join(dir, id, 'install.json'), null)
    const json = await readJson<{ mainClass?: string; javaVersion?: { majorVersion?: number } } | null>(
      jsonPath,
      null
    )
    // A version folder is also an instance, so its saved name wins (PCL shows
    // the pack name here too, e.g. "落幕曲 Minecraft 1.20.1").
    const meta = await readJson<{ name?: string; icon?: string | null } | null>(
      join(dir, id, 'CMC', 'instance.json'),
      null
    )
    versions.push({
      id,
      name: meta?.name?.trim() || id,
      installed: !!marker,
      mainClass: marker?.mainClass ?? json?.mainClass ?? null,
      requiredJavaMajor: marker?.requiredJavaMajor ?? json?.javaVersion?.majorVersion ?? null,
      mcVersion: baseMcVersion(id, marker),
      loader: detectLoader(id, marker),
      hasJar: exists(join(dir, id, `${id}.jar`)),
      installedAt: marker?.installedAt ?? null,
      icon: meta?.icon ?? null
    })
  }

  // Newest Minecraft version first; uninstalled leftovers sink to the bottom.
  return versions.sort((a, b) => {
    if (a.installed !== b.installed) return a.installed ? -1 : 1
    return compareVersionsDesc(a.mcVersion, b.mcVersion)
  })
}

function compareVersionsDesc(a: string, b: string): number {
  const pa = a.split(/[.-]/)
  const pb = b.split(/[.-]/)
  for (let i = 0; i < Math.max(pa.length, pb.length); i += 1) {
    const na = Number(pa[i])
    const nb = Number(pb[i])
    if (Number.isFinite(na) && Number.isFinite(nb) && na !== nb) return nb - na
    if (!Number.isFinite(na) && !Number.isFinite(nb)) {
      const cmp = (pb[i] ?? '').localeCompare(pa[i] ?? '')
      if (cmp !== 0) return cmp
    }
  }
  return 0
}

