/**
 * Tiny WebDAV client for the cloud-save feature (P4).
 *
 * We only need a handful of verbs — PROPFIND, MKCOL, PUT, GET, DELETE — and
 * every mainstream WebDAV server (坚果云 / Nextcloud / 群晖 / Alist) speaks
 * them. Keeping this to `fetch` avoids pulling a SOAP-heavy dependency into the
 * main process and makes the whole thing unit-testable against a local mock.
 *
 * Conventions:
 *  - `base` is the collection URL the player configured (trailing slash added);
 *  - every other path is *relative* and slash-separated, e.g. `mcsave/1.20.1/saves.zip`;
 *  - credentials go through HTTP Basic, which is what those providers use.
 */

const TIMEOUT_MS = 20000

export interface DavAuth {
  url: string
  user?: string
  password?: string
}

export interface DavEntry {
  /** Last path segment, decoded. */
  name: string
  /** Path relative to the configured base, decoded, without a leading slash. */
  path: string
  isDir: boolean
  size: number
  lastModified: string | null
}

export class DavError extends Error {
  constructor(
    readonly status: number,
    message: string
  ) {
    super(message)
    this.name = 'DavError'
  }
}

/** `https://dav.jianguoyun.com/dav/` from anything the player typed. */
export function normalizeBase(url: string): string {
  const trimmed = url.trim()
  if (!trimmed) throw new Error('WebDAV 地址不能为空')
  let parsed: URL
  try {
    parsed = new URL(trimmed)
  } catch {
    throw new Error('WebDAV 地址格式不对，需要以 http:// 或 https:// 开头')
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    throw new Error('WebDAV 地址只支持 http / https')
  }
  const path = parsed.pathname.endsWith('/') ? parsed.pathname : `${parsed.pathname}/`
  return `${parsed.origin}${path}`
}

function authHeader(auth: DavAuth): Record<string, string> {
  if (!auth.user && !auth.password) return {}
  // RFC 7617: user:password, base64. Providers like 坚果云 use an app password.
  const raw = Buffer.from(`${auth.user ?? ''}:${auth.password ?? ''}`, 'utf8').toString('base64')
  return { authorization: `Basic ${raw}` }
}

function encodePath(relative: string): string {
  return relative
    .split('/')
    .filter((part) => part.length > 0)
    .map((part) => encodeURIComponent(part))
    .join('/')
}

function urlFor(auth: DavAuth, relative = ''): string {
  const base = normalizeBase(auth.url)
  const tail = encodePath(relative)
  return tail ? `${base}${tail}` : base
}

/** Turn a server-returned href into a path relative to `base`. */
function relativeFromHref(href: string, base: string): string {
  let path: string
  try {
    path = new URL(href, base).pathname
  } catch {
    path = href
  }
  const basePath = new URL(base).pathname
  let rel = path.startsWith(basePath) ? path.slice(basePath.length) : path
  rel = rel.replace(/^\/+/, '')
  return rel
    .split('/')
    .map((part) => {
      try {
        return decodeURIComponent(part)
      } catch {
        return part
      }
    })
    .join('/')
}

function describeStatus(status: number): string {
  if (status === 401 || status === 403) {
    return `认证失败（${status}）：检查账号和密码/应用密码；坚果云的密码不是登录密码，要去「安全选项 → 添加应用密码」生成`
  }
  if (status === 404) return '远程路径不存在（404）：检查地址是否写错，或先在网盘里建好目录'
  if (status === 507) return '网盘空间不足（507）'
  if (status >= 500) return `服务端错误（${status}）：稍后再试或换个节点`
  return `WebDAV 请求失败（${status}）`
}

async function dav(auth: DavAuth, method: string, relative = '', init: {
  body?: Buffer | string
  headers?: Record<string, string>
  timeoutMs?: number
} = {}): Promise<Response> {
  const res = await fetch(urlFor(auth, relative), {
    method,
    headers: {
      ...authHeader(auth),
      'user-agent': 'CMC-Launcher/0.1',
      ...(init.headers ?? {})
    },
    body: init.body as BodyInit | undefined,
    signal: AbortSignal.timeout(init.timeoutMs ?? TIMEOUT_MS)
  })
  return res
}

