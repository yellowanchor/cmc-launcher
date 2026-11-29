/**
 * Chinese names for Modrinth projects, looked up on MC百科 (mcmod.cn).
 *
 * PCL2 names downloaded files like `[机械动力] create-1.21.1-6.0.4.jar`. The
 * launcher used to fall back to the English project title, so the bracket was
 * always English. MC百科's site search returns rows shaped like
 * `>机械动力 (<em>Create</em>)</a>`, which is enough to map an English title to
 * its Chinese one without an API key.
 *
 * Lookups are best-effort: offline or a miss simply means "keep the English
 * title", and results are cached for a week so a second install is instant.
 */
import { join } from 'node:path'
import { getPaths } from '../paths'
import { ensureDir, exists, readJson, writeJson } from '../util/fsx'
import { log } from '../util/log'

const CACHE_TTL_MS = 7 * 24 * 60 * 60 * 1000
const FETCH_TIMEOUT_MS = 5000

interface CacheFile {
  /** english title (lower-cased, trimmed) → { zh, at } */
  entries: Record<string, { zh: string; at: number }>
}

/** Normalise a title so `Create` and `create` share one cache slot. */
function keyOf(title: string): string {
  return title.trim().toLowerCase()
}

function cachePath(): string {
  return join(getPaths().dataDir, 'cache', 'mod-names-zh.json')
}

let memory: CacheFile | null = null
let cacheDirty = false

async function loadCache(): Promise<CacheFile> {
  if (memory) return memory
  const file = cachePath()
  if (!(await exists(file))) {
    memory = { entries: {} }
    return memory
  }
  try {
    const parsed = await readJson<Partial<CacheFile>>(file, {})
    memory = { entries: parsed.entries ?? {} }
  } catch {
    memory = { entries: {} }
  }
  return memory
}

async function saveCache(force = false): Promise<void> {
  if (!memory || (!cacheDirty && !force)) return
  try {
    await ensureDir(join(getPaths().dataDir, 'cache'))
    await writeJson(cachePath(), memory)
    cacheDirty = false
  } catch (error) {
    log('mods', `zh name cache write failed: ${String(error)}`)
  }
}

/**
 * Pull `<chinese> (<em>english</em>)` pairs out of an MC百科 search page.
 *
 * Exported for tests: the regex only has to survive the markup the site emits
 * today, and a miss must return '' instead of a wrong name.
 */
export function parseMcmodSearch(html: string, english: string): string {
  const wanted = keyOf(english).replace(/[\s'’]+/g, '')
  // Only look at result links (`/class/<id>.html`); article bodies also write
  // "中文 (English)" and would otherwise win the match.
  const pattern =
    /href="[^"]*\/class\/\d+\.html"[^>]*>([^<]{1,90}?)[（(]\s*<em>([^<]{1,90})<\/em>\s*[）)]/g
  const tidy = (zh: string): string => {
    // Titles may carry category prefixes such as `[Mek] 通用机械`.
    const withoutTags = zh.replace(/^(\s*\[[^\]]*\]\s*)+/, '').trim()
    return withoutTags
  }
  for (const match of html.matchAll(pattern)) {
    const zh = tidy(match[1])
    const en = match[2].replace(/<[^>]+>/g, ' ').trim()
    if (!zh) continue
    const normalised = keyOf(en).replace(/[\s'’]+/g, '')
    if (normalised === wanted) return zh
  }
  return ''
}

/** Look up one Chinese title, using the on-disk cache first. */
export async function lookupZhName(english: string): Promise<string> {
  const title = english.trim()
  if (!title) return ''
  const cache = await loadCache()
  const key = keyOf(title)
  const hit = cache.entries[key]
  if (hit && Date.now() - hit.at < CACHE_TTL_MS) return hit.zh

  // Modrinth titles often differ only by punctuation from MC百科's spelling
  // (`Farmer's Delight` vs `Farmers Delight`), so try a couple of variants.
  const variants = [title, title.replace(/['’]/g, ''), title.replace(/['’]/g, ' ')]
  let zh = ''
  const attempt = async (probe: string): Promise<string> => {
    const url = `https://search.mcmod.cn/s?key=${encodeURIComponent(probe)}`
    const response = await fetch(url, {
      headers: { 'user-agent': 'Mozilla/5.0 CMC-Launcher/0.1', accept: 'text/html' },
      signal: AbortSignal.timeout(FETCH_TIMEOUT_MS)
    })
    if (!response.ok) return ''
    return parseMcmodSearch(await response.text(), title)
  }
  try {
    for (const probe of [...new Set(variants)]) {
      zh = await attempt(probe)
      if (zh) break
      // The search endpoint throttles bursts; one polite retry is cheaper than
      // a wrong name in the file list.
      await new Promise((resolve) => setTimeout(resolve, 400))
      zh = await attempt(probe)
      if (zh) break
    }
  } catch (error) {
    log('mods', `zh name lookup failed for "${title}": ${String(error)}`)
  }
  cache.entries[key] = { zh, at: Date.now() }
  cacheDirty = true
  void saveCache()
  return zh
}

/**
 * Resolve several titles at once (max 3 in flight) for the install plan.
 * Returns only the hits; callers fall back to the English title.
 */
export async function lookupZhNames(titles: string[]): Promise<Map<string, string>> {
  const unique = [...new Set(titles.map((title) => title.trim()).filter(Boolean))]
  const result = new Map<string, string>()
  let index = 0
  const worker = async (): Promise<void> => {
    while (index < unique.length) {
      const title = unique[index++]!
      const zh = await lookupZhName(title)
      if (zh) result.set(title, zh)
    }
  }
  await Promise.all([worker(), worker()])
  await saveCache(true)
  return result
}
