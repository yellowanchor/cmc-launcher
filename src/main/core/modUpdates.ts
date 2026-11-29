import AdmZip from 'adm-zip'
import { mkdir, readdir, readFile, rename, rm } from 'node:fs/promises'
import { join } from 'node:path'
import type { LoaderType, ModUpdate, ModUpdateApplyResult, ModUpdateReport } from '@shared/types'
import { exists, ensureDir, sha1File } from '../util/fsx'
import { downloadOne } from '../net/download'
import { log } from '../util/log'

const MODRINTH = 'https://api.modrinth.com/v2'
const USER_AGENT = 'CMC-Launcher/0.1 (github.com/yellowanchor/cmc-launcher)'

/** Metadata we can read out of a mod jar without depending on a loader. */
export interface ModJarInfo {
  file: string
  hash: string
  /** Mod id from fabric.mod.json / mods.toml, when the jar declares one. */
  modId: string | null
  displayName: string
  version: string | null
}

interface ModrinthVersion {
  id: string
  project_id: string
  version_number: string
  name: string
  version_type: string
  date_published: string
  changelog?: string | null
  files?: { primary?: boolean; url?: string; filename?: string }[]
}

interface ModrinthProject {
  id: string
  slug: string
  title: string
  icon_url?: string | null
}

/** Read `fabric.mod.json` first, then Forge/NeoForge `mods.toml`. */
function readModMeta(zip: AdmZip, file: string): { modId: string | null; name: string; version: string | null } {
  const fallback = { modId: null, name: file.replace(/\.jar(\.disabled)?$/i, ''), version: null }
  try {
    const fabricEntry = zip.getEntry('fabric.mod.json')
    if (fabricEntry) {
      const json = JSON.parse(zip.readAsText(fabricEntry)) as {
        id?: string
        name?: string
        version?: string
      }
      return {
        modId: json.id ?? null,
        name: json.name ?? json.id ?? fallback.name,
        version: json.version ?? null
      }
    }
    for (const entryName of ['META-INF/neoforge.mods.toml', 'META-INF/mods.toml']) {
      const entry = zip.getEntry(entryName)
      if (!entry) continue
      const text = zip.readAsText(entry)
      const modId = /^\s*modId\s*=\s*"([^"]+)"/m.exec(text)?.[1] ?? null
      const version = /^\s*version\s*=\s*"([^"]+)"/m.exec(text)?.[1] ?? null
      const displayName = /^\s*displayName\s*=\s*"([^"]+)"/m.exec(text)?.[1] ?? modId ?? fallback.name
      return { modId, name: displayName, version }
    }
  } catch {
    // A malformed jar must not break the whole check.
  }
  return fallback
}

/** Scan `<gameDir>/mods` and describe every enabled jar. */
export async function scanModJars(gameDir: string): Promise<ModJarInfo[]> {
  const dir = join(gameDir, 'mods')
  if (!exists(dir)) return []
  const entries = await readdir(dir, { withFileTypes: true })
  const files = entries
    .filter((entry) => entry.isFile() && /\.jar$/i.test(entry.name))
    .map((entry) => entry.name)
    .sort((a, b) => a.localeCompare(b))

  const mods: ModJarInfo[] = []
  for (const file of files) {
    const path = join(dir, file)
    try {
      const buffer = await readFile(path)
      const meta = readModMeta(new AdmZip(buffer), file)
      mods.push({
        file,
        hash: await sha1File(path),
        modId: meta.modId,
        displayName: meta.name,
        version: meta.version
      })
    } catch (error) {
      log('mods', `skip ${file}: ${String(error)}`)
    }
  }
  return mods
}

async function postJson<T>(path: string, body: unknown, timeoutMs = 20000): Promise<T> {
  const res = await fetch(`${MODRINTH}${path}`, {
    method: 'POST',
    headers: {
      'content-type': 'application/json',
      'user-agent': USER_AGENT
    },
    body: JSON.stringify(body),
    signal: AbortSignal.timeout(timeoutMs)
  })
  if (!res.ok) throw new Error(`HTTP ${res.status} for ${path}`)
  return (await res.json()) as T
}

/** Modrinth loader tags differ from ours only for NeoForge. */
function modrinthLoader(type: LoaderType): string {
  return type === 'vanilla' ? 'fabric' : type
}

/**
 * Ask Modrinth which of the installed jars have a newer build that still
 * supports this Minecraft version and loader.
 *
 * Uses two bulk endpoints so a 200-mod pack costs two requests:
 * `version_files` maps hashes to the installed versions, `version_files/update`
 * maps them to the newest compatible version.
 */