/** Minimal XML walker: enough for `<d:response>…</d:response>` blocks. */
function parsePropfind(xml: string, base: string): DavEntry[] {
  const entries: DavEntry[] = []
  const blocks = xml.match(/<(?:[a-zA-Z0-9]+:)?response\b[\s\S]*?<\/(?:[a-zA-Z0-9]+:)?response>/g) ?? []
  for (const block of blocks) {
    const href = block.match(/<(?:[a-zA-Z0-9]+:)?href>([\s\S]*?)<\/(?:[a-zA-Z0-9]+:)?href>/)?.[1]?.trim()
    if (!href) continue
    const path = relativeFromHref(href, base)
    if (!path) continue
    const name = path.split('/').pop() ?? path
    const isDir = /<(?:[a-zA-Z0-9]+:)?collection\b/.test(block)
    const size = Number(block.match(/<(?:[a-zA-Z0-9]+:)?getcontentlength>(\d+)/)?.[1] ?? 0)
    const lastModified =
      block.match(/<(?:[a-zA-Z0-9]+:)?getlastmodified>([\s\S]*?)<\/(?:[a-zA-Z0-9]+:)?getlastmodified>/)?.[1]?.trim() ??
      null
    entries.push({ name, path, isDir, size, lastModified })
  }
  return entries
}

export async function testConnection(auth: DavAuth): Promise<{ ok: true; entries: number } | { ok: false; message: string }> {
  try {
    const res = await dav(auth, 'PROPFIND', '', {
      headers: { depth: '1', 'content-type': 'application/xml; charset=utf-8' },
      body: '<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/></d:prop></d:propfind>'
    })
    if (res.status !== 207 && res.status !== 200) return { ok: false, message: describeStatus(res.status) }
    const xml = await res.text()
    return { ok: true, entries: parsePropfind(xml, normalizeBase(auth.url)).length }
  } catch (error) {
    return { ok: false, message: error instanceof Error ? error.message : String(error) }
  }
}

/** `true` when `relative` exists (file or collection). */
export async function exists(auth: DavAuth, relative: string): Promise<boolean> {
  const res = await dav(auth, 'PROPFIND', relative, {
    headers: { depth: '0', 'content-type': 'application/xml; charset=utf-8' },
    body: '<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/></d:prop></d:propfind>'
  })
  if (res.status === 404) return false
  if (res.status !== 207 && res.status !== 200) throw new DavError(res.status, describeStatus(res.status))
  return true
}

/** MKCOL one segment at a time; existing collections (405) are fine. */
export async function makeDirs(auth: DavAuth, relative: string): Promise<void> {
  const parts = relative.split('/').filter(Boolean)
  let current = ''
  for (const part of parts) {
    current = current ? `${current}/${part}` : part
    const res = await dav(auth, 'MKCOL', current)
    if (res.status === 201 || res.status === 204) continue
    if (res.status === 405) continue // already exists
    if (res.status === 409) throw new DavError(409, '父目录不存在（409）：检查地址层级')
    throw new DavError(res.status, describeStatus(res.status))
  }
}

export async function putFile(auth: DavAuth, relative: string, body: Buffer, timeoutMs?: number): Promise<void> {
  const res = await dav(auth, 'PUT', relative, {
    body,
    headers: { 'content-type': 'application/octet-stream' },
    timeoutMs
  })
  if (res.status !== 201 && res.status !== 204 && res.status !== 200) {
    throw new DavError(res.status, describeStatus(res.status))
  }
}

export async function getFile(auth: DavAuth, relative: string): Promise<Buffer> {
  const res = await dav(auth, 'GET', relative)
  if (res.status === 404) throw new DavError(404, '远程文件不存在（404）')
  if (res.status !== 200) throw new DavError(res.status, describeStatus(res.status))
  return Buffer.from(await res.arrayBuffer())
}

export async function deleteFile(auth: DavAuth, relative: string): Promise<void> {
  const res = await dav(auth, 'DELETE', relative)
  if (res.status === 404) return
  if (res.status !== 204 && res.status !== 200) throw new DavError(res.status, describeStatus(res.status))
}

export async function listDir(auth: DavAuth, relative = ''): Promise<DavEntry[]> {
  const res = await dav(auth, 'PROPFIND', relative, {
    headers: { depth: '1', 'content-type': 'application/xml; charset=utf-8' },
    body:
      '<?xml version="1.0"?><d:propfind xmlns:d="DAV:"><d:prop>' +
      '<d:resourcetype/><d:getcontentlength/><d:getlastmodified/></d:prop></d:propfind>'
  })
  if (res.status === 404) return []
  if (res.status !== 207 && res.status !== 200) throw new DavError(res.status, describeStatus(res.status))
  const base = normalizeBase(auth.url)
  const self = relative.replace(/\/+$/, '')
  return parsePropfind(await res.text(), base).filter((entry) => entry.path !== self)
}
