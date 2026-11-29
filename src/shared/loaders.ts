/**
 * Loader metadata shared by the main process (install naming) and the renderer
 * (labels). Kept free of Node/Electron imports so either side can use it.
 */
import type { LoaderType } from './types'

export const LOADER_TYPES: LoaderType[] = ['vanilla', 'fabric', 'quilt', 'forge', 'neoforge']

export const LOADER_LABELS: Record<LoaderType, string> = {
  vanilla: '原版',
  fabric: 'Fabric',
  quilt: 'Quilt',
  forge: 'Forge',
  neoforge: 'NeoForge'
}

/**
 * PCL-style default folder name for a downloaded game: `26.3-Fabric 0.20.1`.
 *
 * Vanilla keeps the bare Minecraft id, so `versions/26.3` stays recognisable and
 * existing installs keep working. Loader installs include the loader version so
 * two loaders on the same Minecraft version never collide.
 */
export function defaultVersionName(
  mcVersion: string,
  type: LoaderType,
  loaderVersion: string
): string {
  if (type === 'vanilla' || !loaderVersion) return mcVersion
  return `${mcVersion}-${LOADER_LABELS[type] ?? type} ${loaderVersion}`
}
