import { randomUUID } from 'node:crypto'
import type { AccountType } from '@shared/types'
import { getPaths } from '../paths'
import { readJson, writeJson } from '../util/fsx'
import { offlineAccount, offlineUuid } from '../auth/offline'

/**
 * One remembered account. Tokens are only meaningful for online accounts and
 * are filled in by P5 (Microsoft device-code flow / authlib-injector); the
 * offline entries never carry secrets, so the file stays readable JSON.
 */
export interface StoredAccount {
  id: string
  name: string
  type: AccountType
  /** Minecraft profile UUID (offline accounts derive it from the name). */
  uuid: string
  /** Epoch ms of the last successful login. */
  lastUsed: number
  /** Skin site home page, e.g. https://littleskin.cn/api/yggdrasil */
  authlibServer?: string
  /** Reserved for P5: encrypted (safeStorage) MS/Xbox tokens. */
  tokens?: string
}

export interface AccountsFile {
  version: 1
  /** id of the account that is currently selected */
  current: string | null
  accounts: StoredAccount[]
}

const EMPTY: AccountsFile = { version: 1, current: null, accounts: [] }

export function normalizeAccounts(raw: unknown): AccountsFile {
  if (!raw || typeof raw !== 'object') return { ...EMPTY, accounts: [] }
  const data = raw as Partial<AccountsFile>
  const accounts = Array.isArray(data.accounts)
    ? data.accounts
        .filter((a): a is StoredAccount => !!a && typeof a === 'object' && typeof a.name === 'string' && !!a.name)
        .map((a) => ({
          id: typeof a.id === 'string' && a.id ? a.id : randomUUID(),
          name: a.name,
          type: (a.type ?? 'offline') as AccountType,
          uuid: typeof a.uuid === 'string' && a.uuid ? a.uuid : offlineUuid(a.name),
          lastUsed: typeof a.lastUsed === 'number' ? a.lastUsed : 0,
          authlibServer: typeof a.authlibServer === 'string' ? a.authlibServer : undefined,
          tokens: typeof a.tokens === 'string' ? a.tokens : undefined
        }))
    : []
  const current =
    typeof data.current === 'string' && accounts.some((a) => a.id === data.current) ? data.current : (accounts[0]?.id ?? null)
  return { version: 1, current, accounts }
}

export async function loadAccounts(): Promise<AccountsFile> {
  const raw = await readJson<unknown>(getPaths().accountsFile, null)
  return normalizeAccounts(raw)
}

export async function saveAccounts(file: AccountsFile): Promise<AccountsFile> {
  const normalized = normalizeAccounts(file)
  await writeJson(getPaths().accountsFile, normalized)
  return normalized
}

/** Add (or refresh) an offline account and select it. */
export async function addOfflineAccount(name: string): Promise<AccountsFile> {
  const trimmed = name.trim()
  offlineAccount(trimmed) // validates the 3-16 [A-Za-z0-9_] rule
  const file = await loadAccounts()
  const existing = file.accounts.find((a) => a.type === 'offline' && a.name.toLowerCase() === trimmed.toLowerCase())
  const account: StoredAccount = {
    id: existing?.id ?? randomUUID(),
    name: trimmed,
    type: 'offline',
    uuid: offlineUuid(trimmed),
    lastUsed: Date.now()
  }
  const accounts = existing
    ? file.accounts.map((a) => (a.id === account.id ? account : a))
    : [account, ...file.accounts]
  return saveAccounts({ version: 1, current: account.id, accounts })
}


/** Rename an offline account (MSA / authlib names come from the server). */
export async function renameAccount(id: string, name: string): Promise<AccountsFile> {
  const trimmed = name.trim()
  offlineAccount(trimmed) // validates the 3-16 [A-Za-z0-9_] rule
  const file = await loadAccounts()
  const target = file.accounts.find((a) => a.id === id)
  if (!target || target.type !== 'offline') return file
  return saveAccounts({
    version: 1,
    current: file.current,
    accounts: file.accounts.map((a) =>
      a.id === id ? { ...a, name: trimmed, uuid: offlineUuid(trimmed), lastUsed: Date.now() } : a
    )
  })
}

export async function selectAccount(id: string): Promise<AccountsFile> {
  const file = await loadAccounts()
  if (!file.accounts.some((a) => a.id === id)) return file
  return saveAccounts({
    version: 1,
    current: id,
    accounts: file.accounts.map((a) => (a.id === id ? { ...a, lastUsed: Date.now() } : a))
  })
}

export async function removeAccount(id: string): Promise<AccountsFile> {
  const file = await loadAccounts()
  const accounts = file.accounts.filter((a) => a.id !== id)
  const current = file.current === id ? (accounts[0]?.id ?? null) : file.current
  return saveAccounts({ version: 1, current, accounts })
}

export function currentAccount(file: AccountsFile): StoredAccount | null {
  return file.accounts.find((a) => a.id === file.current) ?? null
}
