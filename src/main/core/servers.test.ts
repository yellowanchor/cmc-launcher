import { mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterEach, describe, expect, it } from 'vitest'
import {
  encodeServers,
  parseServers,
  pingServer,
  readServers,
  serversFile,
  validateServer,
  writeServers,
  type ServerEntry
} from './servers'
import { exists } from '../util/fsx'

let dirs: string[] = []

async function tempDir(): Promise<string> {
  const dir = await mkdtemp(join(tmpdir(), 'cmc-servers-'))
  dirs.push(dir)
  return dir
}

afterEach(async () => {
  await Promise.all(dirs.map((dir) => rm(dir, { recursive: true, force: true })))
  dirs = []
})

describe('servers.dat encoding', () => {
  it('round-trips the list, including icons and flags', () => {
    const list: ServerEntry[] = [
      { name: '本地', ip: '127.0.0.1:25565', acceptTextures: true },
      { name: '带图标', ip: 'play.example.com', icon: 'iVBORw0KGgo=', hidden: false }
    ]
    expect(parseServers(encodeServers(list))).toEqual(list)
  })

  it('writes the expected binary shape (root compound, servers list)', () => {
    const buf = encodeServers([{ name: 'a', ip: 'b' }])
    // 10 = compound, 0x0000 = empty root name, then TAG_String "servers"
    expect(buf[0]).toBe(10)
    expect(buf.readUInt16BE(1)).toBe(0)
    expect(buf[3]).toBe(9)
    expect(buf.toString('utf8', 6, 13)).toBe('servers')
    // The list's element type is TAG_Compound (10).
    expect(buf[13]).toBe(10)
  })

  it('returns an empty list for an empty file', async () => {
    const dir = await tempDir()
    expect(await readServers(dir)).toEqual([])
    await writeFile(serversFile(dir), '')
    expect(await readServers(dir)).toEqual([])
  })

  it('backs up the original file only once', async () => {
    const dir = await tempDir()
    await writeServers(dir, [{ name: 'one', ip: '1.1.1.1' }])
    await writeServers(dir, [{ name: 'two', ip: '2.2.2.2' }])
    await writeServers(dir, [{ name: 'three', ip: '3.3.3.3' }])
    const backup = await readFile(`${serversFile(dir)}.bak`)
    expect(parseServers(backup)).toEqual([{ name: 'one', ip: '1.1.1.1' }])
    expect(await readServers(dir)).toEqual([{ name: 'three', ip: '3.3.3.3' }])
    expect(exists(`${serversFile(dir)}.bak`)).toBe(true)
  })
})

describe('validateServer', () => {
  it('accepts host, host:port and IPv6 literals', () => {
    expect(validateServer('本地', '127.0.0.1')).toBeNull()
    expect(validateServer('', 'play.example.com:25565')).toBeNull()
    expect(validateServer('v6', '[::1]:25565')).toBeNull()
  })

  it('rejects empty, spaced and out-of-range inputs', () => {
    expect(validateServer('x', '')).toMatch(/不能为空/)
    expect(validateServer('x', 'a b')).toMatch(/空格/)
    expect(validateServer('x', 'host:99999')).toMatch(/端口/)
    expect(validateServer('x', 'http://example.com')).toMatch(/格式/)
  })
})

describe('pingServer', () => {
  it('returns null for a port nothing listens on', async () => {
    expect(await pingServer('127.0.0.1:1', 300)).toBeNull()
  })
})
