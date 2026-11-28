import { describe, expect, it } from 'vitest'
import { createHash } from 'node:crypto'
import { offlineAccount, offlineUuid } from './offline'

/** Reference implementation of the "offline player" UUID. */
function expectedUuid(name: string): string {
  const bytes = createHash('md5').update(`OfflinePlayer:${name}`, 'utf8').digest()
  bytes[6] = ((bytes[6] ?? 0) & 0x0f) | 0x30
  bytes[8] = ((bytes[8] ?? 0) & 0x3f) | 0x80
  const hex = bytes.toString('hex')
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`
}

describe('offlineUuid', () => {
  it('matches the MD5 name-based UUID layout', () => {
    expect(offlineUuid('Notch')).toBe(expectedUuid('Notch'))
    expect(offlineUuid('Notch')).toMatch(/^[0-9a-f]{8}-[0-9a-f]{4}-3[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/)
  })

  it('is stable and name sensitive', () => {
    expect(offlineUuid('Steve')).toBe(offlineUuid('Steve'))
    expect(offlineUuid('Steve')).not.toBe(offlineUuid('Alex'))
  })
})

describe('offlineAccount', () => {
  it('rejects names Minecraft would refuse', () => {
    expect(() => offlineAccount('ab')).toThrow()
    expect(() => offlineAccount('has space')).toThrow()
    expect(() => offlineAccount('x'.repeat(17))).toThrow()
  })

  it('produces a legacy account usable without a session', () => {
    const account = offlineAccount('SmokeBot')
    expect(account).toMatchObject({ name: 'SmokeBot', accessToken: '0', userType: 'legacy' })
    expect(account.uuid).toBe(offlineUuid('SmokeBot'))
  })
})
