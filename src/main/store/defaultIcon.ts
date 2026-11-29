import { copyFile, mkdir, readdir, rm } from 'node:fs/promises'
import { extname, join } from 'node:path'
import { iconFilePath } from './icons'
import { readInstance } from './instances'
import { readVersionDetail, updateVersionSettings } from './versionDetail'

/**
 * Give a freshly installed version the matching built-in icon, the way PCL does
 * (原版 = 草方块, Fabric = 布料, Forge = 铁砧 …).
 *
 * A user-picked icon always wins: we only fill in versions whose `icon` is still
 * empty, so re-installing never clobbers a custom picture.
 */
export async function applyDefaultIcon(versionId: string, loaderType: string): Promise<string | null> {
  try {
    const detail = await readVersionDetail(versionId)
    if (!detail) return null
    // Read the raw record: `detail.icon` hides icons whose file went missing, but
    // a recorded choice (even a broken one) still belongs to the user.
    const meta = await readInstance(versionId)
    if (meta?.icon) return null
    const source =
      (await iconFilePath(`builtin:loaders/${loaderType}`)) ??
      (await iconFilePath('builtin:blocks/grass_block'))
    if (!source) return null
    const dir = join(detail.versionDir, 'CMC')
    await mkdir(dir, { recursive: true })
    for (const name of await readdir(dir).catch(() => [] as string[])) {
      if (name.startsWith('icon.')) await rm(join(dir, name), { force: true })
    }
    const target = join(dir, `icon${extname(source).toLowerCase()}`)
    await copyFile(source, target)
    await updateVersionSettings(versionId, { icon: target })
    return target
  } catch {
    // A missing icon must never fail an install.
    return null
  }
}
