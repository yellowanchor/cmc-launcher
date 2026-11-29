import { createHash } from 'node:crypto'
import { promises as fsp } from 'node:fs'
import { basename, join } from 'node:path'
import { safeStorage } from 'electron'
import type { AgentPreset, AiConfig } from '@shared/ai'
import { defaultAiConfig, normalizeAiConfig } from '@shared/ai'
import { electronApp } from '../electron'
import { getPaths } from '../paths'
import { ensureDir, readJson, writeJson } from '../util/fsx'

/** Where the AI feature keeps its own files (config, keys, agents, reports). */
export function aiDir(): string {
  return join(getPaths().dataDir, 'ai')
}

export function aiConfigFile(): string {
  return join(aiDir(), 'config.json')
}

export function aiKeysFile(): string {
  return join(aiDir(), 'keys.json')
}

export function aiAgentsDir(): string {
  return join(aiDir(), 'agents')
}

export function aiReportsDir(): string {
  return join(aiDir(), 'reports')
}

function keyId(kind: 'http' | 'anthropic'): string {
  return kind
}

interface StoredKey {
  scheme: 'dpapi' | 'plain'
  data: string
}

interface KeysFile {
  version: 1
  keys: Record<string, StoredKey>
}

async function readKeys(): Promise<KeysFile> {
  return readJson<KeysFile>(aiKeysFile(), { version: 1, keys: {} })
}

export async function loadAiConfig(): Promise<AiConfig> {
  const raw = await readJson<unknown>(aiConfigFile(), null)
  return raw ? normalizeAiConfig(raw) : defaultAiConfig()
}

/** Field-wise merge on top of the stored config, then write it back normalized. */
export async function saveAiConfig(patch: Partial<AiConfig>): Promise<AiConfig> {
  const current = await loadAiConfig()
  const merged = normalizeAiConfig({
    ...current,
    ...patch,
    http: { ...current.http, ...(patch.http ?? {}) },
    anthropic: { ...current.anthropic, ...(patch.anthropic ?? {}) },
    agent: { ...current.agent, ...(patch.agent ?? {}) },
    include: { ...current.include, ...(patch.include ?? {}) }
  })
  await ensureDir(aiDir())
  await writeJson(aiConfigFile(), merged)
  return merged
}

/**
 * Store an API key.
 *
 * Windows always has DPAPI, so `safeStorage` should be available. If it is not,
 * we refuse to write plaintext: the caller has to surface that to the player
 * (the key then lives only in this session's memory).
 */
export async function setApiKey(
  kind: 'http' | 'anthropic',
  value: string,
  allowPlain = false
): Promise<{ ok: boolean; scheme?: 'dpapi' | 'plain'; error?: string }> {
  const file = await readKeys()
  const id = keyId(kind)
  if (!value) {
    delete file.keys[id]
    await writeJson(aiKeysFile(), file)
    return { ok: true }
  }
  if (safeStorage.isEncryptionAvailable()) {
    const encrypted = safeStorage.encryptString(value).toString('base64')
    file.keys[id] = { scheme: 'dpapi', data: encrypted }
    await writeJson(aiKeysFile(), file)
    return { ok: true, scheme: 'dpapi' }
  }
  if (!allowPlain) {
    return { ok: false, error: '系统不支持加密存储（DPAPI 不可用），已拒绝把密钥以明文写进磁盘。' }
  }
  file.keys[id] = { scheme: 'plain', data: Buffer.from(value, 'utf8').toString('base64') }
  await writeJson(aiKeysFile(), file)
  return { ok: true, scheme: 'plain' }
}

export async function getApiKey(kind: 'http' | 'anthropic'): Promise<string | null> {
  const file = await readKeys()
  const stored = file.keys[keyId(kind)]
  if (!stored) return null
  try {
    if (stored.scheme === 'dpapi') {
      return safeStorage.decryptString(Buffer.from(stored.data, 'base64'))
    }
    return Buffer.from(stored.data, 'base64').toString('utf8')
  } catch {
    return null
  }
}

export async function hasApiKey(kind: 'http' | 'anthropic'): Promise<boolean> {
  return (await getApiKey(kind)) !== null
}

