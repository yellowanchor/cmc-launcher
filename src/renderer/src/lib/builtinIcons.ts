/**
 * Renderer-side cache of the built-in icon library.
 *
 * The shipped icons are real assets (Mojang block textures + loader logos from
 * each project's site), so the launcher shows the genuine art instead of the
 * hand-drawn SVG fallback whenever the library is available.
 */
import { iconList } from './api'

let cache: Record<string, string> | null = null

/** `{ 'blocks/grass_block': 'data:image/png;…', 'loaders/fabric': … }` */
export async function builtinIconMap(): Promise<Record<string, string>> {
  if (cache) return cache
  try {
    const list = await iconList()
    const map: Record<string, string> = {}
    for (const icon of list) {
      if (icon.source !== 'builtin') continue
      map[icon.id.replace(/^builtin:/, '')] = icon.dataUrl
    }
    cache = map
    return map
  } catch {
    return {}
  }
}

/** Best built-in art for a loader type, falling back to the grass block. */
export function fallbackIconUrl(type: string | undefined, map: Record<string, string>): string | null {
  if (type) {
    const byLoader = map[`loaders/${type}`]
    if (byLoader) return byLoader
  }
  return map['blocks/grass_block'] ?? null
}
