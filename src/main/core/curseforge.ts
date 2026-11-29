/**
 * CurseForge catalogue client (P3 / item I).
 *
 * CurseForge's "Core" API needs an `x-api-key` that every user has to create
 * for themselves in the CurseForge for Studios console, so the key lives in
 * `settings.curseForgeKey` and this module refuses to run without it. Ids are
 * prefixed with `cf:` everywhere they leave this module, which keeps the
 * renderer/UI agnostic and lets the install pipeline tell both catalogues apart
 * without extra fields.
 *
 * Quirks handled here:
 *  - search hits only carry `latestFilesIndexes`, not a full file list;
 *  - file `downloadUrl` is null when the author disabled third-party
 *    downloads — the caller must surface that instead of silently failing;
 *  - dependencies are numeric ids with a relation type (3 = required).
 */
import type {
  ContentDependency,
  ContentHit,
  ContentKind,
  ContentProject,
  ContentSearchResult,
  ContentVersion
} from '@shared/types'
import { createHash } from 'node:crypto'
import { readdir, readFile, stat, unlink, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import { getPaths } from '../paths'
import { loadSettings } from '../store/settings'
import { log } from '../util/log'

const API = 'https://api.curseforge.com/v1'
const GAME_ID = 432
const USER_AGENT = 'CMC-Launcher/0.1 (github.com/yellowanchor/cmc-launcher)'

/** Fallback class ids; refreshed from `/categories` when that call succeeds. */
const DEFAULT_CLASS: Partial<Record<ContentKind, number>> = {
  mod: 6,
  modpack: 4471,
  resourcepack: 12,
  shader: 6552
}

const CLASS_NAME: Record<ContentKind, RegExp> = {
  mod: /^mods$/i,
  modpack: /^modpacks$/i,
  resourcepack: /^(resource packs|texture packs)$/i,
  shader: /^shaders$/i,
  datapack: /^datapacks$/i
}

/** CurseForge modLoaderType ids. */
const LOADER_TYPE: Record<string, number> = {
  forge: 1,
  fabric: 4,
  quilt: 5,
  neoforge: 6
}

const SORT_FIELD: Record<string, number> = {
  relevance: 2, // popularity — the closest thing to relevance for an empty query
  downloads: 6,
  newest: 11, // released date
  updated: 3
}

export function isCurseId(id: string): boolean {
  return id.startsWith('cf:')
}

function bareId(idOrSlug: string): string {
  return idOrSlug.startsWith('cf:') ? idOrSlug.slice(3) : idOrSlug
}

async function apiKey(): Promise<string> {
  const settings = await loadSettings()
  const key = settings.curseForgeKey?.trim() ?? ''
  if (!key) {
    throw new Error('还没有填写 CurseForge API Key（设置 → 社区资源）')
  }
  return key
}

/**
 * CurseForge hands every account roughly 5000 API calls per day, so a launcher
 * must not spend one request per keystroke. Three layers keep the budget low:
 *
 *  1. in-memory cache (same session, instant);
 *  2. on-disk cache in `CMC/cache/curseforge`, so restarts reuse it;
 *  3. single-flight + a 3-slot queue, so a burst of pages dedupes to one call.
 *
 * Search results are cached for 10 minutes, everything else for 6 hours —
 * file lists and project details barely change, while "newest" should refresh.
 */
const CACHE_DIR = 'curseforge'
const memory = new Map<string, { at: number; data: unknown }>()
const inflight = new Map<string, Promise<unknown>>()

function ttlFor(path: string): number {
  if (path.includes('/mods/search')) return 10 * 60 * 1000
  if (path.includes('/categories')) return 6 * 60 * 60 * 1000
  return 6 * 60 * 60 * 1000
}

function cacheFile(path: string): string {
  const hash = createHash('sha1').update(path).digest('hex')
  return join(getPaths().cacheDir, CACHE_DIR, `${hash}.json`)
}

async function readDisk<T>(path: string): Promise<T | null> {
  try {
    const file = cacheFile(path)
    const info = await stat(file)
    if (Date.now() - info.mtimeMs > ttlFor(path)) return null
    const raw = JSON.parse(await readFile(file, 'utf8')) as { path: string; data: T }
    return raw.path === path ? raw.data : null
  } catch {
    return null
  }
}

async function writeDisk(path: string, data: unknown): Promise<void> {
  try {
    const dir = join(getPaths().cacheDir, CACHE_DIR)
    const file = cacheFile(path)
    await writeFile(file, JSON.stringify({ path, data }), 'utf8')
    // Keep the folder from growing without bound; drop expired entries lazily.
    for (const name of await readdir(dir)) {
      const full = join(dir, name)
      const info = await stat(full).catch(() => null)
      if (info && Date.now() - info.mtimeMs > 7 * 24 * 60 * 60 * 1000) {
        await unlink(full).catch(() => undefined)
      }
    }
  } catch {
    // A read-only cache must not break search.
  }
}

/** Simple fair queue: at most 3 CurseForge requests in flight. */
let active = 0
const waiting: (() => void)[] = []
async function acquire(): Promise<void> {
  if (active < 3) {
    active++
    return
  }
  await new Promise<void>((resolve) => waiting.push(resolve))
  active++
}
function release(): void {
  active--
  waiting.shift()?.()
}

async function request<T>(path: string, timeoutMs: number): Promise<T> {
  const key = await apiKey()
  await acquire()
  try {
    const res = await fetch(`${API}${path}`, {
      headers: {
        // The public Core API expects `x-api-key`; the newer Studios console
        // hands out `cfc_pat_…` personal tokens that are sent as
        // `Authorization: Key …`. Send both so either credential works, and a
        // stray token at least gets a clear 403 instead of a confusing one.
        'x-api-key': key,
        ...(key.startsWith('cfc_pat_') ? { authorization: `Key ${key}` } : {}),
        accept: 'application/json',
        'user-agent': USER_AGENT
      },
      signal: AbortSignal.timeout(timeoutMs)
    })
    if (!res.ok) {
      const text = await res.text().catch(() => '')
      if (res.status === 429) {
        throw new Error('CurseForge 今天的调用额度用完了（429），明天再试，或先切回 Modrinth')
      }
      if (res.status === 403) {
        if (key.startsWith('cfc_pat_')) {
          throw new Error(
            '这是 CurseForge for Studios 的「Profile API key」（cfc_pat_…），公共 Core API 只认申请表签发的 x-api-key（$2a$10$…）。' +
              '请在 console.curseforge.com 的 API keys 页面 Create Key，或走第三方 Modding Service 申请：' +
              'https://forms.monday.com/forms/dce5ccb7afda9a1c21dab1a1aa1d84eb?r=use1'
          )
        }
        throw new Error(
          'CurseForge 拒绝了 API Key（403）：Key 无效、已被撤销，或账号的 API 权限还没批下来'
        )
      }
      throw new Error(`HTTP ${res.status}${text ? ` ${text.slice(0, 80)}` : ''}`)
    }
    return (await res.json()) as T
  } finally {
    release()
  }
}

async function getJson<T>(path: string, timeoutMs = 20000): Promise<T> {
  const hit = memory.get(path)
  if (hit && Date.now() - hit.at <= ttlFor(path)) return hit.data as T

  const disk = await readDisk<T>(path)
  if (disk !== null) {
    memory.set(path, { at: Date.now(), data: disk })
    return disk
  }

  const running = inflight.get(path)
  if (running) return (await running) as T

  const task = request<T>(path, timeoutMs)
    .then(async (data) => {
      memory.set(path, { at: Date.now(), data })
      await writeDisk(path, data)
      return data
    })
    .finally(() => inflight.delete(path))
  inflight.set(path, task)
  return task
}

interface RawLogo {
  thumbnailUrl?: string
  url?: string
}

interface RawCategory {
  id: number
  name: string
  slug?: string
}

interface RawFileIndex {
  gameVersion: string
  fileId: number
  filename: string
  releaseType: number
  gameVersionTypeId?: number | null
  modLoader?: number | null
}

interface RawMod {
  id: number
  name: string
  slug: string
  summary: string
  downloadCount: number
  dateModified: string
  logo?: RawLogo | null
  categories?: RawCategory[]
  classId?: number
  latestFilesIndexes?: RawFileIndex[]
  links?: { websiteUrl?: string; sourceUrl?: string }
  description?: string
}

interface RawFile {
  id: number
  modId: number
  displayName: string
  fileName: string
  releaseType: number
  fileDate: string
  fileLength: number
  downloadCount: number
  downloadUrl: string | null
  gameVersions: string[]
  dependencies?: { modId: number; relationType: number }[]
  hashes?: { value: string; algo: number }[]
  changelog?: string | null
}

interface RawSearch {
  data: RawMod[]
  pagination: { index: number; pageSize: number; resultCount: number; totalCount: number }
}

interface RawList<T> {
  data: T[]
  pagination?: { index: number; pageSize: number; resultCount: number; totalCount: number }
}

const RELEASE_TYPE: Record<number, string> = { 1: 'release', 2: 'beta', 3: 'alpha' }
const LOADER_BY_TYPE: Record<number, string> = { 1: 'forge', 4: 'fabric', 5: 'quilt', 6: 'neoforge' }

function hashOf(file: RawFile): string | null {
  const sha1 = file.hashes?.find((entry) => entry.algo === 1)
  return sha1?.value ?? null
}

function mcVersionsOf(mod: RawMod): string[] {
  const seen = new Set<string>()
  for (const index of mod.latestFilesIndexes ?? []) {
    // gameVersionTypeId 75125 marks the "Java Edition" branch in some payloads;
    // plain version strings are safe to keep either way.
    if (index.gameVersion) seen.add(index.gameVersion)
  }
  return [...seen].sort((a, b) => b.localeCompare(a, undefined, { numeric: true }))
}

function loadersOf(mod: RawMod): string[] {
  const seen = new Set<string>()
  for (const index of mod.latestFilesIndexes ?? []) {
    const loader = index.modLoader ? LOADER_BY_TYPE[index.modLoader] : null
    if (loader) seen.add(loader)
  }
  return [...seen]
}

function toHit(raw: RawMod, kind: ContentKind): ContentHit {
  return {
    id: `cf:${raw.id}`,
    slug: raw.slug,
    title: raw.name,
    description: raw.summary ?? '',
    iconUrl: raw.logo?.thumbnailUrl ?? raw.logo?.url ?? null,
    downloads: raw.downloadCount ?? 0,
    follows: 0,
    categories: (raw.categories ?? []).map((category) => category.slug ?? category.name),
    loaders: loadersOf(raw),
    mcVersions: mcVersionsOf(raw),
    updated: raw.dateModified ?? '',
    kind,
    source: 'curseforge'
  }
}

function toVersion(file: RawFile, projectId: string, displayName?: string): ContentVersion {
  const gameVersions = file.gameVersions ?? []
  const loaders = gameVersions
    .map((tag) => tag.toLowerCase())
    .filter((tag) => ['forge', 'fabric', 'quilt', 'neoforge'].includes(tag))
  const mcVersions = gameVersions.filter((tag) => /^\d+\.\d+/.test(tag))
  return {
    id: `cf:${file.modId}:${file.id}`,
    projectId,
    name: displayName ?? file.displayName ?? file.fileName,
    versionNumber: file.displayName || file.fileName,
    releaseType: RELEASE_TYPE[file.releaseType] ?? 'release',
    gameVersions: mcVersions,
    loaders,
    downloads: file.downloadCount ?? 0,
    datePublished: file.fileDate,
    changelog: file.changelog ?? null,
    fileName: file.fileName,
    fileUrl: file.downloadUrl ?? '',
    fileSize: file.fileLength ?? 0,
    sha1: hashOf(file),
    dependencies: (file.dependencies ?? [])
      .filter((dep) => dep.relationType === 3 && dep.modId)
      .map<ContentDependency>((dep) => ({
        projectId: `cf:${dep.modId}`,
        versionId: null,
        fileName: null,
        kind: 'required'
      }))
  }
}

let classCache: { at: number; classes: Partial<Record<ContentKind, number>> } | null = null

/** Map our kinds to CurseForge class ids, preferring the live category list. */
async function classIds(): Promise<Partial<Record<ContentKind, number>>> {
  if (classCache && Date.now() - classCache.at < 6 * 60 * 60 * 1000) return classCache.classes
  try {
    const raw = await getJson<RawList<{ name: string; classId: number }>>(
      `/categories?gameId=${GAME_ID}`
    )
    const classes: Partial<Record<ContentKind, number>> = { ...DEFAULT_CLASS }
    for (const entry of raw.data) {
      const kind = (Object.keys(CLASS_NAME) as ContentKind[]).find((key) =>
        CLASS_NAME[key].test(entry.name)
      )
      // Category names are localized-ish; only trust names that map exactly.
      if (kind && !classes[kind]) classes[kind] = entry.classId
    }
    classCache = { at: Date.now(), classes }
    return classes
  } catch (error) {
    log('mods', `curseforge categories failed: ${String(error)}`)
    return DEFAULT_CLASS
  }
}

export async function searchCurseForge(input: {
  kind: ContentKind
  query?: string
  mcVersion?: string
  loader?: string
  category?: string
  limit?: number
  offset?: number
  sortBy?: 'relevance' | 'downloads' | 'newest' | 'updated'
}): Promise<ContentSearchResult> {
  const classes = await classIds()
  const classId = classes[input.kind]
  if (!classId) {
    return { hits: [], total: 0, offset: 0, limit: input.limit ?? 20 }
  }
  const params = new URLSearchParams({
    gameId: String(GAME_ID),
    classId: String(classId),
    index: String(Math.max(input.offset ?? 0, 0)),
    pageSize: String(Math.min(Math.max(input.limit ?? 20, 1), 50))
  })
  if (input.query?.trim()) params.set('searchFilter', input.query.trim())
  if (input.mcVersion?.trim()) params.set('gameVersion', input.mcVersion.trim())
  const loaderType = input.loader ? LOADER_TYPE[input.loader] : undefined
  if (loaderType) params.set('modLoaderType', String(loaderType))
  params.set('sortField', String(SORT_FIELD[input.sortBy ?? 'relevance'] ?? 2))
  params.set('sortOrder', 'desc')

  const raw = await getJson<RawSearch>(`/mods/search?${params.toString()}`)
  return {
    hits: raw.data.map((mod) => toHit(mod, input.kind)),
    total: raw.pagination?.totalCount ?? raw.data.length,
    offset: raw.pagination?.index ?? 0,
    limit: raw.pagination?.pageSize ?? (input.limit ?? 20)
  }
}

export async function fetchCurseProject(idOrSlug: string): Promise<ContentProject> {
  const raw = await getJson<{ data: RawMod }>(`/mods/${encodeURIComponent(bareId(idOrSlug))}`)
  const hit = toHit(raw.data, 'mod')
  return {
    ...hit,
    kind: (raw.data.classId === 4471 ? 'modpack' : hit.kind) as ContentKind,
    body: (raw.data.description ?? '')
      .replace(/<[^>]+>/g, ' ')
      .replace(/\s+/g, ' ')
      .trim(),
    sourceUrl: raw.data.links?.websiteUrl ?? raw.data.links?.sourceUrl ?? null,
    published: ''
  }
}

export async function fetchCurseVersions(
  projectId: string,
  filter: { mcVersion?: string; loader?: string } = {}
): Promise<ContentVersion[]> {
  const params = new URLSearchParams({ pageSize: '50' })
  if (filter.mcVersion) params.set('gameVersion', filter.mcVersion)
  const loaderType = filter.loader ? LOADER_TYPE[filter.loader] : undefined
  if (loaderType) params.set('modLoaderType', String(loaderType))
  const raw = await getJson<RawList<RawFile>>(
    `/mods/${encodeURIComponent(bareId(projectId))}/files?${params.toString()}`
  )
  return raw.data
    .map((file) => toVersion(file, projectId.startsWith('cf:') ? projectId : `cf:${projectId}`))
    .sort((a, b) => (a.datePublished < b.datePublished ? 1 : -1))
}

/** Parse `cf:<modId>:<fileId>` produced by `toVersion`. */
function parseVersionId(id: string): { modId: string; fileId: string } | null {
  const match = /^cf:(\d+):(\d+)$/.exec(id)
  return match ? { modId: match[1], fileId: match[2] } : null
}

/** A concrete file by its `cf:<modId>:<fileId>`, used by plan/install. */
export async function fetchCurseVersion(id: string): Promise<ContentVersion | null> {
  const parts = parseVersionId(id)
  if (!parts) return null
  const raw = await getJson<{ data: RawFile }>(`/mods/${parts.modId}/files/${parts.fileId}`)
  return raw?.data ? toVersion(raw.data, `cf:${parts.modId}`) : null
}

/** Bulk lookup: `cf:<id>` list → project metadata (titles, class). */
export async function fetchCurseProjects(ids: string[]): Promise<Map<string, RawMod>> {
  const numeric = [...new Set(ids.map(bareId).filter((id) => /^\d+$/.test(id)))]
  const out = new Map<string, RawMod>()
  for (let index = 0; index < numeric.length; index += 50) {
    const chunk = numeric.slice(index, index + 50)
    const raw = await getJson<{ data: RawMod[] }>(`/mods?modIds=${chunk.join(',')}`)
    for (const mod of raw.data) out.set(`cf:${mod.id}`, mod)
  }
  return out
}

export interface CursePlanItem {
  projectId: string
  slug: string | null
  title: string
  versionId: string
  versionNumber: string
  fileName: string
  url: string
  size: number
  sha1: string | null
  dependency: boolean
}

export interface CursePlan {
  root: CursePlanItem
  dependencies: CursePlanItem[]
  unresolved: { projectId: string; title: string; reason: string }[]
}

/** Newest file of a project that matches the instance, or null. */
async function latestFileFor(
  projectId: string,
  filter: { mcVersion: string; loader: string }
): Promise<ContentVersion | null> {
  const list = await fetchCurseVersions(projectId, filter)
  return list[0] ?? null
}

/**
 * Resolve a CurseForge file and its required dependencies into a plan that the
 * existing downloader can consume. Files whose author disabled third-party
 * downloads are reported as unresolved instead of failing the whole plan.
 */
export async function buildCursePlan(
  version: ContentVersion,
  options: { mcVersion: string; loader: string }
): Promise<CursePlan> {
  const projectIds = [
    version.projectId,
    ...version.dependencies
      .map((dep) => dep.projectId)
      .filter((id): id is string => Boolean(id))
  ]
  const projects = await fetchCurseProjects(projectIds).catch(() => new Map<string, RawMod>())
  const titleOf = (id: string): string => projects.get(id)?.name ?? id
  const slugOf = (id: string): string | null => projects.get(id)?.slug ?? null

  const toItem = (file: ContentVersion, dependency: boolean): CursePlanItem => ({
    projectId: file.projectId,
    slug: slugOf(file.projectId),
    title: titleOf(file.projectId),
    versionId: file.id,
    versionNumber: file.versionNumber,
    fileName: file.fileName,
    url: file.fileUrl,
    size: file.fileSize,
    sha1: file.sha1,
    dependency
  })

  const root = toItem(version, false)
  const dependencies: CursePlanItem[] = []
  const unresolved: CursePlan['unresolved'] = []

  for (const dep of version.dependencies) {
    if (!dep.projectId) continue
    try {
      const file = await latestFileFor(dep.projectId, options)
      if (!file) {
        unresolved.push({
          projectId: dep.projectId,
          title: titleOf(dep.projectId),
          reason: `没有适配 ${options.mcVersion} / ${options.loader} 的版本`
        })
        continue
      }
      if (!file.fileUrl) {
        unresolved.push({
          projectId: dep.projectId,
          title: titleOf(dep.projectId),
          reason: '作者关闭了第三方下载，需要手动去 CurseForge 下载'
        })
        continue
      }
      dependencies.push(toItem(file, true))
    } catch (error) {
      unresolved.push({
        projectId: dep.projectId,
        title: titleOf(dep.projectId),
        reason: String(error)
      })
    }
  }

  if (!root.url) {
    unresolved.push({
      projectId: root.projectId,
      title: root.title,
      reason: '作者关闭了第三方下载，需要手动去 CurseForge 下载'
    })
  }

  return { root, dependencies, unresolved }
}

/** Probe used by the settings page before the user commits the key. */
export async function testCurseKey(key: string): Promise<{ ok: boolean; message: string }> {
  try {
    const res = await fetch(`${API}/games?pageSize=1`, {
      headers: { 'x-api-key': key.trim(), accept: 'application/json', 'user-agent': USER_AGENT },
      signal: AbortSignal.timeout(15000)
    })
    if (res.ok) return { ok: true, message: 'Key 可用' }
    if (res.status === 403) {
      return {
        ok: false,
        message: key.startsWith('cfc_pat_')
          ? '403：这是 Profile key（cfc_pat_…），公共 API 要的是申请表签发的 x-api-key'
          : '403：Key 无效或已被撤销'
      }
    }
    return { ok: false, message: `HTTP ${res.status}` }
  } catch (error) {
    return { ok: false, message: String(error) }
  }
}
