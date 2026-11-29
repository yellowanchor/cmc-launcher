/**
 * Thin Modrinth client for the resource centre (P3).
 *
 * Everything here is read-only and dependency-free: Modrinth has no API key
 * requirement, unlike CurseForge, so it is the primary catalogue. Requests are
 * kept to a minimum — one search call, one version call per project, and one
 * bulk call for dependency versions.
 */
import type {
  ContentDependency,
  ContentHit,
  ContentKind,
  ContentProject,
  ContentSearchResult,
  ContentVersion
} from '@shared/types'
import { log } from '../util/log'

const API = 'https://api.modrinth.com/v2'
const USER_AGENT = 'CMC-Launcher/0.1 (github.com/yellowanchor/cmc-launcher)'

/** Modrinth project_type values for the categories shown in the UI. */
const PROJECT_TYPE: Record<ContentKind, string> = {
  mod: 'mod',
  modpack: 'modpack',
  resourcepack: 'resourcepack',
  shader: 'shader',
  datapack: 'datapack'
}

/** Modrinth loader tag for our loader ids. */
export function modrinthLoader(loader: string): string | null {
  switch (loader) {
    case 'fabric':
    case 'quilt':
    case 'forge':
    case 'neoforge':
      return loader
    case 'vanilla':
      return null
    default:
      return null
  }
}

async function getJson<T>(path: string, timeoutMs = 20000): Promise<T> {
  const res = await fetch(`${API}${path}`, {
    headers: { 'user-agent': USER_AGENT },
    signal: AbortSignal.timeout(timeoutMs)
  })
  if (!res.ok) throw new Error(`HTTP ${res.status} for ${path}`)
  return (await res.json()) as T
}

async function postJson<T>(path: string, body: unknown, timeoutMs = 20000): Promise<T> {
  const res = await fetch(`${API}${path}`, {
    method: 'POST',
    headers: { 'content-type': 'application/json', 'user-agent': USER_AGENT },
    body: JSON.stringify(body),
    signal: AbortSignal.timeout(timeoutMs)
  })
  if (!res.ok) throw new Error(`HTTP ${res.status} for ${path}`)
  return (await res.json()) as T
}

interface RawHit {
  project_id: string
  slug: string
  title: string
  description: string
  icon_url: string | null
  downloads: number
  follows: number
  categories: string[]
  project_type: string
  versions?: string[]
  date_modified?: string
  latest_version?: string
  author?: string
}

interface RawSearch {
  hits: RawHit[]
  total_hits: number
  offset: number
  limit: number
}

interface RawVersion {
  id: string
  project_id: string
  name: string
  version_number: string
  version_type: string
  game_versions: string[]
  loaders: string[]
  downloads: number
  date_published: string
  changelog?: string | null
  dependencies: { version_id: string | null; project_id: string | null; dependency_type: string }[]
  files: {
    hashes: { sha1?: string; sha512?: string }
    url: string
    filename: string
    size: number
    primary: boolean
  }[]
}

interface RawProject {
  id: string
  slug: string
  title: string
  description: string
  body: string
  icon_url: string | null
  downloads: number
  follows: number
  categories: string[]
  project_type: string
  source_url?: string | null
  loaders?: string[]
  game_versions?: string[]
  updated?: string
  published?: string
}

/** Loader tags live in the same `categories` list as content tags on Modrinth. */
const LOADER_TAGS = new Set(['fabric', 'quilt', 'forge', 'neoforge', 'liteloader', 'rift', 'modloader'])

/** `26.3` > `1.21.10` > `1.21.4`; pre-releases sort after the matching release. */
export function compareMcVersions(a: string, b: string): number {
  const numbers = (value: string): number[] =>
    value
      .split('-')[0]
      .split('.')
      .map((part) => Number.parseInt(part, 10))
      .filter((part) => Number.isFinite(part))
  const left = numbers(a)
  const right = numbers(b)
  for (let i = 0; i < Math.max(left.length, right.length); i++) {
    const diff = (right[i] ?? 0) - (left[i] ?? 0)
    if (diff !== 0) return diff
  }
  // Same numeric version: a plain release (`26.3`) wins over `26.3-rc-1`.
  const prerelease = (value: string): number => (value.includes('-') ? 1 : 0)
  return prerelease(a) - prerelease(b)
}

