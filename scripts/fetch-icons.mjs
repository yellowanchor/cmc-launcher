/**
 * Builds the built-in icon library in `res/icons/`.
 *
 * Sources, all official:
 *   1. Minecraft block/item textures are extracted from the user's own client jar
 *      (`versions/<id>/<id>.jar`) — Mojang ships them inside the game, so this is
 *      the same art the game itself uses, and it works offline.
 *   2. Loader logos come from each project's own site (Fabric, Forge, OptiFine),
 *      from Modrinth's CDN (Quilt), or — for NeoForge — from the NeoForge repo
 *      itself via `gh api` (github.com is not reachable with plain fetch here,
 *      but the authenticated `gh` CLI works).
 *
 * Run: node scripts/fetch-icons.mjs   (or: pnpm icons)
 */
import AdmZip from 'adm-zip'
import { spawnSync } from 'node:child_process'
import { existsSync } from 'node:fs'
import { mkdir, readdir, rm, writeFile } from 'node:fs/promises'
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

/** Loader logo sources: official site first, CDN second. */
const LOGOS = {
  fabric: 'https://fabricmc.net/assets/logo.png',
  quilt: 'https://cdn.modrinth.com/data/qvIfYCYJ/icon.png',
  forge: 'https://files.minecraftforge.net/static/images/logo.svg',
  optifine: 'https://optifine.net/favicon.ico'
}

/** NeoForge ships its logo inside its own repo (docs/assets/neoforged.ico). */
const NEOFORGE_REPO = 'neoforged/NeoForge'
// Pinned commit instead of a branch: the default branch name keeps changing
// (`main`, `1.21.x`, …), and `gh api … ?ref=main` answers 404 for `main` today.
const NEOFORGE_REF = process.env['CMC_NEOFORGE_REF'] ?? '100a9af5bad8e4f0c3ffe5d549c6a16ab78870bc'
const NEOFORGE_ICO = 'docs/assets/neoforged.ico'

const PYTHON =
  process.env['CMC_PYTHON'] ??
  'C:\\Users\\djc\\.dsh\\dsh-runtimes\\dsh-primary-runtime\\dependencies\\python\\python.exe'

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
      const ext = url.endsWith('.svg') ? 'svg' : url.endsWith('.ico') ? 'ico' : 'png'
      await writeFile(join(LOADERS, `${id}.${ext}`), bytes)
      console.log('  ok', id, bytes.length, 'bytes')
      written += 1
    } catch (error) {
      console.log('  fail', id, String(error).slice(0, 80))
    }
  }
  return written
}

/**
 * NeoForge: github.com rejects plain fetches from this network, but the `gh` CLI
 * is authenticated. Grab the official 128x128 `.ico` and convert it to PNG so the
 * picker shows one clean square tile.
 */
async function fetchNeoForgeLogo() {
  const ico = join(LOADERS, 'neoforge.ico')
  const png = join(LOADERS, 'neoforge.png')
  await mkdir(LOADERS, { recursive: true })
  const result = spawnSync(
    'gh',
    [
      'api',
      '-H',
      'Accept: application/vnd.github.raw',
      `repos/${NEOFORGE_REPO}/contents/${NEOFORGE_ICO}?ref=${NEOFORGE_REF}`
    ],
    { encoding: 'buffer', maxBuffer: 16 * 1024 * 1024 }
  )
  if (result.status !== 0 || !result.stdout || result.stdout.length === 0) {
    console.log('  fail neoforge (gh api):', String(result.stderr ?? '').slice(0, 120))
    return 0
  }
  await writeFile(ico, result.stdout)
  const convert = spawnSync(
    PYTHON,
    [
      '-c',
      [
        'from PIL import Image',
        "im = Image.open(r'" + ico + "').convert('RGBA')",
        "im = im.resize((128, 128), Image.LANCZOS)",
        "im.save(r'" + png + "')"
      ].join('\n')
    ],
    { encoding: 'utf8' }
  )
  if (convert.status !== 0) {
    console.log('  ! Pillow unavailable, kept the .ico (set CMC_PYTHON to a python with Pillow)')
    return 0
  }
  await rm(ico, { force: true })
  console.log('  ok neoforge', result.stdout.length, 'bytes (ico) → png')
  return 1
}

const blocks = await extractTextures()
const logos = await fetchLogos()
const neoforge = await fetchNeoForgeLogo()
console.log(`done: ${blocks} textures, ${logos + neoforge} logos → ${OUT}`)
