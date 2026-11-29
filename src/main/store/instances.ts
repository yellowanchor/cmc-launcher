import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import type { Instance, LoaderInfo, WindowPreference } from '@shared/types'
import { getPaths, instanceFiles, versionMetaFile } from '../paths'
import { exists, readJson, removeIfExists, writeJson } from '../util/fsx'

/**
 * Instances are versions: one folder under `.minecraft/versions/<id>` holds the
 * version JSON, the jar and (for isolated versions) the player's worlds. This
 * mirrors PCL, where a "version" is also the unit of per-pack settings.
 *
 * Settings live in `versions/<id>/CMC/instance.json`; older builds kept them in
 * `CMC/instances/<uuid>/`, which is still read for compatibility.
 */
export interface CreateInstanceInput {
  /** Version id, e.g. `1.21.4` or `fabric-loader-0.16.9-1.21.4`. */
  versionId: string
  name?: string
  mcVersion?: string
  loader?: LoaderInfo
  javaPath?: string | null
  /** Per-version heap override; omit/`null` to follow the global setting. */
  memoryMB?: number | null
  /** Per-version window preference; omit/`null` to follow the global setting. */
  window?: WindowPreference | null
  isolation?: boolean
  /** Explicit game directory; fat packs keep their files where the user unzipped them. */
  gameDir?: string | null
}

export function metaPath(id: string): string {
  return versionMetaFile(id)
}

function legacyMetaPath(id: string): string {
  return instanceFiles(id).meta
}

export async function readInstance(id: string): Promise<Instance | null> {
  const own = await readJson<Instance | null>(metaPath(id), null)
  if (own) return own
  return readJson<Instance | null>(legacyMetaPath(id), null)
}

function versionIds(): string[] {
  try {
    return readdirSync(getPaths().versionsDir, { withFileTypes: true })
      .filter((e) => e.isDirectory())
      .map((e) => e.name)
  } catch {
    return []
  }
}

function legacyIds(): string[] {
  try {
    return readdirSync(getPaths().instancesDir, { withFileTypes: true })
      .filter((e) => e.isDirectory())
      .map((e) => e.name)
  } catch {
    return []
  }
}

export async function listInstances(): Promise<Instance[]> {
  const out: Instance[] = []
  const seen = new Set<string>()
  for (const id of [...versionIds(), ...legacyIds()]) {
    if (seen.has(id)) continue
    seen.add(id)
    const meta = await readInstance(id)
    if (meta) out.push(meta)
  }
  out.sort((a, b) => (b.lastPlayed ?? b.createdAt).localeCompare(a.lastPlayed ?? a.createdAt))
  return out
}

export async function createInstance(input: CreateInstanceInput): Promise<Instance> {
  const id = input.versionId
  const loader = input.loader ?? { type: 'vanilla', version: null }
  const meta: Instance = {
    id,
    name: (input.name ?? id).trim() || id,
    mcVersion: input.mcVersion ?? id,
    loader,
    javaPath: input.javaPath ?? null,
    // `null` = follow the global memory mode (auto sizing or the custom value).
    memoryMB: input.memoryMB ?? null,
    jvmArgs: [],
    gameArgs: [],
    preLaunchCommand: '',
    noModUpdate: false,
    autoJoinServer: '',
    createdAt: new Date().toISOString(),
    lastPlayed: null,
    source: { type: 'manual', projectId: null, versionId: id },
    // Modded versions keep their files inside `versions/<id>`, exactly like the
    // official launcher keeps vanilla versions shared in `.minecraft`.
    isolation: input.isolation ?? loader.type !== 'vanilla',
    // Fat packs may be unzipped outside `.minecraft`; `instanceGameDir` honours it.
    gameDir: input.gameDir ?? null,
    // null = follow the global window setting (see versionDetail.ts).
    window: input.window ?? null
  }
  await writeJson(metaPath(id), meta)
  return meta
}

/** Read the instance for a version, creating it on first use. */
export async function ensureInstance(input: CreateInstanceInput): Promise<Instance> {
  return (await readInstance(input.versionId)) ?? (await createInstance(input))
}

export async function updateInstance(id: string, patch: Partial<Instance>): Promise<Instance | null> {
  const current = await readInstance(id)
  if (!current) return null
  const next: Instance = { ...current, ...patch, id: current.id }
  await writeJson(metaPath(id), next)
  return next
}

/**
 * Drop the launcher metadata only — the version folder, its worlds and mods are
 * the player's data and are never removed implicitly.
 */
export async function deleteInstance(id: string): Promise<boolean> {
  const meta = metaPath(id)
  const legacy = join(getPaths().instancesDir, id)
  let removed = false
  if (exists(meta)) {
    await removeIfExists(meta)
    removed = true
  }
  if (exists(legacy)) {
    await removeIfExists(legacy)
    removed = true
  }
  return removed
}

export async function touchLastPlayed(id: string): Promise<void> {
  await updateInstance(id, { lastPlayed: new Date().toISOString() })
}
