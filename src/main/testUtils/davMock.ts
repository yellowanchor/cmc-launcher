/**
 * Tiny WebDAV server used by the unit tests (PROPFIND / MKCOL / PUT / GET /
 * DELETE, HTTP Basic). Not shipped: it lives under `testUtils` and is only
 * imported from `*.test.ts`.
 */
import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http'
import type { AddressInfo } from 'node:net'

export interface DavMock {
  server: Server
  files: Map<string, Buffer>
  base: string
  stop(): Promise<void>
}

export async function startDavMock(options: {
  /** Mounted under `/dav`, so the client sees a non-root base like 坚果云. */
  user?: string
  password?: string
} = {}): Promise<DavMock> {
  const user = options.user ?? 'me'
  const password = options.password ?? 'secret'
  const expected = `Basic ${Buffer.from(`${user}:${password}`).toString('base64')}`
  const files = new Map<string, Buffer>()

  const decode = (url: string): string => {
    const path = decodeURIComponent(new URL(url, 'http://x').pathname)
    return path.replace(/^\/dav/, '').replace(/\/+$/, '')
  }
  const children = (base: string): string[] =>
    [...files.keys()].filter((key) => key !== base && key.startsWith(`${base}/`))
  const isCollection = (path: string): boolean =>
    path === '' || files.has(`${path}/`) || children(path).length > 0

  const propfind = (base: string, depth: string): string => {
    const hrefs = [base, ...(depth === '0' ? [] : children(base))]
    const body = hrefs
      .map((href) => {
        const dir = isCollection(href)
        const size = files.get(href)?.length
        return (
          '<d:response><d:href>' +
          encodeURI(`/dav/${href}`).replace(/%2F/g, '/') +
          '</d:href><d:propstat><d:prop><d:resourcetype>' +
          (dir ? '<d:collection/>' : '') +
          '</d:resourcetype>' +
          (size === undefined ? '' : `<d:getcontentlength>${size}</d:getcontentlength>`) +
          '<d:getlastmodified>Mon, 01 Dec 2025 12:00:00 GMT</d:getlastmodified>' +
          '</d:prop></d:propstat></d:response>'
        )
      })
      .join('')
    return `<?xml version="1.0"?><d:multistatus xmlns:d="DAV:">${body}</d:multistatus>`
  }

  const server = createServer((req: IncomingMessage, res: ServerResponse) => {
    if (req.headers['authorization'] !== expected) {
      res.writeHead(401).end('unauthorized')
      return
    }
    const path = decode(req.url ?? '/')
    if (req.method === 'PROPFIND') {
      const exists = files.has(path) || isCollection(path)
      if (!exists) {
        res.writeHead(404).end()
        return
      }
      res.writeHead(207, { 'content-type': 'application/xml' }).end(propfind(path, String(req.headers['depth'] ?? '1')))
      return
    }
    if (req.method === 'MKCOL') {
      if (isCollection(path)) {
        res.writeHead(405).end()
        return
      }
      files.set(`${path}/`, Buffer.alloc(0))
      res.writeHead(201).end()
      return
    }
    if (req.method === 'PUT') {
      const chunks: Buffer[] = []
      req.on('data', (chunk: Buffer) => chunks.push(chunk))
      req.on('end', () => {
        files.set(path, Buffer.concat(chunks))
        res.writeHead(201).end()
      })
      return
    }
    if (req.method === 'GET') {
      const body = files.get(path)
      if (!body) {
        res.writeHead(404).end()
        return
      }
      res.writeHead(200).end(body)
      return
    }
    if (req.method === 'DELETE') {
      const removed = files.delete(path)
      for (const key of [...files.keys()]) if (key.startsWith(`${path}/`)) files.delete(key)
      res.writeHead(removed ? 204 : 404).end()
      return
    }
    res.writeHead(405).end()
  })

  await new Promise<void>((resolve) => server.listen(0, '127.0.0.1', resolve))
  const { port } = server.address() as AddressInfo
  return {
    server,
    files,
    base: `http://127.0.0.1:${port}/dav/`,
    stop: () => new Promise<void>((resolve) => server.close(() => resolve()))
  }
}
