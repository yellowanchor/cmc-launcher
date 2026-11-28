import { writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import AdmZip from 'adm-zip'
import { ensureDir, exists } from '../util/fsx'

const DEFAULT_EXCLUDES = ['META-INF/']

function isExcluded(name: string, patterns: string[]): boolean {
  return patterns.some((p) => name.startsWith(p))
}

/**
 * Extract one native jar (LWJGL / jinput / ...) into the instance natives dir.
 * Declared `extract.exclude` patterns from the version JSON win over defaults.
 */
export async function extractNativeJar(
  jarPath: string,
  nativesDir: string,
  excludes: string[] = DEFAULT_EXCLUDES
): Promise<number> {
  if (!exists(jarPath)) throw new Error(`native jar missing: ${jarPath}`)
  await ensureDir(nativesDir)
  const zip = new AdmZip(jarPath)
  let count = 0
  for (const entry of zip.getEntries()) {
    if (entry.isDirectory) continue
    if (isExcluded(entry.entryName, excludes)) continue
    const target = join(nativesDir, entry.entryName)
    await ensureDir(join(target, '..'))
    await writeFile(target, entry.getData())
    count++
  }
  return count
}
