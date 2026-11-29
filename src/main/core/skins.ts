import { createHash } from 'node:crypto'
import { copyFile, mkdir, readFile, rm, writeFile } from 'node:fs/promises'
import { existsSync } from 'node:fs'
import { join } from 'node:path'
import { nativeImage } from 'electron'
import { getPaths } from '../paths'
import { BUILTIN_SKINS, type BuiltinSkin } from './builtinSkins'
import { createArchive } from './archive'

/**
 * Offline skins.
 *
 * Minecraft offline accounts always render the default Steve/Alex texture, so
 * the only way to give them a skin without a server is to override that
 * texture: a resource pack for vanilla, or CustomSkinLoader's LocalSkin folder
 * when the mod is installed. Both routes are produced from one PNG the user
 * picks, which we also cache under `CMC/skins/<account>.png` for the preview.
 */

/** Where the chosen skin is kept between launches. */
export function skinFile(accountId: string): string {
  const safe = accountId.replace(/[^a-zA-Z0-9_-]/g, '_')
  return join(getPaths().dataDir, 'skins', `${safe}.png`)
}

function sanitizeName(name: string): string {
  return name.replace(/[\\/:*?"<>|]/g, '_').slice(0, 40) || 'player'
}

/** Validate and copy the picked PNG; returns the cached path. */
export async function saveSkin(accountId: string, sourcePath: string): Promise<string> {
  const image = nativeImage.createFromPath(sourcePath)
  if (image.isEmpty()) throw new Error('这个文件不是能识别的 PNG 图片')
  const { width, height } = image.getSize()
  // 64x64 is the modern layout, 64x32 the legacy one; anything else will not
  // line up with the player model and produces a garbled skin.
  if (width !== 64 || (height !== 64 && height !== 32)) {
    throw new Error(`皮肤必须是 64×64（或旧版 64×32）的 PNG，当前是 ${width}×${height}`)
  }
  const target = skinFile(accountId)
  await mkdir(join(target, '..'), { recursive: true })
  await copyFile(sourcePath, target)
  return target
}

/** Which built-in preset a skin file came from, if it is one of ours. */
export function presetOf(bytes: Buffer): BuiltinSkin | null {
  for (const [name, base64] of Object.entries(BUILTIN_SKINS) as Array<[BuiltinSkin, string]>) {
    if (Buffer.from(base64, 'base64').equals(bytes)) return name
  }
  return null
}

/**
 * Write one of the bundled textures (Steve classic / Alex slim) as this
 * account's skin. Kept in memory as base64 so picking a preset never needs a
 * dialog or a network round trip.
 */
export async function savePresetSkin(accountId: string, preset: BuiltinSkin): Promise<string> {
  const target = skinFile(accountId)
  await mkdir(join(target, '..'), { recursive: true })
  await writeFile(target, Buffer.from(BUILTIN_SKINS[preset], 'base64'))
  return target
}

export async function readSkin(accountId: string): Promise<{ file: string; dataUrl: string; preset: BuiltinSkin | null } | null> {
  const file = skinFile(accountId)
  if (!existsSync(file)) return null
  const bytes = await readFile(file)
  return { file, dataUrl: `data:image/png;base64,${bytes.toString('base64')}`, preset: presetOf(bytes) }
}

export async function clearSkin(accountId: string): Promise<void> {
  await rm(skinFile(accountId), { force: true })
}

/** Resource pack_format per Minecraft version; unknown versions fall back to 15. */
export function packFormatFor(mcVersion: string): number {
  const v = mcVersion.replace(/^.*?(?=\d)/, '')
  const nums = v.split(/[.\-+]/).map((part) => Number.parseInt(part, 10))
  const major = nums[0]
  const minor = nums[1] ?? 0
  const patch = nums[2] ?? 0
  if (major !== 1) return 46
  if (minor === 21) return patch >= 4 ? 46 : patch >= 2 ? 42 : 34
  if (minor === 20) return patch >= 5 ? 32 : patch >= 3 ? 22 : patch === 2 ? 18 : 15
  if (minor === 19) return patch >= 4 ? 13 : patch === 3 ? 12 : 9
  if (minor === 18) return 8
  if (minor === 17) return 7
  if (minor === 16) return patch >= 2 ? 6 : 5
  if (minor === 15) return 5
  if (minor === 14 || minor === 13) return 4
  if (minor === 12 || minor === 11) return 3
  if (minor === 10 || minor === 9) return 2
  return 1
}

/** The four vanilla texture paths that decide the default humanoid skin. */
const TEXTURE_PATHS = [
  'assets/minecraft/textures/entity/player/wide/steve.png',
  'assets/minecraft/textures/entity/player/slim/alex.png',
  'assets/minecraft/textures/entity/steve.png',
  'assets/minecraft/textures/entity/alex.png'
]

export interface AppliedSkin {
  pack: string | null
  csl: string | null
}

/**
 * Install the cached skin for one instance: build/refresh the resource pack,
 * add it to `options.txt`, and drop a CustomSkinLoader LocalSkin copy when the
 * mod is present. Returns the files it touched.
 */
export async function applySkin(
  gameDir: string,
  accountName: string,
  skinPath: string,
  mcVersion: string
): Promise<AppliedSkin> {
  const result: AppliedSkin = { pack: null, csl: null }
  const player = sanitizeName(accountName)
  const bytes = await readFile(skinPath)

  // 1. Resource pack. One deterministic name per account so re-applying
  // overwrites instead of piling up `-1`, `-2` copies.
  const packName = `CMC-${player}`
  const scratch = join(getPaths().dataDir, 'tmp', 'skinpack')
  await rm(scratch, { recursive: true, force: true })
  await mkdir(scratch, { recursive: true })
  const meta = {
    pack: {
      pack_format: packFormatFor(mcVersion),
      description: `CMC 离线皮肤 - ${accountName}`
    }
  }
  await writeFile(join(scratch, 'pack.mcmeta'), `${JSON.stringify(meta, null, 2)}\n`, 'utf8')
  for (const relative of TEXTURE_PATHS) {
    const target = join(scratch, relative)
    await mkdir(join(target, '..'), { recursive: true })
    await writeFile(target, bytes)
  }
  // Pack thumbnail: PCL-style lists read `pack.png`, so ship the skin itself.
  await writeFile(join(scratch, 'pack.png'), bytes)
  const packDir = join(gameDir, 'resourcepacks')
  await mkdir(packDir, { recursive: true })
  const packFile = join(packDir, `${packName}.zip`)
  await rm(packFile, { force: true })
  await createArchive(packFile, { cwd: scratch, entries: ['pack.mcmeta', 'pack.png', 'assets'] })
  result.pack = packFile

  // 2. Enable it in options.txt (the game only loads packs listed there).
  const optionsFile = join(gameDir, 'options.txt')
  let options = ''
  try {
    options = await readFile(optionsFile, 'utf8')
  } catch {
    options = ''
  }
  const entry = `file/${packName}.zip`
  const line = options.split(/\r?\n/).find((row) => row.startsWith('resourcePacks:'))
  if (line) {
    let list: string[] = []
    try {
      list = JSON.parse(line.slice('resourcePacks:'.length)) as string[]
    } catch {
      list = []
    }
    // Append instead of reordering: Minecraft applies the last entry on top, so
    // the skin still wins while every existing pack keeps its position.
    if (!list.includes(entry)) list = [...list, entry]
    const next = options
      .split(/\r?\n/)
      .map((row) => (row === line ? `resourcePacks:${JSON.stringify(list)}` : row))
      .join('\n')
    await writeFile(optionsFile, next, 'utf8')
  } else {
    // options.txt is written by the game on first launch; creating it early is
    // harmless because the game merges missing keys with defaults.
    const prefix = options && !options.endsWith('\n') ? `${options}\n` : options
    await writeFile(optionsFile, `${prefix}resourcePacks:${JSON.stringify([entry, 'vanilla'])}\n`, 'utf8')
  }

  // 3. CustomSkinLoader LocalSkin (only when the mod's folder already exists).
  const cslDir = join(gameDir, 'CustomSkinLoader')
  if (existsSync(cslDir)) {
    const target = join(cslDir, 'LocalSkin', 'skins', `${player}.png`)
    await mkdir(join(target, '..'), { recursive: true })
    await writeFile(target, bytes)
    result.csl = target
  }

  return result
}

/** Stable-ish id for logging which skin was applied. */
export function skinDigest(bytes: Buffer): string {
  return createHash('sha1').update(bytes).digest('hex').slice(0, 8)
}

/**
 * The bundled skin an account name obviously refers to.
 *
 * PCL (and every other launcher) shows Steve for the name "Steve" and the slim
 * Alex model for "Alex"; keeping that mapping means the avatar, the skin card
 * and the in-game body all agree even before the user picks anything.
 */
export function presetForName(name: string): BuiltinSkin | null {
  const lower = name.trim().toLowerCase()
  if (lower === 'steve') return 'steve'
  if (lower === 'alex') return 'alex'
  return null
}

/**
 * Make an offline account's skin match its name when the name is Steve/Alex.
 *
 * Only names that literally refer to the default skins are touched; any other
 * account keeps whatever the user picked. Returns the preset that was written,
 * or null when nothing changed.
 */
export async function ensureNamePreset(accountId: string, name: string): Promise<BuiltinSkin | null> {
  const wanted = presetForName(name)
  if (!wanted) return null
  const file = skinFile(accountId)
  const current = existsSync(file) ? presetOf(await readFile(file)) : null
  if (current === wanted) return wanted
  await savePresetSkin(accountId, wanted)
  return wanted
}