export async function clearApiKey(kind: 'http' | 'anthropic'): Promise<void> {
  const file = await readKeys()
  delete file.keys[keyId(kind)]
  await writeJson(aiKeysFile(), file)
}

/** Masked form for the UI (`sk-…abcd`), never the real key. */
export function maskKey(value: string | null): string {
  if (!value) return ''
  if (value.length <= 8) return '…'
  return `${value.slice(0, 3)}…${value.slice(-4)}`
}

/**
 * Stable per-machine salt is not needed here, but the report ids must be safe
 * file names, so ids are derived from a hash plus a timestamp.
 */
export function reportIdFor(date: Date, versionId: string): string {
  const stamp = [
    date.getFullYear(),
    String(date.getMonth() + 1).padStart(2, '0'),
    String(date.getDate()).padStart(2, '0'),
    '-',
    String(date.getHours()).padStart(2, '0'),
    String(date.getMinutes()).padStart(2, '0'),
    String(date.getSeconds()).padStart(2, '0')
  ].join('')
  const safe = versionId.replace(/[\\/:*?"<>|\s]+/g, '_').slice(0, 40) || 'version'
  return `${stamp}-${safe}`
}

/** Unused helper kept explicit for future dedupe needs (hash of context). */
export function contextDigest(json: string): string {
  return createHash('sha1').update(json).digest('hex').slice(0, 12)
}

/** Ensure `CMC/ai/**` exists; also prunes nothing. */
export async function ensureAiDirs(): Promise<void> {
  await ensureDir(aiDir())
  await ensureDir(aiAgentsDir())
  await ensureDir(aiReportsDir())
}

/** Bundled agent presets (`res/agents`), overridable through `CMC_RES_DIR`. */
export function bundledAgentsDir(): string {
  const override = process.env['CMC_RES_DIR']
  if (override) return join(override, 'agents')
  const root = electronApp()?.getAppPath() ?? process.cwd()
  return join(root, 'res', 'agents')
}

/**
 * Copy bundled presets into `CMC/ai/agents` once. Existing files are never
 * overwritten so a user can tweak a preset without it snapping back.
 */
export async function seedAgentPresets(): Promise<number> {
  await ensureDir(aiAgentsDir())
  const names = await fsp.readdir(bundledAgentsDir()).catch(() => [] as string[])
  let copied = 0
  for (const name of names) {
    if (!name.toLowerCase().endsWith('.json')) continue
    const target = join(aiAgentsDir(), name)
    const exists = await fsp.access(target).then(() => true).catch(() => false)
    if (exists) continue
    const raw = await fsp.readFile(join(bundledAgentsDir(), name), 'utf8').catch(() => null)
    if (!raw) continue
    await fsp.writeFile(target, raw, 'utf8').catch(() => undefined)
    copied += 1
  }
  return copied
}

/** Read and validate `CMC/ai/agents/*.json`; broken files are skipped. */
export async function readAgentPresetFiles(): Promise<AgentPreset[]> {
  await seedAgentPresets()
  const names = await fsp.readdir(aiAgentsDir()).catch(() => [] as string[])
  const out: AgentPreset[] = []
  for (const name of names) {
    if (!name.toLowerCase().endsWith('.json')) continue
    const file = join(aiAgentsDir(), name)
    const raw = await fsp.readFile(file, 'utf8').catch(() => null)
    if (!raw) continue
    try {
      const parsed = JSON.parse(raw) as Partial<AgentPreset>
      const command = Array.isArray(parsed.command) ? parsed.command.map(String) : []
      if (!command.length) continue
      out.push({
        id: String(parsed.id || basename(name, '.json')),
        label: String(parsed.label || parsed.id || basename(name, '.json')),
        detect: Array.isArray(parsed.detect) ? parsed.detect.map(String) : [],
        command,
        promptMode: parsed.promptMode === 'stdin' ? 'stdin' : 'arg',
        env: parsed.env && typeof parsed.env === 'object' ? parsed.env : {},
        cwd: parsed.cwd === 'game' ? 'game' : 'launcher',
        notes: typeof parsed.notes === 'string' ? parsed.notes : undefined
      })
    } catch {
      // A preset the user is editing mid-save is simply skipped.
    }
  }
  return out
}
