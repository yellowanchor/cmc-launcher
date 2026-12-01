/**
 * Cloud saves (P4): zip a world folder, push it to a WebDAV server, pull it back.
 *
 * The layout is intentionally boring so any WebDAV client can read it:
 *
 *   <remoteDir>/<versionKey>/<save name>.zip
 *
 * A zip keeps the world name as its root folder, so restoring is just
 * "extract into saves/". Conflicts never silently overwrite: the local world is
 * renamed to `<name> (本地备份 yyyyMMdd-HHmmss)` first.
 */
import { mkdirSync, mkdtempSync, readdirSync, rmSync, statSync } from 'node:fs'
import { readFile, writeFile, rename, cp } from 'node:fs/promises'
import { join } from 'node:path'
import { tmpdir } from 'node:os'
import { createArchive, extractAll } from './archive'
import { deleteFile, getFile, listDir, makeDirs, putFile, type DavAuth } from './webdav'

export interface LocalSave {
  name: string
  /** Bytes on disk (sum of the folder). */
  size: number
  /** Epoch milliseconds of the newest file in the folder. */
  modified: number
  /** `level.dat` exists — i.e. it really is a world, not a stray folder. */
  valid: boolean
}

export interface RemoteSave {
  name: string
  size: number
  modified: string | null
}

/** Build the auth object the WebDAV client expects; trims the settings values. */
export function cloudAuthOf(config: { url: string; user?: string; password?: string }): DavAuth {
  return { url: config.url.trim(), user: config.user?.trim() ?? '', password: config.password ?? '' }
}

/** Remote folder name for one instance; keeps the version id readable. */
export function versionKey(versionId: string): string {
  return versionId.replace(/[\\/:*?"<>|\s]+/g, '_')
}

function walkSize(dir: string): number {
  let total = 0
  for (const entry of readdirSync(dir, { withFileTypes: true })) {
    const full = join(dir, entry.name)
    if (entry.isDirectory()) total += walkSize(full)
    else if (entry.isFile()) total += statSync(full).size
  }
  return total
}

export function savesDir(gameDir: string): string {
  return join(gameDir, 'saves')
}

/** Worlds inside `<gameDir>/saves`, newest first. */
export function listLocalSaves(gameDir: string): LocalSave[] {
  const dir = savesDir(gameDir)
  let names: string[] = []
  try {
    names = readdirSync(dir, { withFileTypes: true })
      .filter((entry) => entry.isDirectory())
      .map((entry) => entry.name)
  } catch {
    return []
  }
  const saves = names.map((name) => {
    const full = join(dir, name)
    let modified = 0
    try {
      modified = statSync(full).mtimeMs
    } catch {
      modified = 0
    }
    let valid = true
    try {
      statSync(join(full, 'level.dat'))
    } catch {
      valid = false
    }
    return { name, size: walkSize(full), modified, valid }
  })
  return saves.sort((a, b) => b.modified - a.modified)
}

/** Zip one world into a scratch file; the zip's root is the world folder. */
export async function zipSave(gameDir: string, name: string): Promise<string> {
  const source = join(savesDir(gameDir), name)
  try {
    statSync(join(source, 'level.dat'))
  } catch {
    throw new Error(`「${name}」不是有效的世界（缺 level.dat）`)
  }
  const scratch = mkdtempSync(join(tmpdir(), 'cmc-save-'))
  const out = join(scratch, `${name}.zip`)
  await createArchive(out, { cwd: savesDir(gameDir), entries: [name] })
  return out
}

export async function uploadSave(
  auth: DavAuth,
  remoteDir: string,
  gameDir: string,
  versionId: string,
  name: string
): Promise<{ remotePath: string; bytes: number }> {
  const zip = await zipSave(gameDir, name)
  try {
    const bytes = (await readFile(zip)).length
    const folder = `${remoteDir}/${versionKey(versionId)}`
    await makeDirs(auth, folder)
    const remotePath = `${folder}/${name}.zip`
    await putFile(auth, remotePath, await readFile(zip), 60000)
    return { remotePath, bytes }
  } finally {
    rmSync(zip, { force: true })
  }
}

export async function listRemoteSaves(
  auth: DavAuth,
  remoteDir: string,
  versionId: string
): Promise<RemoteSave[]> {
  const folder = `${remoteDir}/${versionKey(versionId)}`
  const entries = await listDir(auth, folder)
  return entries
    .filter((entry) => !entry.isDir && entry.name.toLowerCase().endsWith('.zip'))
    .map((entry) => ({
      name: entry.name.replace(/\.zip$/i, ''),
      size: entry.size,
      modified: entry.lastModified
    }))
}

function timestamp(date = new Date()): string {
  const pad = (value: number) => String(value).padStart(2, '0')
  return `${date.getFullYear()}${pad(date.getMonth() + 1)}${pad(date.getDate())}-${pad(date.getHours())}${pad(
    date.getMinutes()
  )}${pad(date.getSeconds())}`
}

/**
 * Pull one world down and extract it into `saves/`.
 *
 * If a world with the same name exists locally it is renamed aside first, so a
 * bad upload can never destroy the local copy — that's the whole point of a
 * backup feature.
 */
export async function downloadSave(
  auth: DavAuth,
  remoteDir: string,
  gameDir: string,
  versionId: string,
  name: string
): Promise<{ extracted: string; movedAside: string | null }> {
  const folder = `${remoteDir}/${versionKey(versionId)}`
  const data = await getFile(auth, `${folder}/${name}.zip`)
  const scratch = mkdtempSync(join(tmpdir(), 'cmc-save-dl-'))
  const zipPath = join(scratch, `${name}.zip`)
  await writeFile(zipPath, data)

  const target = join(savesDir(gameDir), name)
  let movedAside: string | null = null
  try {
    statSync(target)
    const nextName = `${name} (本地备份 ${timestamp()})`
    await rename(target, join(savesDir(gameDir), nextName))
    movedAside = nextName
  } catch {
    // No local copy — nothing to protect.
  }

  mkdirSync(savesDir(gameDir), { recursive: true })
  try {
    await extractAll(zipPath, savesDir(gameDir))
  } finally {
    rmSync(scratch, { recursive: true, force: true })
  }
  return { extracted: name, movedAside }
}

export async function deleteRemoteSave(
  auth: DavAuth,
  remoteDir: string,
  versionId: string,
  name: string
): Promise<void> {
  await deleteFile(auth, `${remoteDir}/${versionKey(versionId)}/${name}.zip`)
}

/** Copy a world inside `saves/` (PCL's 「复制存档」). */
export async function duplicateSave(gameDir: string, name: string, nextName: string): Promise<string> {
  const from = join(savesDir(gameDir), name)
  const to = join(savesDir(gameDir), nextName)
  try {
    statSync(to)
    throw new Error(`「${nextName}」已存在`)
  } catch (error) {
    if (error instanceof Error && error.message.includes('已存在')) throw error
  }
  await cp(from, to, { recursive: true })
  return nextName
}
