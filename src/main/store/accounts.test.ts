import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { mkdtempSync, rmSync } from 'node:fs'
import { join } from 'node:path'
import { tmpdir } from 'node:os'

/**
 * `CMC_DATA_DIR` must be set before any module calls `getPaths()`, because the
 * paths module caches the resolved root for the lifetime of the process.
 */
const dataRoot = mkdtempSync(join(tmpdir(), 'cmc-accounts-'))
process.env['CMC_DATA_DIR'] = dataRoot

const accounts = await import('./accounts')

beforeAll(() => {
  process.env['CMC_DATA_DIR'] = dataRoot
})

afterAll(() => {
  rmSync(dataRoot, { recursive: true, force: true })
})

describe('normalizeAccounts', () => {
  it('returns an empty file for junk input', () => {
    const file = accounts.normalizeAccounts(null)
    expect(file.accounts).toEqual([])
    expect(file.current).toBeNull()
  })

  it('repairs entries with missing fields', () => {
    const file = accounts.normalizeAccounts({
      accounts: [{ name: 'Steve' }, { nope: true }, { name: 'Alex', type: 'msa' }]
    })
    expect(file.accounts).toHaveLength(2)
    expect(file.accounts[0]?.type).toBe('offline')
    expect(file.accounts[0]?.uuid).toMatch(/^[0-9a-f-]{36}$/)
    expect(file.current).toBe(file.accounts[0]?.id)
  })

  it('drops a dangling current pointer', () => {
    const file = accounts.normalizeAccounts({ current: 'gone', accounts: [{ name: 'Steve' }] })
    expect(file.current).toBe(file.accounts[0]?.id)
  })
})

describe('account storage', () => {
  it('adds, reuses and removes offline accounts', async () => {
    const created = await accounts.addOfflineAccount('Steve')
    expect(created.accounts).toHaveLength(1)
    expect(created.current).toBe(created.accounts[0]?.id)

    // Same name (case-insensitive) refreshes instead of duplicating.
    const again = await accounts.addOfflineAccount('steve')
    expect(again.accounts).toHaveLength(1)
    expect(again.accounts[0]?.name).toBe('steve')

    const second = await accounts.addOfflineAccount('Alex')
    expect(second.accounts).toHaveLength(2)
    expect(second.current).toBe(second.accounts[0]?.id)

    const removed = await accounts.removeAccount(second.current as string)
    expect(removed.accounts).toHaveLength(1)
    expect(removed.current).toBe(removed.accounts[0]?.id)
    expect(accounts.currentAccount(removed)?.name).toBe('steve')
  })

  it('persists accounts to CMC/accounts.json', async () => {
    await accounts.addOfflineAccount('Notch')
    const reloaded = await accounts.loadAccounts()
    expect(reloaded.accounts.some((a) => a.name === 'Notch')).toBe(true)
  })

  it('rejects invalid names', async () => {
    await expect(accounts.addOfflineAccount('a')).rejects.toThrow()
    await expect(accounts.addOfflineAccount('bad name')).rejects.toThrow()
  })
})

describe('renameAccount', () => {
  it('renames an offline account and re-derives its uuid', async () => {
    const added = await accounts.addOfflineAccount('Renamer')
    const id = added.current as string
    const before = added.accounts.find((entry) => entry.id === id)
    const renamed = await accounts.renameAccount(id, 'Renamed')
    const after = renamed.accounts.find((entry) => entry.id === id)
    expect(after?.name).toBe('Renamed')
    expect(after?.uuid).not.toBe(before?.uuid)
    expect(renamed.current).toBe(id)
  })

  it('rejects names the offline login rule refuses', async () => {
    const added = await accounts.addOfflineAccount('BadName')
    await expect(accounts.renameAccount(added.current as string, 'a')).rejects.toThrow()
  })
})
