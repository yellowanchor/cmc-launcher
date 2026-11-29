/**
 * Builds the built-in icon library in `res/icons/`.
 *
 * Two sources, both official:
 *   1. Minecraft block/item textures are extracted from the user's own client jar
 *      (`versions/<id>/<id>.jar`) — Mojang ships them inside the game, so this is
 *      the same art the game itself uses, and it works offline.
 *   2. Loader logos come from each project's official site (Fabric, Forge) or
 *      from Modrinth's CDN (Quilt). NeoForge's site is unreachable from this
 *      network, so its fox is hand-drawn in `res/icons/loaders/neoforge.svg`.
 *
 * Run: node scripts/fetch-icons.mjs
 */
import AdmZip from 'adm-zip'
import { existsSync } from 'node:fs'
import { mkdir, readdir, writeFile } from 'node:fs/promises'
import { join } from 'node:path'

const ROOT = process.cwd()
const OUT = join(ROOT, 'res', 'icons')
const BLOCKS = join(OUT, 'blocks')
const LOADERS = join(OUT, 'loaders')

/** icon id → texture path inside the client jar. */
const TEXTURES = {
  cobblestone: 'assets/minecraft/textures/block/cobblestone.png',
  command_block: 'assets/minecraft/textures/block/command_block_front.png',
  gold_block: 'assets/minecraft/textures/block/gold_block.png',
  grass_block: 'assets/minecraft/textures/block/grass_block_side.png',
  dirt_path: 'assets/minecraft/textures/block/dirt_path_side.png',
  anvil: 'assets/minecraft/textures/block/anvil.png',
  redstone_block: 'assets/minecraft/textures/block/redstone_block.png',
  redstone_lamp: 'assets/minecraft/textures/block/redstone_lamp.png',
  redstone_lamp_on: 'assets/minecraft/textures/block/redstone_lamp_on.png',
  egg: 'assets/minecraft/textures/item/egg.png'
}

/** Loader logo sources: official sites first, CDN second. */
const LOGOS = {
  fabric: 'https://fabricmc.net/assets/logo.png',
  quilt: 'https://cdn.modrinth.com/data/qvIfYCYJ/icon.png',
  forge: 'https://files.minecraftforge.net/static/images/logo.svg'
}

/** Newest installed client jar, so the textures look like the version in use. */
async function findJar() {
  const versionsDir = join(ROOT, '.minecraft', 'versions')
  if (!existsSync(versionsDir)) return null
  const ids = await readdir(versionsDir)
  const jars = []
  for (const id of ids) {
    const jar = join(versionsDir, id, `${id}.jar`)
    if (existsSync(jar)) jars.push(jar)
  }
  if (jars.length === 0) return null
  // `26.3` and `1.21.4` sort after `1.20.1` lexicographically for our purposes.
  return jars.sort((a, b) => b.length - a.length)[0] ?? jars[0]
}

async function extractTextures() {
  const jar = await findJar()
  if (!jar) {
    console.log('! no client jar found, skip block textures (install a version first)')
    return 0
  }
  console.log('client jar:', jar)
  const zip = new AdmZip(jar)
  await mkdir(BLOCKS, { recursive: true })
  let written = 0
  for (const [id, entry] of Object.entries(TEXTURES)) {
    const file = zip.getEntry(entry)
    if (!file) {
      console.log('  miss', id, entry)
      continue
    }
    await writeFile(join(BLOCKS, `${id}.png`), zip.readFile(file))
    written += 1
  }
  return written
}

async function fetchLogos() {
  await mkdir(LOADERS, { recursive: true })
  let written = 0
  for (const [id, url] of Object.entries(LOGOS)) {
    try {
      const res = await fetch(url, {
        headers: { 'User-Agent': 'cmc-launcher/0.1 (icon fetch)' },
        signal: AbortSignal.timeout(20000)
      })
      if (!res.ok) {
        console.log('  HTTP', res.status, id, url)
        continue
      }
      const bytes = Buffer.from(await res.arrayBuffer())
      const ext = url.endsWith('.svg') ? 'svg' : 'png'
      await writeFile(join(LOADERS, `${id}.${ext}`), bytes)
      console.log('  ok', id, bytes.length, 'bytes')
      written += 1
    } catch (error) {
      console.log('  fail', id, String(error).slice(0, 80))
    }
  }
  return written
}

const blocks = await extractTextures()
const logos = await fetchLogos()
console.log(`done: ${blocks} textures, ${logos} logos → ${OUT}`)
