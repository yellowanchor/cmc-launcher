import { readdir, stat } from 'node:fs/promises'
import { join } from 'node:path'
import { nativeImage } from 'electron'
import type { ScreenshotInfo } from '@shared/types'

const IMAGE_FILE = /\.(png|jpe?g|webp)$/i
const THUMB_WIDTH = 360
const THUMB_QUALITY = 72

/**
 * Read `<gameDir>/screenshots` and return thumbnails as data URLs.
 *
 * Full-size screenshots are several MB each, so the renderer never touches the
 * original files: the main process downscales to 360px wide JPEG. If decoding
 * fails (corrupt file, unsupported codec) the entry still shows up with
 * `dataUrl: null` instead of hiding the file.
 */
export async function listScreenshots(gameDir: string, limit = 80): Promise<ScreenshotInfo[]> {
  const dir = join(gameDir, 'screenshots')
  let names: string[] = []
  try {
    names = await readdir(dir)
  } catch {
    return []
  }

  const files: ScreenshotInfo[] = []
  for (const file of names) {
    if (!IMAGE_FILE.test(file)) continue
    const path = join(dir, file)
    let info
    try {
      info = await stat(path)
    } catch {
      continue
    }
    if (!info.isFile()) continue
    files.push({
      file,
      size: info.size,
      updatedAt: info.mtimeMs,
      dataUrl: thumbnail(path)
    })
  }

  files.sort((a, b) => b.updatedAt - a.updatedAt)
  return files.slice(0, limit)
}

function thumbnail(path: string): string | null {
  try {
    const image = nativeImage.createFromPath(path)
    if (image.isEmpty()) return null
    const size = image.getSize()
    const width = Math.min(THUMB_WIDTH, size.width || THUMB_WIDTH)
    const resized = width < size.width ? image.resize({ width }) : image
    return `data:image/jpeg;base64,${resized.toJPEG(THUMB_QUALITY).toString('base64')}`
  } catch {
    return null
  }
}
