import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'
import { normalizeBase, exists, makeDirs, putFile, getFile, deleteFile, listDir, testConnection, DavError } from './webdav'

/**
 * A deliberately tiny WebDAV server: just the verbs `webdav.ts` uses.
 * Files live in a Map, collections are implicit prefixes — enough to exercise
 * path encoding, MKCOL idempotency, 401 handling and PROPFIND parsing.
 */
function makeServer(): { server: Server; map: Map<string, Buffer> } {
  const map = new Map<string, Buffer>()
  const decode = (url: string) => {
    const path = decodeURIComponent(new URL(url, 'http://x').pathname)
    return path.replace(/^\/dav/, '').replace(/\/+$/, '')
  }
  const propfind = (base: string, depth: string) => {
    const hrefs = [base]
    if (depth !== '0') {
      for (const key of map.keys()) {
        if (key !== base && key.startsWith(`${base}/`)) hrefs.push(key)
      }
    }
    const responses = hrefs
      .map((href) => {
        const isDir = [...map.keys()].some((key) => key.startsWith(`${href}/`)) || href === base
        return (
          '<d:response><d:href>' +
          encodeURI(href || '/') +
          '</d:href><d:propstat><d:prop><d:resourcetype>' +
          (isDir ? '<d:collection/>' : '') +
          '</d:resourcetype>' +
          (map.get(href) ? `<d:getcontentlength>${map.get(href)!.length}</d:getcontentlength>` : '') +
          '<d:getlastmodified>Mon, 01 Dec 2025 12:00:00 GMT</d:getlastmodified>' +
          '</d:prop></d:propstat></d:response>'
        )
      })
      .join('')
    return `<?xml version="1.0"?><d:multistatus xmlns:d="DAV:">${responses}</d:multistatus>`
  }

  const server = createServer((req: IncomingMessage, res: ServerResponse) => {
    if (req.headers['authorization'] !== `Basic ${Buffer.from('me:secret').toString('base64')}`) {
      res.writeHead(401).end('nope')
      return
    }
    const path = decode(req.url ?? '/')
    if (req.method === 'PROPFIND') {
      const known = map.has(path) || path === '' || [...map.keys()].some((key) => key.startsWith(`${path}/`))
      if (!known) {
        res.writeHead(404).end()
        return
      }
      res.writeHead(207, { 'content-type': 'application/xml' }).end(propfind(path, String(req.headers['depth'] ?? '1')))
      return
    }
    if (req.method === 'MKCOL') {
      if (map.has(path)) {
        res.writeHead(405).end()
        return
      }
      res.writeHead(201).end()
      return
    }
    if (req.method === 'PUT') {
      const chunks: Buffer[] = []
      req.on('data', (chunk: Buffer) => chunks.push(chunk))
      req.on('end', () => {
        map.set(path, Buffer.concat(chunks))
        res.writeHead(201).end()
      })
      return
    }
    if (req.method === 'GET') {
      const body = map.get(path)
      if (!body) {
        res.writeHead(404).end()
        return
      }
      res.writeHead(200).end(body)
      return
    }
    if (req.method === 'DELETE') {
      if (!map.delete(path)) {
        res.writeHead(404).end()
        return
      }
      res.writeHead(204).end()
      return
    }
    res.writeHead(405).end()
  })
  return { server, map }
}

let server: Server
let base = ''
const map = new Map<string, Buffer>()
const auth = () => ({ url: base, user: 'me', password: 'secret' })
const bad = () => ({ url: base, user: 'me', password: 'wrong' })

beforeAll(async () => {
  const made = makeServer()
  server = made.server
  Object.assign(map, made.map)
  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve))
  const { port } = server.address() as AddressInfo
  base = `http://127.0.0.1:${port}/dav/`
})

afterAll(async () => {
  await new Promise<void>((resolve) => server.close(() => resolve()))
})

describe('normalizeBase', () => {
  it('adds a trailing slash and keeps the path', () => {
    expect(normalizeBase('https://dav.jianguoyun.com/dav')).toBe('https://dav.jianguoyun.com/dav/')
    expect(normalizeBase(' https://x.y/dav/ ')).toBe('https://x.y/dav/')
  })

  it('rejects non-http protocols and junk', () => {
    expect(() => normalizeBase('ftp://x')).toThrow()
    expect(() => normalizeBase('not a url')).toThrow()
    expect(() => normalizeBase('')).toThrow()
  })
})

describe('WebDAV round-trip', () => {
  it('reports a working connection', async () => {
    const result = await testConnection(auth())
    expect(result.ok).toBe(true)
  })

  it('maps 401 to a helpful message', async () => {
    const result = await testConnection(bad())
    expect(result.ok).toBe(false)
    if (!result.ok) expect(result.message).toContain('认证失败')
    await expect(getFile(bad(), 'x.txt')).rejects.toBeInstanceOf(DavError)
  })

  it('creates directories idempotently and lists files', async () => {
    await makeDirs(auth(), 'mcsave/1.20.1')
    await makeDirs(auth(), 'mcsave/1.20.1') // 405 must be tolerated
    await putFile(auth(), 'mcsave/1.20.1/saves.zip', Buffer.from('zip!'))
    await putFile(auth(), 'mcsave/1.20.1/manifest.json', Buffer.from('{}'))
    const entries = await listDir(auth(), 'mcsave/1.20.1')
    const names = entries.map((entry) => entry.name).sort()
    expect(names).toEqual(['manifest.json', 'saves.zip'])
    expect(entries.find((entry) => entry.name === 'saves.zip')?.size).toBe(4)
  })

  it('reads, overwrites and deletes a file', async () => {
    const path = 'mcsave/1.20.1/saves.zip'
    expect((await getFile(auth(), path)).toString()).toBe('zip!')
    await putFile(auth(), path, Buffer.from('zip2'))
    expect((await getFile(auth(), path)).toString()).toBe('zip2')
    expect(await exists(auth(), path)).toBe(true)
    await deleteFile(auth(), path)
    expect(await exists(auth(), path)).toBe(false)
    await deleteFile(auth(), path) // deleting twice is fine
  })

  it('encodes non-ASCII names', async () => {
    await putFile(auth(), 'mcsave/中文 存档/saves.zip', Buffer.from('x'))
    const entries = await listDir(auth(), 'mcsave/中文 存档')
    expect(entries[0]?.name).toBe('saves.zip')
  })
})
