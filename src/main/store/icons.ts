/**
 * The built-in icon library that ships with the launcher.
 *
 * On first use these files are copied into `<启动器目录>/CMC/icons/`, so the user
 * can drop their own images next to them and they all show up in the picker.
 * Vanilla block textures come from the game's own client jar (see
 * `scripts/fetch-icons.mjs`); loader logos come from each project's official
 * site / Modrinth CDN.
 */
import { copyFile, mkdir, readdir, readFile } from 'node:fs/promises'
import { existsSync } from 'node:fs'
import { basename, extname, join } from 'node:path'
import { electronApp } from '../electron'
import { getPaths } from '../paths'
import type { PickerIcon } from '@shared/types'
const IMAGE_EXT = new Set(['.png', '.jpg', '.jpeg', '.webp', '.gif', '.bmp', '.svg', '.ico'])

/** label shown in the picker for each shipped icon (PCL's list, translated). */
const LABELS: Record<string, string> = {
  'blocks/cobblestone': '圆石',
  'blocks/command_block': '命令方块',
  'blocks/gold_block': '金块',
  'blocks/grass_block': '草方块',
  'blocks/dirt_path': '土径',
  'blocks/anvil': '铁砧',
  'blocks/redstone_block': '红石块',
  'blocks/redstone_lamp': '红石灯（关）',
  'blocks/redstone_lamp_on': '红石灯（开）',
  'blocks/egg': '鸡蛋',
  'loaders/fabric': '布料（Fabric）',
  'loaders/quilt': '拼布（Quilt）',
  'loaders/forge': '铁砧（Forge）',
  'loaders/neoforge': '狐狸（NeoForge）',
  'loaders/optifine': '放大镜（OptiFine）'
}

const MIME: Record<string, string> = {
  png: 'image/png',
  jpg: 'image/jpeg',
  jpeg: 'image/jpeg',
  webp: 'image/webp',
  gif: 'image/gif',
  bmp: 'image/bmp',
  svg: 'image/svg+xml',
  ico: 'image/x-icon'
}

/** `<启动器目录>/CMC/icons`. */
export function iconsDir(): string {
  return join(getPaths().dataDir, 'icons')
}

/** Where the shipped icons live inside the app bundle / repo. */
function bundledIconsDir(): string {
  const override = process.env['CMC_RES_DIR']
  if (override) return override
  const base = electronApp()?.getAppPath() ?? process.cwd()
  return join(base, 'res', 'icons')
}

/** Copy the shipped icons into `CMC/icons/` once, so users can extend the folder. */
export async function ensureBuiltinIcons(): Promise<void> {
  const target = iconsDir()
  await mkdir(target, { recursive: true })
  const bundled = bundledIconsDir()
  if (!existsSync(bundled)) return
  for (const group of ['blocks', 'loaders']) {
    const from = join(bundled, group)
    if (!existsSync(from)) continue
    const to = join(target, group)
    await mkdir(to, { recursive: true })
    for (const file of await readdir(from)) {
      if (!IMAGE_EXT.has(extname(file).toLowerCase())) continue
      const dest = join(to, file)
      // Only fill in what is missing: a user-edited icon must never be overwritten.
      if (!existsSync(dest)) await copyFile(join(from, file), dest)
    }
  }
}

function mimeOf(file: string): string {
  return MIME[extname(file).slice(1).toLowerCase()] ?? 'image/png'
}

async function dataUrlOf(file: string): Promise<string | null> {
  try {
    const bytes = await readFile(file)
    return `data:${mimeOf(file)};base64,${bytes.toString('base64')}`
  } catch {
    return null
  }
}

/** Every icon the picker can offer, shipped ones first. */
export async function listPickerIcons(): Promise<PickerIcon[]> {
  await ensureBuiltinIcons()
  const root = iconsDir()
  const out: PickerIcon[] = []
  for (const group of ['blocks', 'loaders']) {
    const dir = join(root, group)
    if (!existsSync(dir)) continue
    for (const file of (await readdir(dir)).sort()) {
      if (!IMAGE_EXT.has(extname(file).toLowerCase())) continue
      const stem = basename(file, extname(file))
      const key = `${group}/${stem}`
      const dataUrl = await dataUrlOf(join(dir, file))
      if (!dataUrl) continue
      out.push({
        id: `builtin:${key}`,
        label: LABELS[key] ?? stem,
        dataUrl,
        source: 'builtin'
      })
    }
  }
  // Loose files dropped straight into `CMC/icons/` by the user.
  for (const file of (await readdir(root)).sort()) {
    if (!IMAGE_EXT.has(extname(file).toLowerCase())) continue
    const dataUrl = await dataUrlOf(join(root, file))
    if (!dataUrl) continue
    out.push({ id: `user:${file}`, label: basename(file, extname(file)), dataUrl, source: 'user' })
  }
  return out
}

/** Absolute path of a picker id, used when copying the choice into the version. */
export async function iconFilePath(id: string): Promise<string | null> {
  await ensureBuiltinIcons()
  const [kind, ...rest] = id.split(':')
  const name = rest.join(':')
  if (!name) return null
  const root = iconsDir()
  if (kind === 'user') {
    const file = join(root, name)
    return existsSync(file) ? file : null
  }
  if (kind === 'builtin') {
    const direct = join(root, name)
    if (existsSync(direct)) return direct
    // Some loaders ship as .svg while the picker id has no extension.
    for (const ext of ['.png', '.svg', '.ico', '.jpg', '.webp']) {
      if (existsSync(direct + ext)) return direct + ext
    }
  }
  return null
}
