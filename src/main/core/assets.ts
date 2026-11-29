import { join } from 'node:path'
import { downloadMany, fetchJson, type DownloadTask } from '../net/download'
import { OFFICIAL, assetObjectCandidates, vanillaCandidates } from '../net/urls'
import { getPaths } from '../paths'
import { ensureDir, exists, readJson, sha1File, writeJson } from '../util/fsx'
import type { VersionJson } from './version'

export interface AssetObject {
  hash: string
  size: number
}

export interface AssetIndex {
  objects: Record<string, AssetObject>
  virtual?: boolean
  map_to_resources?: boolean
}

export interface AssetDownloadResult {
  indexId: string
  total: number
  skipped: number
  downloaded: number
  failed: { hash: string; error: string }[]
}

export function assetObjectPath(hash: string): string {
  return join(getPaths().objectsDir, hash.slice(0, 2), hash)
}

export function assetIndexPath(id: string): string {
  return join(getPaths().assetsDir, 'indexes', `${id}.json`)
}

/** Fetch (and cache) the asset index referenced by a version JSON. */
export async function ensureAssetIndex(json: VersionJson): Promise<{ indexId: string; index: AssetIndex }> {
  const indexId = json.assetIndex?.id ?? json.assets ?? 'legacy'
  const cachedPath = assetIndexPath(indexId)
  const cached = await readJson<AssetIndex | null>(cachedPath, null)
  if (cached) return { indexId, index: cached }

  if (!json.assetIndex?.url) {
    // Pre-1.6 clients have no downloadable index; an empty one keeps vanilla
    // launch working (no sound/resource assets in that era).
    const empty: AssetIndex = { objects: {} }
    await writeJson(cachedPath, empty)
    return { indexId, index: empty }
  }

  const index = await fetchJson<AssetIndex>(assetObjectCandidates(json.assetIndex.url, indexId, 'official-first'))
  await writeJson(cachedPath, index)
  return { indexId, index }
}

/**
 * Download every asset object that is missing locally. Network failures are
 * collected rather than thrown: a handful of missing sounds must not stop the
 * game from launching.
 */
export async function downloadAssets(
  index: AssetIndex,
  onProgress?: (done: number, total: number) => void,
  signal?: AbortSignal
): Promise<AssetDownloadResult> {
  const objectsDir = getPaths().objectsDir
  await ensureDir(objectsDir)

  const unique = new Map<string, AssetObject>()
  for (const obj of Object.values(index.objects)) unique.set(obj.hash, obj)
  const all = [...unique.values()]

  const tasks: DownloadTask[] = []
  let skipped = 0
  for (const obj of all) {
    if (exists(assetObjectPath(obj.hash))) {
      skipped++
      continue
    }
    tasks.push({
      urls: vanillaCandidates(`${OFFICIAL.assetBase}/${obj.hash.slice(0, 2)}/${obj.hash}`, 'official-first'),
      dest: assetObjectPath(obj.hash),
      sha1: obj.hash,
      size: obj.size,
      label: `asset ${obj.hash.slice(0, 8)}`
    })
  }

  const result = await downloadMany(tasks, {
    concurrency: 16,
    onProgress: (done) => onProgress?.(skipped + done, all.length),
    signal
  })

  // A full asset index is thousands of files; a few of them can drop out under
  // load (connection reset, CDN throttling). Retry the failures one more time
  // with low concurrency before reporting them.
  let failed = result.failed
  if (failed.length > 0) {
    const retryTasks = failed.map((f) => f.task)
    const retry = await downloadMany(retryTasks, {
      concurrency: 4,
      onProgress: (done) =>
        onProgress?.(skipped + (tasks.length - retryTasks.length) + done, all.length),
      signal
    })
    failed = retry.failed
  }

  return {
    indexId: 'objects',
    total: all.length,
    skipped,
    downloaded: tasks.length - failed.length,
    failed: failed.map((f) => ({ hash: f.task.label ?? f.task.dest, error: String(f.error) }))
  }
}

/** Verify an existing asset object (used by the "repair" action). */
export async function verifyAsset(hash: string): Promise<boolean> {
  const path = assetObjectPath(hash)
  if (!exists(path)) return false
  return (await sha1File(path)) === hash
}
