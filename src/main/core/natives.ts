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

/**
 * Extract only the shared libraries (`*.dll` / `*.so` / `*.dylib`) from a natives
 * jar, flattening nested directories (`windows/x64/lwjgl.dll` → `lwjgl.dll`).
 *
 * Newer versions (26.x) ship native jars as ordinary classpath entries and let
 * LWJGL extract them at runtime. That extraction is skipped when the target
 * directory reports "not writable" (`Files.isWritable`), which happens on some
 * volumes even though writing works — the game then dies with
 * "Failed to locate library: lwjgl.dll". Putting the binaries on
 * `java.library.path` ourselves removes that dependency.
 */
export async function extractNativeBinaries(jarPath: string, destDir: string): Promise<number> {
  if (!exists(jarPath)) return 0
  await ensureDir(destDir)
  const zip = new AdmZip(jarPath)
  let count = 0
  for (const entry of zip.getEntries()) {
    if (entry.isDirectory) continue
    const name = entry.entryName
    if (isExcluded(name, DEFAULT_EXCLUDES)) continue
    if (!/\.(dll|so|dylib)$/i.test(name)) continue
    const base = name.slice(name.lastIndexOf('/') + 1)
    await writeFile(join(destDir, base), entry.getData())
    count++
  }
  return count
}
