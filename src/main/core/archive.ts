import { spawn, spawnSync } from 'node:child_process'
import { copyFileSync, existsSync, mkdirSync, readdirSync, rmSync, symlinkSync } from 'node:fs'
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
}

/** Extract the whole archive into `destDir` (created when missing). */
export async function extractAll(path: string, destDir: string, options: ExtractOptions = {}): Promise<void> {
  mkdirSync(destDir, { recursive: true })
  const args = ['-xf', path, '-C', destDir]
  if (options.stripComponents && options.stripComponents > 0) {
    args.push(`--strip-components=${options.stripComponents}`)
  }
  await runTar(args)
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

/** Copy a directory tree (folder-style "懒人包") into `destDir`. */
export function copyTree(source: string, destDir: string): number {
  let copied = 0
  const walk = (from: string, to: string): void => {
    mkdirSync(to, { recursive: true })
    for (const entry of readdirSync(from, { withFileTypes: true })) {
      const src = join(from, entry.name)
      const dst = join(to, entry.name)
      if (entry.isDirectory()) walk(src, dst)
      else if (entry.isFile()) {
        copyFileSync(src, dst)
        copied += 1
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
