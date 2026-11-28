/**
 * Remote resource locations.
 *
 * Rule (per product requirements):
 *  - Vanilla game files: Mojang official first, BMCLAPI mirror as per-file fallback.
 *  - Everything else (mods / packs / shaders / modpacks): Modrinth + CurseForge only.
 */
export const BMCLAPI = 'https://bmclapi2.bangbang93.com'

export const OFFICIAL = {
  versionManifest: 'https://piston-meta.mojang.com/mc/game/version_manifest_v2.json',
  assetBase: 'https://resources.download.minecraft.net',
  libraryBase: 'https://libraries.minecraft.net'
}

export const MODRINTH = {
  api: 'https://api.modrinth.com/v2',
  cdn: 'https://cdn.modrinth.com/data'
}

export const CURSEFORGE = {
  api: 'https://api.curseforge.com/v1',
  edge: 'https://edge.forgecdn.net/files'
}

/**
 * Loader metadata. Mod loaders are not Mojang resources, so the "official first"
 * rule does not apply: use each project's own meta service, with BMCLAPI as the
 * fallback for the Forge/NeoForge maven (reachable from mainland networks, while
 * `maven.neoforged.net` is not).
 */
export const LOADERS = {
  fabricMeta: 'https://meta.fabricmc.net',
  quiltMeta: 'https://meta.quiltmc.org',
  forgePromotions: 'https://files.minecraftforge.net/net/minecraftforge/forge/promotions_slim.json',
  forgeMaven: 'https://maven.minecraftforge.net',
  neoforgeMaven: 'https://maven.neoforged.net/releases'
}

export type SourceMode = 'official-first' | 'mirror-first'

/** Build the ordered list of URLs to try for one vanilla artifact. */
export function vanillaCandidates(officialUrl: string, mode: SourceMode): string[] {
  const mirror = mirrorFor(officialUrl)
  if (!mirror) return [officialUrl]
  return mode === 'mirror-first' ? [mirror, officialUrl] : [officialUrl, mirror]
}

/** Translate a Mojang URL into its BMCLAPI equivalent, or null when unmapped. */
export function mirrorFor(url: string): string | null {
  if (url.startsWith(`${OFFICIAL.assetBase}/`)) {
    return `${BMCLAPI}/assets/${url.slice(OFFICIAL.assetBase.length + 1)}`
  }
  if (url.startsWith(`${OFFICIAL.libraryBase}/`)) {
    return `${BMCLAPI}/libraries/${url.slice(OFFICIAL.libraryBase.length + 1)}`
  }
  if (url.startsWith('https://piston-meta.mojang.com/')) {
    return `${BMCLAPI}${url.slice('https://piston-meta.mojang.com'.length)}`
  }
  if (url.startsWith('https://piston-data.mojang.com/')) {
    return `${BMCLAPI}${url.slice('https://piston-data.mojang.com'.length)}`
  }
  if (url.startsWith('https://launchermeta.mojang.com/')) {
    return `${BMCLAPI}${url.slice('https://launchermeta.mojang.com'.length)}`
  }
  return null
}

/** Mirrored Mojang endpoints that need an explicit translation. */
export const ENDPOINTS = {
  manifest: (mode: SourceMode): string[] =>
    mode === 'mirror-first'
      ? [`${BMCLAPI}/mc/game/version_manifest_v2.json`, OFFICIAL.versionManifest]
      : [OFFICIAL.versionManifest, `${BMCLAPI}/mc/game/version_manifest_v2.json`]
}

export function versionJsonCandidates(officialUrl: string, mcVersion: string, mode: SourceMode): string[] {
  const mirror = `${BMCLAPI}/version/${mcVersion}/json`
  return mode === 'mirror-first' ? [mirror, officialUrl] : [officialUrl, mirror]
}

export function clientJarCandidates(officialUrl: string, mcVersion: string, mode: SourceMode): string[] {
  const mirror = `${BMCLAPI}/version/${mcVersion}/client`
  return mode === 'mirror-first' ? [mirror, officialUrl] : [officialUrl, mirror]
}

/**
 * Asset *index* JSON (the file listing every object hash). Mojang serves it from
 * piston-meta, while BMCLAPI exposes a stable `/assets/indexes/<id>.json` path.
 */
export function assetObjectCandidates(officialUrl: string, indexId: string, mode: SourceMode): string[] {
  const mapped = mirrorFor(officialUrl)
  const bmcl = `${BMCLAPI}/assets/indexes/${indexId}.json`
  const mirrors = [mapped, bmcl].filter((u): u is string => !!u)
  const ordered = mode === 'mirror-first' ? [...mirrors, officialUrl] : [officialUrl, ...mirrors]
  return [...new Set(ordered)]
}
