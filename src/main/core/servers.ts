import { connect } from 'node:net'
import { promises as fsp } from 'node:fs'
import { dirname, join } from 'node:path'
import type { ServerEntry, ServerPing } from '@shared/types'
import { parseNbt, writeNbt, type CompoundTag, type NbtTag } from './nbt'
import { ensureDir, exists } from '../util/fsx'

/**
 * `servers.dat` handling (the multiplayer list shown in-game).
 *
 * Layout: a root compound with one `servers` list of compounds
 * `{ name: String, ip: String, icon?: String, acceptTextures?: Byte, hidden?: Byte }`.
 * PCL edits the same file, so anything we do not understand is preserved as-is.
 */

export type { ServerEntry, ServerPing }

const DAT = 'servers.dat'
const MAX_NAME = 64
const MAX_IP = 255

export function serversFile(gameDir: string): string {
  return join(gameDir, DAT)
}

function asString(tag: NbtTag | undefined): string | null {
  return tag && tag.type === 'string' ? tag.value : null
}

function asByte(tag: NbtTag | undefined): number | null {
  return tag && tag.type === 'byte' ? tag.value : null
}

/** Parse the raw file; exported separately so tests can feed fixed bytes. */
export function parseServers(input: Buffer): ServerEntry[] {
  const root = parseNbt(input)
  const list = root.value['servers']
  if (!list || list.type !== 'list') return []
  const out: ServerEntry[] = []
  for (const item of list.value) {
    if (item.type !== 'compound') continue
    const name = asString(item.value['name']) ?? ''
    const ip = asString(item.value['ip']) ?? ''
    if (!ip) continue
    const icon = asString(item.value['icon'])
    const accept = asByte(item.value['acceptTextures'])
    const hidden = asByte(item.value['hidden'])
    out.push({
      name,
      ip,
      ...(icon ? { icon } : {}),
      ...(accept !== null ? { acceptTextures: accept !== 0 } : {}),
      ...(hidden !== null ? { hidden: hidden !== 0 } : {})
    })
  }
  return out
}

/** Serialise to the exact byte layout Minecraft writes. */
export function encodeServers(list: ServerEntry[]): Buffer {
  const servers: NbtTag[] = list.map((server) => {
    const value: Record<string, NbtTag> = {
      name: { type: 'string', value: server.name || server.ip },
      ip: { type: 'string', value: server.ip }
    }
    if (server.icon) value['icon'] = { type: 'string', value: server.icon }
    // Minecraft itself omits these when the player never changed them, so keep
    // them optional: adding a byte that was not there would make the file differ
    // on every save and break byte-level round-trips.
    if (typeof server.acceptTextures === 'boolean') {
      value['acceptTextures'] = { type: 'byte', value: server.acceptTextures ? 1 : 0 }
    }
    if (typeof server.hidden === 'boolean') {
      value['hidden'] = { type: 'byte', value: server.hidden ? 1 : 0 }
    }
    return { type: 'compound', value } satisfies NbtTag
  })
  const root: CompoundTag = {
    type: 'compound',
    value: {
      servers: { type: 'list', elementType: 10, value: servers }
    }
  }
  return writeNbt(root)
}

/** Read the server list; a missing file means "no servers" (not an error). */
export async function readServers(gameDir: string): Promise<ServerEntry[]> {
  const file = serversFile(gameDir)
  if (!exists(file)) return []
  const raw = await fsp.readFile(file)
  if (raw.length === 0) return []
  return parseServers(raw)
}

/**
 * Write the list back, keeping one backup of the original file so a bad edit can
 * be undone by renaming `servers.dat.bak` back (Minecraft itself does not).
 */
export async function writeServers(gameDir: string, list: ServerEntry[]): Promise<void> {
  const file = serversFile(gameDir)
  await ensureDir(dirname(file))
  if (exists(file)) {
    const backup = `${file}.bak`
    // Only the first write creates the backup: later edits should not overwrite
    // the original the user might want back.
    if (!exists(backup)) await fsp.copyFile(file, backup).catch(() => undefined)
  }
  const tmp = `${file}.${process.pid}-${Date.now()}.tmp`
  await fsp.writeFile(tmp, encodeServers(list))
  await fsp.rename(tmp, file)
}

/** Validate one user-provided entry; returns an error message or null. */
export function validateServer(name: string, ip: string): string | null {
  const trimmedName = name.trim()
  const trimmedIp = ip.trim()
  if (!trimmedIp) return '服务器地址不能为空'
  if (trimmedIp.length > MAX_IP) return '服务器地址过长'
  if (trimmedName.length > MAX_NAME) return '服务器名称过长（最多 64 个字符）'
  if (/\s/.test(trimmedIp)) return '服务器地址不能包含空格'
  // `host`, `host:port` or an IPv6 literal in brackets — Minecraft accepts all.
  if (!/^[^\s:]+(:\d{1,5})?$|^\[[0-9a-fA-F:]+\](:\d{1,5})?$/.test(trimmedIp)) {
    return '服务器地址格式不对，示例：play.example.com 或 127.0.0.1:25565'
  }
  const portPart = /:(\d{1,5})$/.exec(trimmedIp)
  if (portPart) {
    const port = Number(portPart[1])
    if (port < 1 || port > 65535) return '端口必须在 1–65535 之间'
  }
  return null
}

function splitHostPort(ip: string): { host: string; port: number } {
  const bracketed = /^\[([^\]]+)\](?::(\d+))?$/.exec(ip)
  if (bracketed) return { host: bracketed[1] as string, port: Number(bracketed[2] ?? 25565) }
  const index = ip.lastIndexOf(':')
  if (index > 0) {
    const port = Number(ip.slice(index + 1))
    if (Number.isFinite(port)) return { host: ip.slice(0, index), port }
  }
  return { host: ip, port: 25565 }
}

/**
 * Measure the TCP handshake. Minecraft's list ping is a Minecraft-protocol
 * handshake; a plain TCP connect answers "is the port up" in a few ms and needs
 * no protocol code, which is what the launcher shows (0 = reachable).
 */
export function pingServer(ip: string, timeoutMs = 2500): Promise<number | null> {
  const { host, port } = splitHostPort(ip.trim())
  return new Promise((resolve) => {
    const started = Date.now()
    let settled = false
    const socket = connect({ host, port })
    const finish = (value: number | null): void => {
      if (settled) return
      settled = true
      socket.destroy()
      resolve(value)
    }
    socket.setTimeout(Math.max(500, timeoutMs))
    socket.once('connect', () => finish(Date.now() - started))
    socket.once('timeout', () => finish(null))
    socket.once('error', () => finish(null))
  })
}
