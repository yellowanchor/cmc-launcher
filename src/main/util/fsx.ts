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

/** Atomic JSON write: write to `<file>.tmp` then rename over the target. */
export async function writeJson(file: string, data: unknown): Promise<void> {
  const tmp = `${file}.tmp`
  await ensureDir(file.replace(/[\\/][^\\/]+$/, ''))
  await fsp.writeFile(tmp, JSON.stringify(data, null, 2), 'utf8')
  try {
    renameSync(tmp, file)
  } catch {
    await fsp.rm(file, { force: true })
    renameSync(tmp, file)
  }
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
