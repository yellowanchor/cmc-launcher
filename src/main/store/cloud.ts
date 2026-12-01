/**
 * WebDAV credential storage for cloud saves.
 *
 * The URL / user / remote folder are ordinary settings; the password must never
 * land in `settings.json`, so it goes through Electron's `safeStorage` (DPAPI on
 * Windows) into `CMC/cloud.json`. If DPAPI is unavailable we refuse to write
 * plaintext — same rule the AI feature follows.
 */
import { safeStorage } from 'electron'
import { join } from 'node:path'
import { getPaths } from '../paths'
import { readJson, writeJson } from '../util/fsx'

interface CloudSecretFile {
  version: 1
  scheme?: 'dpapi' | 'plain'
  data?: string
}

export function cloudSecretFile(): string {
  return join(getPaths().dataDir, 'cloud.json')
}

async function readSecret(): Promise<CloudSecretFile> {
  return readJson<CloudSecretFile>(cloudSecretFile(), { version: 1 })
}

export async function hasCloudPassword(): Promise<boolean> {
  return Boolean((await readSecret()).data)
}

/** Returns the decrypted password, or '' when nothing is stored. */
export async function getCloudPassword(): Promise<string> {
  const file = await readSecret()
  if (!file.data) return ''
  try {
    if (file.scheme === 'dpapi') {
      return safeStorage.decryptString(Buffer.from(file.data, 'base64'))
    }
    return Buffer.from(file.data, 'base64').toString('utf8')
  } catch {
    return ''
  }
}

export async function setCloudPassword(value: string): Promise<{ ok: boolean; error?: string }> {
  if (!value) {
    await writeJson(cloudSecretFile(), { version: 1 })
    return { ok: true }
  }
  if (safeStorage.isEncryptionAvailable()) {
    await writeJson(cloudSecretFile(), {
      version: 1,
      scheme: 'dpapi',
      data: safeStorage.encryptString(value).toString('base64')
    })
    return { ok: true }
  }
  return { ok: false, error: '系统不支持加密存储（DPAPI 不可用），已拒绝把 WebDAV 密码写到磁盘。' }
}
