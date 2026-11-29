/**
 * Modrinth lookups used by the version page.
 *
 * The local `mods/` folder only knows file names, so PCL-style detail rows need
 * one round-trip: sha1 → `/version_file/{hash}` (gives the version + project id)
 * → `/project/{id}` (title, description, categories, icon). Both are cached in
 * memory per session; a missing jar (not published) returns `found: false`.
 */
import { createHash } from 'node:crypto'
import { createReadStream } from 'node:fs'

const USER_AGENT = 'CMC-Launcher/0.1 (local launcher)'

export interface ModLookup {
  found: boolean
  title: string
  description: string
  categories: string[]
  iconUrl: string | null
  pageUrl: string | null
  versionNumber: string
  loaders: string[]
}

const sha1Cache = new Map<string, string>()
const lookupCache = new Map<string, ModLookup>()

/** sha1 of a file, streamed so multi-MB jars do not sit in memory. */
export async function fileSha1(path: string): Promise<string> {
  const hit = sha1Cache.get(path)
  if (hit) return hit
  const hash = createHash('sha1')
  await new Promise<void>((resolve, reject) => {
    const stream = createReadStream(path)
    stream.on('data', (chunk) => hash.update(chunk))
    stream.on('error', reject)
    stream.on('end', resolve)
  })
  const digest = hash.digest('hex')
  sha1Cache.set(path, digest)
  return digest
}

interface VersionFileResponse {
  project_id?: string
  version_number?: string
  loaders?: string[]
}

interface ProjectResponse {
  title?: string
  description?: string
  categories?: string[]
  icon_url?: string
  slug?: string
}

export async function lookupModInfo(path: string): Promise<ModLookup> {
  const cached = lookupCache.get(path)
  if (cached) return cached
  const empty: ModLookup = {
    found: false,
    title: '',
    description: '',
    categories: [],
    iconUrl: null,
    pageUrl: null,
    versionNumber: '',
    loaders: []
  }
  let result = empty
  try {
    const hash = await fileSha1(path)
    const versionRes = await fetch('https://api.modrinth.com/v2/version_file/' + hash, {
      headers: { 'User-Agent': USER_AGENT },
      signal: AbortSignal.timeout(10000)
    })
    if (versionRes.ok) {
      const version = (await versionRes.json()) as VersionFileResponse
      const projectId = version.project_id
      if (projectId) {
        const projectRes = await fetch('https://api.modrinth.com/v2/project/' + projectId, {
          headers: { 'User-Agent': USER_AGENT },
          signal: AbortSignal.timeout(10000)
        })
        if (projectRes.ok) {
          const project = (await projectRes.json()) as ProjectResponse
          result = {
            found: true,
            title: project.title ?? '',
            description: project.description ?? '',
            categories: project.categories ?? [],
            iconUrl: project.icon_url ?? null,
            pageUrl: project.slug ? `https://modrinth.com/mod/${project.slug}` : null,
            versionNumber: version.version_number ?? '',
            loaders: version.loaders ?? []
          }
        }
      }
    }
  } catch {
    // Offline or rate-limited — the row still works, it just shows the file name.
  }
  lookupCache.set(path, result)
  return result
}
