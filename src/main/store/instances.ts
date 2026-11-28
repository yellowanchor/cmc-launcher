import { randomUUID } from 'node:crypto'
import { readdirSync } from 'node:fs'
import { join } from 'node:path'
import type { Instance, LoaderInfo } from '@shared/types'
import { defaultMemoryMB } from './settings'
import { getPaths, instanceDir, instanceFiles } from '../paths'
import { exists, readJson, removeIfExists, writeJson } from '../util/fsx'

export interface CreateInstanceInput {
  name: string
  mcVersion: string
  loader?: LoaderInfo
  javaPath?: string | null
  memoryMB?: number
}

function metaPath(id: string): string {
  return instanceFiles(id).meta
}

export async function readInstance(id: string): Promise<Instance | null> {
  return readJson<Instance | null>(metaPath(id), null)
}

export async function listInstances(): Promise<Instance[]> {
  const dir = getPaths().instancesDir
  let ids: string[]
  try {
    ids = readdirSync(dir, { withFileTypes: true })
      .filter((e) => e.isDirectory())
      .map((e) => e.name)
  } catch {
    return []
  }
  const out: Instance[] = []
  for (const id of ids) {
    const meta = await readInstance(id)
    if (meta) out.push(meta)
  }
  out.sort((a, b) => (b.lastPlayed ?? b.createdAt).localeCompare(a.lastPlayed ?? a.createdAt))
  return out
}

export async function createInstance(input: CreateInstanceInput): Promise<Instance> {
  const id = randomUUID()
  const meta: Instance = {
    id,
    name: input.name.trim() || input.mcVersion,
    mcVersion: input.mcVersion,
    loader: input.loader ?? { type: 'vanilla', version: null },
    javaPath: input.javaPath ?? null,
    memoryMB: input.memoryMB ?? defaultMemoryMB(),
    jvmArgs: [],
    createdAt: new Date().toISOString(),
    lastPlayed: null,
    source: { type: 'manual', projectId: null, versionId: null },
    isolation: true
  }
  instanceDir(id)
  await writeJson(metaPath(id), meta)
  return meta
}

export async function updateInstance(id: string, patch: Partial<Instance>): Promise<Instance | null> {
  const current = await readInstance(id)
  if (!current) return null
  const next: Instance = { ...current, ...patch, id: current.id }
  await writeJson(metaPath(id), next)
  return next
}

export async function deleteInstance(id: string): Promise<boolean> {
  const dir = join(getPaths().instancesDir, id)
  if (!exists(dir)) return false
  await removeIfExists(dir)
  return true
}

export async function touchLastPlayed(id: string): Promise<void> {
  await updateInstance(id, { lastPlayed: new Date().toISOString() })
}
