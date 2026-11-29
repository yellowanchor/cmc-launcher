/**
 * Minimal ZIP reader — enough to pull one small file (pack.png, icons) out of a
 * resource pack or mod jar without unpacking the whole archive.
 *
 * We deliberately avoid a dependency: archives in `mods/`, `resourcepacks/` and
 * `shaderpacks/` are plain ZIPs, so scanning the central directory + one
 * `inflateRaw` call is all a launcher needs for thumbnails. Files above
 * `maxBytes` are rejected before inflating so a 200 MB pack cannot blow up the
 * main process.
 */
import { open } from 'node:fs/promises'
import { inflateRawSync } from 'node:zlib'

const EOCD_SIGNATURE = 0x06054b50
const CENTRAL_SIGNATURE = 0x02014b50
const LOCAL_SIGNATURE = 0x04034b50
const EOCD_MIN_SIZE = 22
const MAX_EOCD_SCAN = 66_000

interface Entry {
  name: string
  method: number
  compressedSize: number
  size: number
  localOffset: number
}

/** Read the central directory and return the entries we can index. */
async function readEntries(path: string): Promise<Entry[]> {
  const handle = await open(path, 'r')
  try {
    const { size } = await handle.stat()
    const tailLength = Math.min(size, MAX_EOCD_SCAN)
    const tail = Buffer.alloc(tailLength)
    await handle.read(tail, 0, tailLength, size - tailLength)

    let eocd = -1
    for (let i = tail.length - EOCD_MIN_SIZE; i >= 0; i -= 1) {
      if (tail.readUInt32LE(i) === EOCD_SIGNATURE) {
        eocd = i
        break
      }
    }
    if (eocd < 0) throw new Error('不是有效的 ZIP 文件')
    const count = tail.readUInt16LE(eocd + 10)
    const directorySize = tail.readUInt32LE(eocd + 12)
    const directoryOffset = tail.readUInt32LE(eocd + 16)
    if (count === 0 || directoryOffset + directorySize > size) {
      throw new Error('ZIP 中央目录损坏')
    }

    const directory = Buffer.alloc(directorySize)
    await handle.read(directory, 0, directorySize, directoryOffset)

    const entries: Entry[] = []
    let cursor = 0
    for (let index = 0; index < count; index += 1) {
      if (cursor + 46 > directory.length || directory.readUInt32LE(cursor) !== CENTRAL_SIGNATURE) break
      const method = directory.readUInt16LE(cursor + 10)
      const compressedSize = directory.readUInt32LE(cursor + 20)
      const size2 = directory.readUInt32LE(cursor + 24)
      const nameLength = directory.readUInt16LE(cursor + 28)
      const extraLength = directory.readUInt16LE(cursor + 30)
      const commentLength = directory.readUInt16LE(cursor + 32)
      const localOffset = directory.readUInt32LE(cursor + 42)
      const name = directory
        .subarray(cursor + 46, cursor + 46 + nameLength)
        .toString('utf8')
      entries.push({ name, method, compressedSize, size: size2, localOffset })
      cursor += 46 + nameLength + extraLength + commentLength
    }
    return entries
  } finally {
    await handle.close()
  }
}

/** Extract one entry by exact name (case-insensitive). Returns `null` if absent. */
export async function readZipEntry(
  path: string,
  wanted: string,
  maxBytes = 1_500_000
): Promise<Buffer | null> {
  const target = wanted.toLowerCase()
  const entries = await readEntries(path)
  const entry = entries.find((item) => item.name.toLowerCase() === target)
  if (!entry) return null
  if (entry.size > maxBytes) return null
  if (entry.method !== 0 && entry.method !== 8) return null

  const handle = await open(path, 'r')
  try {
    const header = Buffer.alloc(30)
    await handle.read(header, 0, 30, entry.localOffset)
    if (header.readUInt32LE(0) !== LOCAL_SIGNATURE) return null
    const nameLength = header.readUInt16LE(26)
    const extraLength = header.readUInt16LE(28)
    const dataStart = entry.localOffset + 30 + nameLength + extraLength

    const raw = Buffer.alloc(entry.compressedSize)
    await handle.read(raw, 0, entry.compressedSize, dataStart)
    if (entry.method === 0) return raw
    const inflated = inflateRawSync(raw)
    return inflated.length > maxBytes ? null : inflated
  } finally {
    await handle.close()
  }
}

/** First existing entry whose name is in `wanted` (ordered by preference). */
export async function readFirstZipEntry(
  path: string,
  wanted: string[],
  maxBytes = 1_500_000
): Promise<Buffer | null> {
  const entries = await readEntries(path)
  const lower = new Map(entries.map((entry) => [entry.name.toLowerCase(), entry.name]))
  for (const candidate of wanted) {
    const actual = lower.get(candidate.toLowerCase())
    if (actual) return readZipEntry(path, actual, maxBytes)
  }
  return null
}
