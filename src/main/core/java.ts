import { existsSync, readdirSync } from 'node:fs'
import { join } from 'node:path'
import type { JavaCandidate } from '@shared/types'
import { ensureDir, freeSpaceBytes, readJson, writeJson } from '../util/fsx'
import { log } from '../util/log'
import { runCapture } from '../util/proc'
import { getPaths } from '../paths'
import { downloadOne } from '../net/download'

interface ScanCache {
  scannedAt: number
  entries: JavaCandidate[]
}

const SCAN_TTL_MS = 60 * 60 * 1000

function javaExeName(): string {
  return process.platform === 'win32' ? 'java.exe' : 'java'
}

/**
 * Read identity of one java executable using the JVM's own settings output,
 * e.g. `java.version = 21.0.5`, `java.home = C:\...\jdk-21`.
 */
async function probeJava(path: string, source: JavaCandidate['source']): Promise<JavaCandidate | null> {
  try {
    // Output is captured via a temp file (see util/proc.ts): piped stdio is
    // denied in some sandboxed environments and would hide every runtime.
    const result = await runCapture(path, ['-XshowSettings:properties', '-version'], {
      timeoutMs: 8000,
      // Electron 主进程在沙箱下对 %TEMP% 可能没有写权限，探测输出统一落到数据目录。
      tempDir: join(getPaths().dataDir, 'tmp', 'proc')
    })
    const text = result.text
    if (process.env['CMC_DEBUG'] === '1' && (result.error || !text)) {
      log(
        'java',
        `probe failed ${path} code=${String(result.code)} timedOut=${String(result.timedOut)} error=${result.error?.message ?? 'none'} textLen=${String(text.length)}`
      )
    }
    const version = /java\.version = ([^\s]+)/.exec(text)?.[1] ?? ''
    const home = /java\.home = (.+)/.exec(text)?.[1]?.trim() ?? ''
    const arch = /os\.arch = ([^\s]+)/.exec(text)?.[1] ?? ''
    const vendor = /java\.vendor = (.+)/.exec(text)?.[1]?.trim() ?? ''
    const majorMatch = /^(?:(\d+)\.)?(\d+)/.exec(version)
    let major = 0
    if (version.startsWith('1.')) major = Number(version.split('.')[1] ?? 0)
    else if (majorMatch) major = Number(majorMatch[1] ?? majorMatch[2] ?? 0)
    if (!major) return null
    return { path, version, major, arch, vendor, source, home: home || null }
  } catch {
    return null
  }
}

function candidateRoots(): { dir: string; source: JavaCandidate['source'] }[] {
  const roots: { dir: string; source: JavaCandidate['source'] }[] = []
  const push = (dir: string | undefined, source: JavaCandidate['source']): void => {
    if (dir) roots.push({ dir, source })
  }

  push(getPaths().jdkDir, 'downloaded')
  push(process.env.JAVA_HOME, 'java_home')

  if (process.platform === 'win32') {
    for (const base of [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], process.env.LOCALAPPDATA]) {
      if (!base) continue
      push(join(base, 'Java'), 'system')
      push(join(base, 'Eclipse Adoptium'), 'system')
      push(join(base, 'Eclipse Foundation'), 'system')
      push(join(base, 'Microsoft'), 'system')
      push(join(base, 'Zulu'), 'system')
      push(join(base, 'BellSoft'), 'system')
      push(join(base, 'Amazon Corretto'), 'system')
      push(join(base, 'Programs', 'Eclipse Adoptium'), 'system')
    }
    const mcdir = join(process.env.APPDATA ?? '', '.minecraft', 'runtime')
    push(mcdir, 'mojang_runtime')
  } else {
    push('/usr/lib/jvm', 'system')
    push('/Library/Java/JavaVirtualMachines', 'system')
  }
  return roots
}

/** Depth-limited search for java executables under a root directory. */
function findJavaExes(dir: string, depth: number, out: string[]): void {
  if (depth < 0 || !existsSync(dir)) return
  let entries: import('node:fs').Dirent[]
  try {
    entries = readdirSync(dir, { withFileTypes: true })
  } catch {
    return
  }
  for (const entry of entries) {
    const full = join(dir, entry.name)
    if (entry.isFile() && entry.name === javaExeName()) {
      out.push(full)
      continue
    }
    if (!entry.isDirectory()) continue
    if (entry.name === 'bin') {
      const exe = join(full, javaExeName())
      if (existsSync(exe)) out.push(exe)
      continue
    }
    // Mojang runtimes nest as runtime/<name>/<platform>/<arch>/bin/java.exe
    findJavaExes(full, depth - 1, out)
  }
}

function cacheFile(): string {
  return join(getPaths().dataDir, 'java-scan.json')
}

/** Discover every usable JDK/JRE on this machine, newest major first. */
export async function scanJava(force = false): Promise<JavaCandidate[]> {
  const cached = await readJson<ScanCache | null>(cacheFile(), null)
  // An empty cached scan is never trusted: it usually means "scanned before the
  // runtime was downloaded", and caching that for an hour would hide Java we
  // just installed.
  if (!force && cached && cached.entries.length > 0 && Date.now() - cached.scannedAt < SCAN_TTL_MS) {
    return cached.entries
  }

  const exes = new Set<string>()
  for (const root of candidateRoots()) {
    const found: string[] = []
    findJavaExes(root.dir, root.source === 'mojang_runtime' ? 5 : 3, found)
    for (const exe of found) exes.add(exe)
  }

  const entries: JavaCandidate[] = []
  for (const exe of exes) {
    const probed = await probeJava(exe, exe.includes(getPaths().jdkDir) ? 'downloaded' : 'system')
    if (probed) entries.push(probed)
  }
  entries.sort((a, b) => b.major - a.major || a.path.localeCompare(b.path))
  await writeJson(cacheFile(), { scannedAt: Date.now(), entries } satisfies ScanCache)
  if (process.env['CMC_DEBUG'] === '1') {
    log(
      'java',
      `scan candidates=${exes.size} runtimes=${entries.length} roots=${candidateRoots()
        .map((r) => r.dir)
        .join(' | ')}`
    )
  }
  log('java', `scan found ${entries.length} runtime(s)`)
  return entries
}

