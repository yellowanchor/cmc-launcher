import { spawn, spawnSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, readdirSync, rmSync, statSync, symlinkSync } from 'node:fs'
import { mkdtemp, readFile, rm } from 'node:fs/promises'
import { getPaths } from '../paths'
import { basename, dirname, extname, join } from 'node:path'
import { createHash } from 'node:crypto'

/**
 * Archive handling for modpacks.
 *
 * `adm-zip` reads the whole archive into memory, which dies on the 2 GiB+ packs
 * people actually share (`ERR_FS_FILE_TOO_LARGE`). Windows ships bsdtar
 * (`%SystemRoot%\System32\tar.exe`), which streams, understands ZIP64, 7z and
 * tar, so we shell out to it instead of adding a dependency.
 */

export type ArchiveKind = 'zip' | '7z' | 'tar'

/**
 * Extracting a single entry needs scratch space, and `%TEMP%` is blocked for the
 * restricted token Electron runs with (`mkdtemp` → EPERM). Keep it inside the
 * launcher's own data folder instead.
 */
function scratchRoot(): string {
  const dir = join(getPaths().dataDir, 'tmp', 'archive')
  mkdirSync(dir, { recursive: true })
  return dir
}

export interface ArchiveEntry {
  /** Entry path inside the archive, using forward slashes. */
  name: string
  isDir: boolean
}

const TAR = process.env['CMC_TAR'] ?? `${process.env['SystemRoot'] ?? 'C:\\Windows'}\\System32\\tar.exe`

/**
 * bsdtar receives paths through the Windows ANSI command line, so anything the
 * code page cannot represent (emoji, some symbols) fails with `Failed to open`.
 * Try the 8.3 short name first; if that still is not ASCII, expose the parent
 * directory through a junction with an ASCII name and keep the file name (the
 * base name itself is almost always GBK-representable).
 */
export function toTarPath(path: string): string {
  if (!/[^\x00-\x7F]/.test(path)) return path
  // Chinese file names are fine for bsdtar; only the directory part needs to be
  // representable, and even then a short name usually exists.
  if (!/[^\x00-\x7F]/.test(dirname(path))) return path

  const short = shortPath(path)
  if (short && existsSync(short) && !EMOJI.test(short)) return short

  try {
    const parent = dirname(path)
    const junction = join(scratchRoot(), `cmc-tar-${createHash('sha1').update(parent).digest('hex').slice(0, 12)}`)
    if (!existsSync(junction)) symlinkSync(parent, junction, 'junction')
    const candidate = join(junction, basename(path))
    if (!EMOJI.test(candidate)) return candidate
  } catch {
    /* fall through */
  }
  return path
}

const EMOJI = /[\u{1F000}-\u{1FAFF}\u{2600}-\u{2BFF}\u{FE0F}\u{200D}]/u

function shortPath(path: string): string | null {
  const result = spawnSync('cmd.exe', ['/d', '/c', `for %I in ("${path}") do @echo %~sI`], {
    windowsHide: true,
    encoding: 'utf8'
  })
  const short = (result.stdout ?? '').trim().split(/\r?\n/).pop() ?? ''
  return short && short !== path ? short : null
}


export function archiveKind(path: string): ArchiveKind {
  const ext = extname(path).toLowerCase()
  if (ext === '.zip' || ext === '.mrpack') return 'zip'
  if (ext === '.7z') return '7z'
  return 'tar'
}

export function isArchiveFile(path: string): boolean {
  return /\.(zip|mrpack|7z)$/i.test(path)
}

/**
 * bsdtar on Windows emits entry names in the ANSI code page, so Chinese names
 * turn into mojibake when decoded as UTF-8. Decode as UTF-8 and fall back to
 * GBK once replacement characters show up.
 */
export function decodeListing(raw: Buffer): string {
  const asUtf8 = raw.toString('utf8')
  if (!asUtf8.includes('\uFFFD')) return asUtf8
  try {
    return new TextDecoder('gbk').decode(raw)
  } catch {
    return asUtf8
  }
}

interface TarResult {
  stdout: Buffer
  stderr: Buffer
}