function toHit(raw: RawHit | RawProject): ContentHit {
  const id = 'project_id' in raw ? raw.project_id : raw.id
  const categories = raw.categories ?? []
  const project = 'loaders' in raw ? raw : null
  const loaders = project?.loaders?.length
    ? project.loaders.filter((loader) => LOADER_TAGS.has(loader))
    : categories.filter((tag) => LOADER_TAGS.has(tag))
  const searchHit = 'versions' in raw ? raw : null
  const mcVersions = [
    ...new Set([...(searchHit?.versions ?? []), ...(project?.game_versions ?? [])])
  ].sort(compareMcVersions)
  return {
    id,
    slug: raw.slug,
    title: raw.title,
    description: raw.description,
    iconUrl: raw.icon_url ?? null,
    downloads: raw.downloads ?? 0,
    follows: raw.follows ?? 0,
    categories,
    loaders: [...new Set(loaders)],
    mcVersions,
    updated: ('date_modified' in raw ? raw.date_modified : project?.updated) ?? '',
    kind: (raw.project_type as ContentKind) ?? 'mod',
    source: 'modrinth'
  }
}

function toDependency(raw: { version_id: string | null; project_id: string | null; dependency_type: string }): ContentDependency {
  const kind =
    raw.dependency_type === 'required' ||
    raw.dependency_type === 'optional' ||
    raw.dependency_type === 'incompatible' ||
    raw.dependency_type === 'embedded'
      ? raw.dependency_type
      : 'optional'
  return { projectId: raw.project_id, versionId: raw.version_id, kind }
}

function toVersion(raw: RawVersion): ContentVersion {
  const file = raw.files.find((entry) => entry.primary) ?? raw.files[0]
  return {
    id: raw.id,
    projectId: raw.project_id,
    name: raw.name,
    versionNumber: raw.version_number,
    releaseType: raw.version_type,
    gameVersions: raw.game_versions,
    loaders: raw.loaders,
    downloads: raw.downloads,
    datePublished: raw.date_published,
    changelog: raw.changelog ?? null,
    fileName: file?.filename ?? `${raw.version_number}.jar`,
    fileUrl: file?.url ?? '',
    fileSize: file?.size ?? 0,
    sha1: file?.hashes.sha1 ?? null,
    dependencies: (raw.dependencies ?? []).map(toDependency)
  }
}

/** Modrinth wants `facets` as a JSON array of arrays of plain strings, e.g.
 *  `[["project_type:mod"],["versions:1.21.4"],["categories:fabric"]]`. */
function facet(values: string[]): string[] {
  return values.length > 0 ? values : []
}

export async function searchContent(input: {
  kind: ContentKind
  query?: string
  mcVersion?: string
  loader?: string
  category?: string
  limit?: number
  offset?: number
  sortBy?: 'relevance' | 'downloads' | 'newest' | 'updated'
}): Promise<ContentSearchResult> {
  const facets: string[][] = [facet([`project_type:${PROJECT_TYPE[input.kind]}`])]
  if (input.mcVersion) facets.push(facet([`versions:${input.mcVersion}`]))
  const loader = input.loader ? modrinthLoader(input.loader) : null
  // Datapacks and resource packs are loader-agnostic on Modrinth.
  if (loader && (input.kind === 'mod' || input.kind === 'modpack')) facets.push(facet([`categories:${loader}`]))
  if (input.category) facets.push(facet([`categories:${input.category}`]))

  const params = new URLSearchParams({
    query: input.query?.trim() ?? '',
    limit: String(Math.min(Math.max(input.limit ?? 20, 1), 50)),
    offset: String(Math.max(input.offset ?? 0, 0)),
    index: input.sortBy ?? 'relevance'
  })
  if (facets.length > 0) params.set('facets', JSON.stringify(facets))

  const raw = await getJson<RawSearch>(`/search?${params.toString()}`)
  return {
    hits: raw.hits.map(toHit),
    total: raw.total_hits,
    offset: raw.offset,
    limit: raw.limit
  }
}

export async function fetchProject(idOrSlug: string): Promise<ContentProject> {
  const raw = await getJson<RawProject>(`/project/${encodeURIComponent(idOrSlug)}`)
  return {
    ...toHit(raw),
    body: raw.body ?? '',
    sourceUrl: raw.source_url ?? null,
    published: raw.published ?? ''
  }
}