/** Choose the best installed runtime for a required major version. */
export function pickJava(candidates: JavaCandidate[], requiredMajor: number): JavaCandidate | null {
  const exact = candidates.filter((c) => c.major === requiredMajor)
  if (exact.length) return exact[0]
  const newer = candidates.filter((c) => c.major > requiredMajor).sort((a, b) => a.major - b.major)
  return newer[0] ?? null
}

interface TunaEntry {
  file: string
  major: number
  version: string
}

function parseTunaListing(html: string): TunaEntry[] {
  const entries: TunaEntry[] = []
  const re = /href="([^"]+\.zip)"/g
  let match: RegExpExecArray | null
  while ((match = re.exec(html))) {
    const file = match[1]
    // e.g. OpenJDK21U-jdk_x64_windows_hotspot_21.0.13.1_2.zip
    const version = /hotspot_([\d._]+)\.zip$/.exec(file)?.[1]?.replace(/_/g, '.') ?? ''
    const major = Number(/(\d+)/.exec(/(?:OpenJDK|jdk)(\d+)/.exec(file)?.[1] ?? '')?.[1] ?? 0)
    if (!major) continue
    entries.push({ file, major, version })
  }
  return entries
}

function compareVersions(a: string, b: string): number {
  const pa = a.split('.').map(Number)
  const pb = b.split('.').map(Number)
  for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
    const diff = (pa[i] ?? 0) - (pb[i] ?? 0)
    if (diff !== 0) return diff
  }
  return 0
}

export interface JdkProgress {
  phase: 'resolving' | 'downloading' | 'extracting' | 'done'
  received?: number
  total?: number
}

/**
 * Install a JDK for the given major version.
 *
 * Order of sources (per requirement "Java downloads: domestic mirror first,
 * vendor site second"): TUNA Adoptium mirror directory -> Adoptium API.
 * The Adoptium API redirects to GitHub release assets, which is unreachable
 * from this network, so it is only a last resort.
 */
export async function ensureJava(
  major: number,
  onProgress?: (p: JdkProgress) => void
): Promise<string> {
  const existing = await scanJava()
  const found = pickJava(existing, major)
  if (found) return found.path

  const paths = getPaths()
  const targetDir = join(paths.jdkDir, `${major}`)
  const arch = process.arch === 'x64' ? 'x64' : 'aarch64'

  onProgress?.({ phase: 'resolving' })
  const listingUrl = `https://mirrors.tuna.tsinghua.edu.cn/Adoptium/${major}/jdk/${arch}/windows/`
  log('java', `resolving JDK ${major} from ${listingUrl}`)

  let zipUrl: string | null = null
  try {
    const res = await fetch(listingUrl, { headers: { 'user-agent': 'CMC-Launcher/0.1' } })
    if (!res.ok) throw new Error(`HTTP ${res.status}`)
    const entries = parseTunaListing(await res.text()).filter((e) => e.major === major)
    entries.sort((a, b) => compareVersions(b.version, a.version))
    if (entries[0]) zipUrl = listingUrl + entries[0].file
  } catch (error) {
    log('java', `TUNA listing failed: ${String(error)}`)
  }
  if (!zipUrl) {
    zipUrl = `https://api.adoptium.net/v3/binary/latest/${major}/ga/windows/${arch}/jdk/hotspot/normal/eclipse`
  }

  const archive = join(paths.jdkDir, `.downloads`, `jdk-${major}-${Date.now()}.zip`)
  const free = await freeSpaceBytes(paths.jdkDir)
  if (free < 1024 * 1024 * 1024) throw new Error('磁盘剩余空间不足 1GB，无法安装 Java')

  await downloadOne(
    { urls: [zipUrl], dest: archive, label: `JDK ${major}` },
    {
      timeoutMs: 60000,
      retries: 2,
      onBytes: (n) => onProgress?.({ phase: 'downloading', received: n })
    }
  )

  onProgress?.({ phase: 'extracting' })
  await ensureDir(targetDir)
  const AdmZip = (await import('adm-zip')).default
  const zip = new AdmZip(archive)
  for (const entry of zip.getEntries()) {
    if (entry.isDirectory) continue
    const target = join(targetDir, entry.entryName)
    await ensureDir(join(target, '..'))
    const { writeFile } = await import('node:fs/promises')
    await writeFile(target, entry.getData())
  }

  // Flatten `jdk-21.0.x/` wrapper if the archive has one.
  const exe = join(targetDir, 'bin', javaExeName())
  let resolvedExe = exe
  if (!existsSync(exe)) {
    for (const entry of readdirSync(targetDir, { withFileTypes: true })) {
      if (!entry.isDirectory()) continue
      const nested = join(targetDir, entry.name, 'bin', javaExeName())
      if (existsSync(nested)) {
        resolvedExe = nested
        break
      }
    }
  }
  if (!existsSync(resolvedExe)) throw new Error(`JDK ${major} 解压后未找到 java 可执行文件`)

  await scanJava(true)
  onProgress?.({ phase: 'done' })
  return resolvedExe
}