function runTar(args: string[]): Promise<TarResult> {
  const mapped = args.map((arg) => (arg.startsWith('-') ? arg : toTarPath(arg)))
  return new Promise((resolve, reject) => {
    const child = spawn(TAR, mapped, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
    const stdout: Buffer[] = []
    const stderr: Buffer[] = []
    child.stdout?.on('data', (chunk: Buffer) => stdout.push(chunk))
    child.stderr?.on('data', (chunk: Buffer) => stderr.push(chunk))
    child.on('error', (error) => reject(error))
    child.on('close', (code) => {
      const result = { stdout: Buffer.concat(stdout), stderr: Buffer.concat(stderr) }
      if (code === 0) {
        resolve(result)
        return
      }
      const detail = decodeListing(result.stderr).trim().slice(0, 400)
      reject(new Error(`压缩包操作失败（tar 退出码 ${code}）${detail ? `：${detail}` : ''}`))
    })
  })
}

/** List entries without extracting anything. */
export async function listEntries(path: string): Promise<ArchiveEntry[]> {
  if (!existsSync(path)) throw new Error(`整合包不存在：${path}`)
  const result = await runTar(['-tf', path])
  return decodeListing(result.stdout)
    .split(/\r?\n/)
    .map((line) => line.replace(/\r$/, ''))
    .filter((line) => line.length > 0)
    .map((line) => ({ name: line.replace(/\\/g, '/'), isDir: line.endsWith('/') }))
}

/** Guard against zip-slip and absolute paths before we extract anything. */
export function assertSafeEntries(entries: ArchiveEntry[]): void {
  for (const entry of entries) {
    const name = entry.name.replace(/\\/g, '/')
    if (name.startsWith('/') || /^[a-zA-Z]:/.test(name) || name.split('/').includes('..')) {
      throw new Error(`压缩包里有不安全的路径：${entry.name}`)
    }
  }
}

export interface ExtractOptions {
  /** Number of leading path segments to drop while extracting. */
  stripComponents?: number
  /**
   * Only extract entries matching these bsdtar patterns (`overrides/*`).
   *
   * Without it we would unpack the whole pack (which for a 1.2 GB pack means
   * decompressing every mod twice) just to copy a few config files out.
   */
  include?: string[]
  /** Called while entries are written, for the 任务管理 disk progress. */
  onProgress?: (info: ExtractProgress) => void
}

export interface ExtractProgress {
  files: number
  filesTotal: number
  bytes: number
  bytesTotal: number
}

interface DetailedEntry extends ArchiveEntry {
  bytes: number
}

export interface CreateArchiveOptions {
  /** Working directory the entry names are relative to. */
  cwd: string
  /** Entries (files or directories) to store, relative to `cwd`. */
  entries: string[]
}

/**
 * Zip `entries` (relative to `cwd`) into `outPath`.
 *
 * bsdtar picks the container from the extension (`-a`), so `foo.zip` becomes a
 * real zip that Explorer, Modrinth and our own pack importer all understand —
 * no extra dependency needed.
 */
export async function createArchive(outPath: string, options: CreateArchiveOptions): Promise<void> {
  if (options.entries.length === 0) throw new Error('没有要打包的内容。')
  // `-a` only knows well-known suffixes; `.mrpack` is a zip with an exotic
  // name (Modrinth's format), so ask bsdtar for the zip container explicitly.
  const kind = archiveKind(outPath)
  const flags = kind === 'zip' ? ['--format=zip'] : kind === '7z' ? ['-a'] : []
  const args = [...flags, '-cf', outPath, '-C', options.cwd, ...options.entries]
  await runTar(args)
}

/** `tar -tvf` so the progress bar knows how many bytes each entry will cost. */
async function listEntriesDetailed(path: string): Promise<DetailedEntry[]> {
  const result = await runTar(['-tvf', path])
  const lines = decodeListing(result.stdout).split(/\r?\n/)
  const entries: DetailedEntry[] = []
  for (const raw of lines) {
    const line = raw.replace(/\r$/, '')
    if (!line) continue
    // -rw-r--r--  0 0     12345 Nov 29 18:00 some/name.txt
    const match = /^([dl-])[rwxst-]{9}\s+\S+\s+\S+\s+(\d+)\s+\S+\s+\S+\s+(.*)$/.exec(line)
    if (!match) continue
    const name = match[3].replace(/\\/g, '/')
    entries.push({ name, isDir: match[1] === 'd', bytes: match[1] === 'd' ? 0 : Number(match[2] ?? 0) })
  }
  return entries
}

/** Extract the whole archive (or only `include` matches) into `destDir`. */
export async function extractAll(path: string, destDir: string, options: ExtractOptions = {}): Promise<void> {
  mkdirSync(destDir, { recursive: true })
  const include = (options.include ?? []).filter(Boolean)
  const args = ['-xf', path, '-C', destDir, '-v']
  if (options.stripComponents && options.stripComponents > 0) {
    args.push(`--strip-components=${options.stripComponents}`)
  }
  for (const pattern of include) args.push(`--include=${pattern}`)

  let sizes = new Map<string, number>()
  let filesTotal = 0
  let bytesTotal = 0
  if (options.onProgress) {
    const detailed = await listEntriesDetailed(path).catch(() => [] as DetailedEntry[])
    const matched = detailed.filter(
      (entry) => !entry.isDir && (include.length === 0 || include.some((pattern) => matchPattern(entry.name, pattern)))
    )
    sizes = new Map(matched.map((entry) => [entry.name, entry.bytes]))
    filesTotal = matched.length
    bytesTotal = matched.reduce((sum, entry) => sum + entry.bytes, 0)
    options.onProgress({ files: 0, filesTotal, bytes: 0, bytesTotal })
  }

  let files = 0
  let bytes = 0
  await runTarStreaming(args, (name) => {
    if (!options.onProgress) return
    const entry = name.replace(/\\/g, '/')
    files += 1
    bytes += sizes.get(entry) ?? 0
    options.onProgress({ files, filesTotal: Math.max(filesTotal, files), bytes, bytesTotal: Math.max(bytesTotal, bytes) })
  })
  if (options.onProgress && files === 0) {
    options.onProgress({ files: filesTotal, filesTotal, bytes: bytesTotal, bytesTotal })
  }
}

/** Minimal glob for bsdtar's `--include` patterns (only `*` matters for us). */
function matchPattern(name: string, pattern: string): boolean {
  const escaped = pattern.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*').replace(/\?/g, '.')
  return new RegExp(`^${escaped}$`).test(name)
}

/** Same as `runTar` but reports every path bsdtar prints (`-v`). */
function runTarStreaming(args: string[], onLine: (line: string) => void): Promise<void> {
  const mapped = args.map((arg) => (arg.startsWith('-') ? arg : toTarPath(arg)))
  return new Promise((resolve, reject) => {
    const child = spawn(TAR, mapped, { windowsHide: true, stdio: ['ignore', 'pipe', 'pipe'] })
    const pending: Buffer[] = []
    let stderr: Buffer[] = []
    child.stdout?.on('data', (chunk: Buffer) => {
      pending.push(chunk)
      const buffer = Buffer.concat(pending)
      const text = decodeListing(buffer)
      if (text.endsWith('\n') || text.endsWith('\r')) {
        pending.length = 0
        for (const line of text.split(/\r?\n/)) {
          const name = line.trim()
          if (name) onLine(name)
        }
      }
    })
    child.stderr?.on('data', (chunk: Buffer) => stderr.push(chunk))
    child.on('error', (error) => reject(error))
    child.on('close', (code) => {
      const detail = decodeListing(Buffer.concat(stderr)).trim().slice(0, 400)
      if (code === 0) {
        resolve()
        return
      }
      reject(new Error(`压缩包操作失败（tar 退出码 ${code}）${detail ? `：${detail}` : ''}`))
    })
  })
}

/** Read a single text entry (metadata files such as modrinth.index.json). */
export async function readEntryText(path: string, entryName: string): Promise<string> {
  const scratch = await mkdtemp(join(scratchRoot(), 'arch-'))
  try {
    await runTar(['-xf', path, '-C', scratch, entryName])
    const target = join(scratch, ...entryName.split('/'))
    if (!existsSync(target)) throw new Error(`压缩包里找不到 ${entryName}`)
    return await readFile(target, 'utf8')
  } finally {
    await rm(scratch, { recursive: true, force: true }).catch(() => undefined)
  }
}

/** Extract one entry to an exact destination file (pack icons are images). */
export async function extractEntryTo(path: string, entryName: string, destFile: string): Promise<boolean> {
  const scratch = await mkdtemp(join(scratchRoot(), 'arch-'))
  try {
    await runTar(['-xf', path, '-C', scratch, entryName])
    const source = join(scratch, ...entryName.split('/'))
    if (!existsSync(source)) return false
    mkdirSync(dirname(destFile), { recursive: true })
    copyFileSync(source, destFile)
    return true
  } catch {
    return false
  } finally {
    await rm(scratch, { recursive: true, force: true }).catch(() => undefined)
  }
}

/** Copy a directory tree (folder-style "懒人包") into `destDir`. */
export function copyTree(
  source: string,
  destDir: string,
  onProgress?: (files: number, bytes: number) => void
): number {
  let copied = 0
  let bytes = 0
  const walk = (from: string, to: string): void => {
    mkdirSync(to, { recursive: true })
    for (const entry of readdirSync(from, { withFileTypes: true })) {
      const src = join(from, entry.name)
      const dst = join(to, entry.name)
      if (entry.isDirectory()) walk(src, dst)
      else if (entry.isFile()) {
        copyFileSync(src, dst)
        copied += 1
        try {
          bytes += statSync(src).size
        } catch {
          /* size is only for the progress bar */
        }
        onProgress?.(copied, bytes)
      }
    }
  }
  walk(source, destDir)
  return copied
}

/** Remove a directory tree, ignoring missing paths. */
export function removeTree(path: string): void {
  if (existsSync(path)) rmSync(path, { recursive: true, force: true })
}

/** Archive name without its directory, for logs and messages. */
export function archiveLabel(path: string): string {
  return basename(path)
}
