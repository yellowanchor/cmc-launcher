/**
 * Small list thumbnails for files that live inside a version folder.
 *
 * PCL shows the pack icon in front of every row; we do the same by pulling
 * `pack.png` (resource packs) or a mod icon out of the archive and handing the
 * renderer a data URL. Results are cached by (path, mtime, size) so scrolling a
 * 100-mod list does not re-read jars.
 */
import { readdir, stat } from 'node:fs/promises'
import { join } from 'node:path'
import { readFirstZipEntry } from './zip'

export type IconFolder = 'mods' | 'resourcepacks' | 'shaderpacks' | 'datapacks'

const cache = new Map<string, { key: string; dataUrl: string | null }>()

const MOD_ICON_CANDIDATES = [
  'pack.png',
  'icon.png',
  'assets/icon.png',
  'META-INF/icon.png'
]

const PACK_ICON_CANDIDATES = ['pack.png', 'icon.png']

/** Only PNG thumbnails are inlined; JPEG/shader previews fall back to a cube. */
function toPngDataUrl(buffer: Buffer | null): string | null {
  if (!buffer || buffer.length < 8) return null
  // PNG signature — a data: URL with the wrong MIME type renders as a broken image.
  if (buffer[0] !== 0x89 || buffer[1] !== 0x50 || buffer[2] !== 0x4e || buffer[3] !== 0x47) return null
  return `data:image/png;base64,${buffer.toString('base64')}`
}

async function iconForFile(path: string, folder: IconFolder): Promise<string | null> {
  if (folder === 'shaderpacks') return null
  const candidates = folder === 'mods' ? MOD_ICON_CANDIDATES : PACK_ICON_CANDIDATES
  try {
    return toPngDataUrl(await readFirstZipEntry(path, candidates, 400_000))
  } catch {
    return null
  }
}

/**
 * Icons for every archive in `folder`. Unreadable / non-zip files return `null`
 * so the renderer can draw its generic cube instead.
 */
export async function readFolderIcons(
  dir: string,
  folder: IconFolder
): Promise<Record<string, string | null>> {
  let names: string[] = []
  try {
    names = (await readdir(dir, { withFileTypes: true }))
      .filter((entry) => entry.isFile())
      .map((entry) => entry.name)
      .filter((name) => /\.(jar|zip)$/i.test(name))
  } catch {
    return {}
  }

  const result: Record<string, string | null> = {}
  // Four at a time keeps the UI responsive on large packs without stalling.
  const queue = [...names]
  const workers = Array.from({ length: Math.min(4, queue.length) }, async () => {
    for (;;) {
      const name = queue.shift()
      if (!name) return
      const path = join(dir, name)
      try {
        const info = await stat(path)
        const key = `${info.mtimeMs}:${info.size}`
        const hit = cache.get(path)
        if (hit && hit.key === key) {
          result[name] = hit.dataUrl
          continue
        }
        const dataUrl = await iconForFile(path, folder)
        cache.set(path, { key, dataUrl })
        result[name] = dataUrl
      } catch {
        result[name] = null
      }
    }
  })
  await Promise.all(workers)
  return result
}
