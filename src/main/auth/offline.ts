import { createHash } from 'node:crypto'
import type { LaunchAccount } from '../core/launch'

/** Offline UUID is MD5 of `OfflinePlayer:<name>` with version/variant bits fixed. */
export function offlineUuid(name: string): string {
  const hash = createHash('md5').update(`OfflinePlayer:${name}`, 'utf8').digest()
  hash[6] = (hash[6] & 0x0f) | 0x30
  hash[8] = (hash[8] & 0x3f) | 0x80
  const hex = hash.toString('hex')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

export function offlineAccount(name: string): LaunchAccount {
  const trimmed = name.trim()
  if (!/^[A-Za-z0-9_]{3,16}$/.test(trimmed)) {
    throw new Error('离线用户名需为 3–16 位字母、数字或下划线')
  }
  return {
    name: trimmed,
    uuid: offlineUuid(trimmed),
    accessToken: '0',
    userType: 'legacy'
  }
}