/** Versions of one project, newest first, filtered by MC version / loader. */
export async function fetchVersions(
  projectId: string,
  filter: { mcVersion?: string; loader?: string } = {}
): Promise<ContentVersion[]> {
  const params = new URLSearchParams()
  if (filter.mcVersion) params.set('game_versions', JSON.stringify([filter.mcVersion]))
  const loader = filter.loader ? modrinthLoader(filter.loader) : null
  if (loader) params.set('loaders', JSON.stringify([loader]))
  const query = params.toString()
  const raw = await getJson<RawVersion[]>(
    `/project/${encodeURIComponent(projectId)}/version${query ? `?${query}` : ''}`
  )
  return raw.map(toVersion)
}

export async function fetchVersionsByIds(ids: string[]): Promise<ContentVersion[]> {
  if (ids.length === 0) return []
  // Modrinth's bulk version lookup is a GET with a JSON-encoded `ids` query.
  const raw = await getJson<RawVersion[]>(`/versions?ids=${encodeURIComponent(JSON.stringify(ids))}`)
  return raw.map(toVersion)
}

/** A root version plus every required dependency resolved to a concrete file. */
export interface InstallPlanItem {
  projectId: string
  slug: string | null
  title: string
  versionId: string
  versionNumber: string
  fileName: string
  url: string
  size: number
  sha1: string | null
  /** False for the project the user actually clicked. */
  dependency: boolean
}

export interface InstallPlan {
  root: InstallPlanItem
  dependencies: InstallPlanItem[]
  /** Required dependencies that could not be resolved (e.g. no build for this MC version). */
  unresolved: { projectId: string; title: string; reason: string }[]
}

function planItem(
  version: ContentVersion,
  hit: { slug: string | null; title: string },
  dependency: boolean
): InstallPlanItem {
  return {
    projectId: version.projectId,
    slug: hit.slug,
    title: hit.title,
    versionId: version.id,
    versionNumber: version.versionNumber,
    fileName: version.fileName,
    url: version.fileUrl,
    size: version.fileSize,
    sha1: version.sha1,
    dependency
  }
}

/**
 * Resolve `version` and its **required** dependencies into a downloadable plan.
 * Optional / embedded / incompatible dependencies are deliberately ignored: PCL
 * also leaves them to the user.
 */
export async function buildInstallPlan(version: ContentVersion, options: { mcVersion: string; loader: string }): Promise<InstallPlan> {
  const rootProject = await fetchProject(version.projectId).catch(() => null)
  const root = planItem(version, { slug: rootProject?.slug ?? null, title: rootProject?.title ?? version.name }, false)

  const required = version.dependencies.filter(
    (dep) => dep.kind === 'required' && dep.projectId && dep.projectId !== version.projectId
  )
  const dependencies: InstallPlanItem[] = []
  const unresolved: InstallPlan['unresolved'] = []
  const seen = new Set<string>([version.projectId])

  for (const dep of required) {
    const projectId = dep.projectId as string
    if (seen.has(projectId)) continue
    seen.add(projectId)
    try {
      let candidate: ContentVersion | undefined
      if (dep.versionId) {
        const [pinned] = await fetchVersionsByIds([dep.versionId])
        candidate = pinned
      }
      if (!candidate) {
        const versions = await fetchVersions(projectId, { mcVersion: options.mcVersion, loader: options.loader })
        candidate = versions[0]
      }
      if (!candidate || !candidate.fileUrl) {
        const project = await fetchProject(projectId).catch(() => null)
        unresolved.push({
          projectId,
          title: project?.title ?? projectId,
          reason: `没有找到支持 Minecraft ${options.mcVersion} 的版本`
        })
        continue
      }
      const project = await fetchProject(projectId).catch(() => null)
      dependencies.push(planItem(candidate, { slug: project?.slug ?? null, title: project?.title ?? candidate.name }, true))
    } catch (error) {
      log('mods', `dependency ${projectId} failed: ${String(error)}`)
      unresolved.push({ projectId, title: projectId, reason: String(error) })
    }
  }

  log('mods', `install plan: 1 root + ${dependencies.length} dependency(ies), ${unresolved.length} unresolved`)
  return { root, dependencies, unresolved }
}