export async function checkModUpdates(input: {
  gameDir: string
  mcVersion: string
  loader: LoaderType
}): Promise<ModUpdateReport> {
  const mods = await scanModJars(input.gameDir)
  const report: ModUpdateReport = {
    checkedAt: new Date().toISOString(),
    mcVersion: input.mcVersion,
    loader: input.loader,
    total: mods.length,
    known: 0,
    updates: [],
    error: null
  }
  if (mods.length === 0) return report

  const hashes = mods.map((mod) => mod.hash)
  const algorithm = 'sha1'
  const common = { hashes, algorithm }
  const compatibility = {
    loaders: [modrinthLoader(input.loader)],
    game_versions: [input.mcVersion]
  }

  let current: Record<string, ModrinthVersion> = {}
  let latest: Record<string, ModrinthVersion> = {}
  try {
    current = await postJson<Record<string, ModrinthVersion>>('/version_files', common)
    latest = await postJson<Record<string, ModrinthVersion>>('/version_files/update', {
      ...common,
      ...compatibility
    })
  } catch (error) {
    report.error = String(error)
    log('mods', `update check failed: ${String(error)}`)
    return report
  }

  const projectIds = [...new Set(Object.values(current).map((version) => version.project_id))]
  const projects = new Map<string, ModrinthProject>()
  if (projectIds.length > 0) {
    try {
      const list = await fetch(`${MODRINTH}/projects?ids=${JSON.stringify(projectIds)}`, {
        headers: { 'user-agent': USER_AGENT },
        signal: AbortSignal.timeout(20000)
      })
      if (list.ok) {
        for (const project of (await list.json()) as ModrinthProject[]) {
          projects.set(project.id, project)
        }
      }
    } catch {
      // Project details are cosmetic; the update list still works without them.
    }
  }

  for (const mod of mods) {
    const installed = current[mod.hash]
    if (!installed) continue
    report.known++
    const newest = latest[mod.hash]
    if (!newest || newest.id === installed.id) continue
    const project = projects.get(newest.project_id) ?? projects.get(installed.project_id)
    const primary = newest.files?.find((file) => file.primary) ?? newest.files?.[0]
    const hashes = (newest as { hashes?: { sha1?: string } }).hashes
    const update: ModUpdate = {
      file: mod.file,
      name: project?.title ?? mod.displayName,
      iconUrl: project?.icon_url ?? null,
      currentVersion: installed.version_number,
      latestVersion: newest.version_number,
      releaseType: newest.version_type,
      projectId: newest.project_id,
      slug: project?.slug ?? null,
      pageUrl: project?.slug
        ? `https://modrinth.com/mod/${project.slug}/version/${newest.id}`
        : `https://modrinth.com/mod/${newest.project_id}`,
      changelog: newest.changelog ?? null,
      versionId: newest.id,
      downloadUrl: primary?.url ?? null,
      fileName: primary?.filename ?? null,
      sha1: hashes?.sha1 ?? null,
      fileSize: (newest as { files?: { size?: number }[] }).files?.[0]?.size ?? null
    }
    report.updates.push(update)
  }

  report.updates.sort((a, b) => a.name.localeCompare(b.name))
  log(
    'mods',
    `update check: ${report.updates.length} update(s) of ${report.known}/${report.total} known mod(s)`
  )
  return report
}


/**
 * Replace every outdated jar with the Modrinth file from the update report.
 *
 * Old jars are moved into `mods/.cmc-backup/<timestamp>/` instead of deleted, so a
 * bad batch update can be undone by moving them back.
 */
export async function applyModUpdates(
  gameDir: string,
  updates: ModUpdate[],
  onProgress?: (done: number, total: number, label: string) => void
): Promise<ModUpdateApplyResult> {
  const modsDir = join(gameDir, 'mods')
  await ensureDir(modsDir)
  const result: ModUpdateApplyResult = { updated: 0, failed: [], backupDir: null }
  const usable = updates.filter((update) => update.downloadUrl)
  if (usable.length === 0) return result

  const stamp = new Date().toISOString().replace(/[:.]/g, '-')
  const backupRel = join('.cmc-backup', stamp)
  const backupDir = join(modsDir, backupRel)
  await mkdir(backupDir, { recursive: true })
  result.backupDir = backupRel

  let done = 0
  for (const update of usable) {
    const targetName = update.fileName ?? update.file
    const dest = join(modsDir, targetName)
    try {
      onProgress?.(done, usable.length, update.name)
      // A `.disabled` jar means the user turned it off; keep that state.
      const disabled = /\.jar\.disabled$/i.test(update.file)
      const finalDest = disabled ? `${dest}.disabled` : dest
      await downloadOne(
        { urls: [update.downloadUrl as string], dest: finalDest, sha1: update.sha1 ?? undefined, size: update.fileSize ?? undefined, label: update.name },
        { timeoutMs: 60000, retries: 3 }
      )
      const oldPath = join(modsDir, update.file)
      if (exists(oldPath) && oldPath !== finalDest) {
        await rename(oldPath, join(backupDir, update.file))
      }
      result.updated++
      log('mods', `updated ${update.file} -> ${targetName} (${update.latestVersion})`)
    } catch (error) {
      result.failed.push({ file: update.file, reason: error instanceof Error ? error.message : String(error) })
      log('mods', `update failed for ${update.file}: ${String(error)}`)
    } finally {
      done++
      onProgress?.(done, usable.length, update.name)
    }
  }
  // Drop an empty backup folder when nothing had to be preserved.
  if (exists(backupDir) && (await readdir(backupDir)).length === 0) {
    await rm(backupDir, { recursive: true, force: true })
    result.backupDir = null
  }
  return result
}
