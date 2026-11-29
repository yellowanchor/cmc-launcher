import type { Instance, ModpackUpdateReport } from '@shared/types'
import { log } from '../util/log'

const MODRINTH = 'https://api.modrinth.com/v2'
const USER_AGENT = 'CMC-Launcher/0.1 (github.com/yellowanchor/cmc-launcher)'

interface ModrinthPackVersion {
  id: string
  name: string
  version_number: string
  date_published: string
  game_versions?: string[]
  loaders?: string[]
  files?: { primary?: boolean; url?: string; filename?: string }[]
}

/** Newest version wins; `date_published` is ISO-8601 so string compare is safe. */
export function pickNewestPackVersion(list: ModrinthPackVersion[]): ModrinthPackVersion | null {
  let best: ModrinthPackVersion | null = null
  for (const item of list) {
    if (!best || item.date_published > best.date_published) best = item
  }
  return best
}

/**
 * Compare an instance that was installed from a Modrinth modpack with the
 * project's latest version. Returns `hasSource: false` for hand-made versions.
 */
export async function checkModpackUpdate(instance: Instance): Promise<ModpackUpdateReport> {
  const projectId = instance.source.type === 'modpack' ? instance.source.projectId : null
  if (!projectId) {
    return { hasSource: false, currentVersionId: null, latest: null, hasUpdate: false }
  }
  try {
    const res = await fetch(`${MODRINTH}/project/${projectId}/version`, {
      headers: { 'user-agent': USER_AGENT },
      signal: AbortSignal.timeout(20000)
    })
    if (!res.ok) {
      return {
        hasSource: true,
        currentVersionId: instance.source.versionId,
        latest: null,
        hasUpdate: false,
        message: `Modrinth 返回 ${res.status}`
      }
    }
    const list = (await res.json()) as ModrinthPackVersion[]
    const newest = pickNewestPackVersion(list)
    if (!newest) {
      return { hasSource: true, currentVersionId: instance.source.versionId, latest: null, hasUpdate: false }
    }
    const primary = newest.files?.find((file) => file.primary) ?? newest.files?.[0]
    return {
      hasSource: true,
      currentVersionId: instance.source.versionId,
      latest: {
        versionId: newest.id,
        versionNumber: newest.version_number,
        name: newest.name,
        datePublished: newest.date_published,
        pageUrl: `https://modrinth.com/modpack/${projectId}/version/${newest.id}`,
        downloadUrl: primary?.url ?? null,
        fileName: primary?.filename ?? null
      },
      hasUpdate: newest.id !== instance.source.versionId
    }
  } catch (error) {
    log('mods', `modpack update check failed: ${String(error)}`)
    return {
      hasSource: true,
      currentVersionId: instance.source.versionId,
      latest: null,
      hasUpdate: false,
      message: error instanceof Error ? error.message : String(error)
    }
  }
}
