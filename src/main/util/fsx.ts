import { createHash } from 'node:crypto'
import { createReadStream, promises as fsp, renameSync, existsSync } from 'node:fs'

export function exists(file: string): boolean {
  return existsSync(file)
}

export async function ensureDir(dir: string): Promise<void> {
  await fsp.mkdir(dir, { recursive: true })
}

export async function fileSize(file: string): Promise<number> {
  try {
    const st = await fsp.stat(file)
    return st.isFile() ? st.size : 0
  } catch {
    return 0
  }
}

/** Streaming sha1 of a file; returns lowercase hex. */
export function sha1File(file: string): Promise<string> {
  return new Promise((resolve, reject) => {
    const hash = createHash('sha1')
    const stream = createReadStream(file)
    stream.on('data', (chunk) => hash.update(chunk))
    stream.on('error', reject)
    stream.on('end', () => resolve(hash.digest('hex')))
  })
}

export async function readJson<T>(file: string, fallback: T): Promise<T> {
  try {
    const raw = await fsp.readFile(file, 'utf8')
    return JSON.parse(raw) as T
  } catch {
    return fallback
  }
}

let tmpCounter = 0

/**
 * Atomic JSON write: write a uniquely named temp file, then rename it over the
 * target.
 *
 * The temp name must be unique per call — two concurrent writers sharing
 * `<file>.tmp` made the second rename fail with `ENOENT` (the first one had
 * already moved the file away). Windows can also fail the rename while another
 * process holds the target open (antivirus, a second launcher), so retry a few
 * times before giving up.
 */
export async function writeJson(file: string, data: unknown): Promise<void> {
  const tmp = `${file}.${process.pid}-${++tmpCounter}-${Date.now()}.tmp`
  await ensureDir(file.replace(/[\\/][^\\/]+$/, ''))
  await fsp.writeFile(tmp, JSON.stringify(data, null, 2), 'utf8')
  let lastError: unknown = null
  for (let attempt = 0; attempt < 5; attempt += 1) {
    try {
      renameSync(tmp, file)
      return
    } catch (error) {
      lastError = error
      await fsp.rm(file, { force: true }).catch(() => undefined)
      await sleep(40 * (attempt + 1))
    }
  }
  await fsp.rm(tmp, { force: true }).catch(() => undefined)
  throw lastError instanceof Error ? lastError : new Error(String(lastError))
}

export async function readJsonOr<T>(file: string, factory: () => T): Promise<T> {
  const value = await readJson<T | undefined>(file, undefined as unknown as T)
  return value === undefined ? factory() : value
}

export async function removeIfExists(file: string): Promise<void> {
  await fsp.rm(file, { force: true, recursive: true })
}

export function sleep(ms: number): Promise<void> {
  return new Promise((r) => setTimeout(r, ms))
}

export async function freeSpaceBytes(dir: string): Promise<number> {
  try {
    const st = await fsp.statfs(dir)
    return Number(st.bavail) * Number(st.bsize)
  } catch {
    return Number.MAX_SAFE_INTEGER
  }
}
