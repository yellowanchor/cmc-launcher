#!/usr/bin/env node
/**
 * Bootstrap the Electron binary without touching github.com.
 *
 * pnpm mirrors do not run electron's own post-install script, and the official
 * downloader redirects to GitHub releases (blocked from this network), so we
 * fetch the prebuilt archive from the npmmirror binary mirror ourselves.
 *
 * Usage: node scripts/bootstrap-electron.mjs [version]
 */
import { createWriteStream, existsSync, mkdirSync, readFileSync, writeFileSync, readdirSync } from 'node:fs'
import { Readable } from 'node:stream'
import { pipeline } from 'node:stream/promises'
import { join, dirname } from 'node:path'
import { fileURLToPath } from 'node:url'
import AdmZip from 'adm-zip'

const here = dirname(fileURLToPath(import.meta.url))
const root = join(here, '..')
const electronPkgDir = join(root, 'node_modules', 'electron')

if (!existsSync(join(electronPkgDir, 'package.json'))) {
  console.error('electron package not found. Run the package manager install first.')
  process.exit(1)
}

const version = process.argv[2] ?? JSON.parse(readFileSync(join(electronPkgDir, 'package.json'), 'utf8')).version
const platform = process.platform === 'darwin' ? 'darwin' : process.platform === 'win32' ? 'win32' : 'linux'
const arch = process.arch === 'arm64' ? 'arm64' : 'x64'
const file = `electron-v${version}-${platform}-${arch}.zip`
const url = `https://npmmirror.com/mirrors/electron/${version}/${file}`
const distDir = join(electronPkgDir, 'dist')
const exeName = platform === 'win32' ? 'electron.exe' : platform === 'darwin' ? 'Electron.app' : 'electron'

if (existsSync(join(distDir, exeName))) {
  console.log(`electron ${version} already present at ${distDir}`)
  process.exit(0)
}

const cacheDir = join(root, '.cache')
mkdirSync(cacheDir, { recursive: true })
const zipPath = join(cacheDir, file)

if (!existsSync(zipPath)) {
  console.log(`downloading ${url}`)
  const res = await fetch(url)
  if (!res.ok || !res.body) throw new Error(`download failed: HTTP ${res.status}`)
  await pipeline(Readable.fromWeb(res.body), createWriteStream(zipPath))
  console.log(`saved ${zipPath}`)
}

mkdirSync(distDir, { recursive: true })
console.log('extracting…')
const zip = new AdmZip(zipPath)
const entries = zip.getEntries()
// Some archives wrap everything in one top-level directory; detect and flatten it.
const topLevels = new Set(entries.map((e) => e.entryName.split('/')[0]).filter(Boolean))
const singleRoot = topLevels.size === 1 ? [...topLevels][0] : null
const hasNestedExe = singleRoot && entries.some((e) => e.entryName === `${singleRoot}/${exeName}`)
for (const entry of entries) {
  let name = entry.entryName
  if (hasNestedExe) {
    if (!name.startsWith(`${singleRoot}/`)) continue
    name = name.slice(singleRoot.length + 1)
  }
  if (!name || name.endsWith('/')) continue
  const target = join(distDir, name)
  mkdirSync(dirname(target), { recursive: true })
  writeFileSync(target, entry.getData())
}

if (!existsSync(join(distDir, exeName))) {
  console.error(`extraction finished but ${exeName} is missing. Contents: ${readdirSync(distDir).slice(0, 10)}`)
  process.exit(1)
}
writeFileSync(join(electronPkgDir, 'path.txt'), exeName, 'utf8')
console.log(`electron ${version} ready at ${join(distDir, exeName)}`)
