import type { Rule, RuleContext } from './rules'
import { isAllowed } from './rules'

export interface MavenName {
  group: string
  artifact: string
  version: string
  classifier?: string
  ext: string
}

export interface LibraryDownload {
  path: string
  sha1: string
  size: number
  url: string
}

export interface Library {
  name: string
  downloads?: { artifact?: LibraryDownload; classifiers?: Record<string, LibraryDownload> }
  natives?: Record<string, string>
  rules?: Rule[]
  extract?: { exclude?: string[] }
  /** Legacy maven base used by very old version JSONs (also Fabric / Quilt). */
  url?: string
  /** Legacy inline metadata: Fabric & Quilt put the hash next to the name. */
  sha1?: string
  size?: number
}

export type ResolvedLibrary =
  | { kind: 'jar'; name: string; download: LibraryDownload }
  | { kind: 'native'; name: string; download: LibraryDownload; classifier: string; excludes?: string[] }

/** Parse `group:artifact:version[:classifier][@ext]`. */
export function parseMavenName(raw: string): MavenName | null {
  let name = raw.trim()
  let ext = 'jar'
  const at = name.lastIndexOf('@')
  if (at > 0) {
    ext = name.slice(at + 1) || 'jar'
    name = name.slice(0, at)
  }
  const parts = name.split(':')
  if (parts.length < 3) return null
  const [group, artifact, version, classifier] = parts
  if (!group || !artifact || !version) return null
  return { group, artifact, version, classifier: classifier || undefined, ext }
}

/** Path relative to a maven root, e.g. `net/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-windows.jar`. */
export function mavenPath(m: MavenName): string {
  const groupPath = m.group.replace(/\./g, '/')
  const base = `${m.artifact}-${m.version}`
  const file = m.classifier ? `${base}-${m.classifier}.${m.ext}` : `${base}.${m.ext}`
  return `${groupPath}/${m.artifact}/${m.version}/${file}`
}

/**
 * Library cache key used for de-duplication when merging inherited versions.
 *
 * The classifier **must** be part of the key: modern version JSONs ship the
 * platform native as a separate entry with the same group/artifact as the jar
 * (e.g. `org.lwjgl:lwjgl:3.3.3` and `org.lwjgl:lwjgl:3.3.3:natives-windows`).
 * Keying by `group:artifact` alone made the merge drop every native, which is
 * why older builds needed a pre-extracted natives folder to boot at all.
 */
export function libraryKey(name: string): string {
  const m = parseMavenName(name)
  if (!m) return name
  const classifier = m.classifier ? `:${m.classifier}` : ''
  return `${m.group}:${m.artifact}${classifier}:${m.ext}`
}

/**
 * Native classifier → arch tag, e.g. `natives-windows`, `natives-windows-arm64`.
 * Mojang started shipping one library entry per arch (26.x) *without* any
 * `os.arch` rule, so rule evaluation alone lets both x64 and arm64 native jars
 * onto the classpath. LWJGL then picks the wrong platform when it auto-extracts
 * its DLLs and dies with "Platform/architecture mismatch detected" — so the
 * launcher has to filter by arch itself.
 */
const NATIVE_CLASSIFIER = /natives-(?:windows|osx|macos|linux|freebsd)(?:-([a-z0-9_]+))?$/

const ARCH_TAGS: Record<string, string[]> = {
  x64: ['64', 'x64', 'amd64', 'x86_64', 'universal'],
  arm64: ['arm64', 'universal'],
  x86: ['32', 'x86', 'i386', 'universal']
}

export function isNativeClassifierCompatible(classifier: string, hostArch: string = process.arch): boolean {
  const match = NATIVE_CLASSIFIER.exec(classifier)
  if (!match) return true
  const tag = match[1]
  if (!tag) return true
  const host = hostArch === 'x64' ? 'x64' : hostArch === 'arm64' ? 'arm64' : 'x86'
  return (ARCH_TAGS[host] ?? []).includes(tag)
}

/** Convert an old-style maven name plus base URL into a downloadable artifact. */
function legacyDownload(lib: Library, baseUrl: string): LibraryDownload | null {
  const m = parseMavenName(lib.name)
  if (!m) return null
  return {
    path: mavenPath(m),
    // Fabric / Quilt ship the hash inline; keeping it lets repeat installs skip.
    sha1: lib.sha1 ?? '',
    size: lib.size ?? 0,
    url: `${baseUrl.replace(/\/+$/, '')}/${mavenPath(m)}`
  }
}

/**
 * Pick the artifact this library contributes on the current platform:
 * a plain jar, a native jar, or nothing (rules excluded / no matching native).
 */
export function resolveLibrary(lib: Library, ctx: RuleContext): ResolvedLibrary | null {
  if (!isAllowed(lib.rules, ctx)) return null

  // Drop native jars built for another CPU architecture (see NATIVE_CLASSIFIER).
  const parsed = parseMavenName(lib.name)
  if (parsed?.classifier && !isNativeClassifierCompatible(parsed.classifier)) return null

  if (lib.natives) {
    const template = lib.natives[ctx.osName]
    if (!template) return null
    const classifier = template.replace('${arch}', ctx.osArch === 'x64' ? '64' : '32')
    const download = lib.downloads?.classifiers?.[classifier]
    if (download) return { kind: 'native', name: lib.name, download, classifier, excludes: lib.extract?.exclude }
    const legacy = legacyDownload({ ...lib, name: `${lib.name}:${classifier}` }, lib.url ?? 'https://libraries.minecraft.net')
    return legacy ? { kind: 'native', name: lib.name, download: legacy, classifier, excludes: lib.extract?.exclude } : null
  }

  const artifact = lib.downloads?.artifact
  if (artifact) return { kind: 'jar', name: lib.name, download: artifact }
  const legacy = legacyDownload(lib, lib.url ?? 'https://libraries.minecraft.net')
  return legacy ? { kind: 'jar', name: lib.name, download: legacy } : null
}

export function resolveLibraries(libs: Library[], ctx: RuleContext): ResolvedLibrary[] {
  const out: ResolvedLibrary[] = []
  for (const lib of libs) {
    const resolved = resolveLibrary(lib, ctx)
    if (resolved) out.push(resolved)
  }
  return out
}
