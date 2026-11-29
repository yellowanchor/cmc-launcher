import { mkdtemp, mkdir, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'
import { listEntries, readEntryText } from './archive'
import { exportModpack } from './modpackExport'

let root = ''

beforeAll(async () => {
  root = await mkdtemp(join(tmpdir(), 'cmc-modpack-'))
  process.env['CMC_DATA_DIR'] = root
})

afterAll(async () => {
  await rm(root, { recursive: true, force: true })
  delete process.env['CMC_DATA_DIR']
})

describe('exportModpack', () => {
  it('writes a .mrpack with an index, overrides and no leftover jars', async () => {
    const gameDir = join(root, 'instance')
    await mkdir(join(gameDir, 'mods'), { recursive: true })
    await mkdir(join(gameDir, 'config'), { recursive: true })
    await writeFile(join(gameDir, 'mods', 'unknown-mod.jar'), Buffer.alloc(32, 7))
    await writeFile(join(gameDir, 'mods', 'disabled.jar.disabled'), Buffer.alloc(8, 1))
    await writeFile(join(gameDir, 'config', 'x.txt'), 'hello')
    await writeFile(join(gameDir, 'options.txt'), 'guiScale:2\n')

    const outPath = join(root, 'pack.mrpack')
    const result = await exportModpack({
      format: 'mrpack',
      modsDir: join(gameDir, 'mods'),
      gameDir,
      outPath,
      name: '测试实例',
      packVersion: '2.0.0',
      mcVersion: '1.20.1',
      loader: { type: 'forge', version: '47.4.29' }
    })

    expect(result.path).toBe(outPath)
    expect(result.bundled + result.resolved).toBe(1)
    expect(result.skipped).toBe(1)

    const names = (await listEntries(outPath)).map((entry) => entry.name)
    expect(names).toContain('modrinth.index.json')
    expect(names).toContain('overrides/mods/unknown-mod.jar')
    expect(names).toContain('overrides/config/x.txt')
    expect(names).not.toContain('mods/disabled.jar')

    const raw = await readEntryText(outPath, 'modrinth.index.json')
    const index = JSON.parse(raw) as {
      formatVersion: number
      versionId: string
      dependencies: Record<string, string>
      name: string
    }
    expect(index.formatVersion).toBe(1)
    expect(index.versionId).toBe('2.0.0')
    expect(index.dependencies.minecraft).toBe('1.20.1')
    expect(index.dependencies.forge).toBe('47.4.29')
    expect(index.name).toBe('测试实例')
  }, 60_000)
})

describe('exportModpack selection', () => {
  it('bundles every jar when 打包资源文件 is on', async () => {
    const gameDir = join(root, 'bundle-instance')
    await mkdir(join(gameDir, 'mods'), { recursive: true })
    await writeFile(join(gameDir, 'mods', 'a.jar'), Buffer.alloc(16, 2))
    const outPath = join(root, 'bundle.mrpack')
    const result = await exportModpack({
      format: 'mrpack',
      modsDir: join(gameDir, 'mods'),
      gameDir,
      outPath,
      name: 'bundle',
      mcVersion: '1.20.1',
      loader: { type: 'vanilla', version: null },
      selection: { bundleAll: true, options: false, config: false, servers: false }
    })
    expect(result.resolved).toBe(0)
    expect(result.bundled).toBe(1)
    const names = (await listEntries(outPath)).map((entry) => entry.name)
    expect(names).toContain('overrides/mods/a.jar')
  })

  it('carries options.txt only when that checklist item is on', async () => {
    const gameDir = join(root, 'options-instance')
    await mkdir(join(gameDir, 'mods'), { recursive: true })
    await writeFile(join(gameDir, 'options.txt'), 'fov:70\n')
    const outPath = join(root, 'options.mrpack')
    await exportModpack({
      format: 'mrpack',
      modsDir: join(gameDir, 'mods'),
      gameDir,
      outPath,
      name: 'options',
      mcVersion: '1.20.1',
      loader: { type: 'vanilla', version: null },
      selection: { options: true, servers: false, config: false, resourcepacks: false, shaderpacks: false }
    })
    const names = (await listEntries(outPath)).map((entry) => entry.name)
    expect(names).toContain('overrides/options.txt')
  })
})


describe('exportModpack pack picks', () => {
  it('keeps only the chosen resource and shader packs', async () => {
    const gameDir = join(root, 'pick-instance')
    await mkdir(join(gameDir, 'resourcepacks'), { recursive: true })
    await mkdir(join(gameDir, 'shaderpacks'), { recursive: true })
    await writeFile(join(gameDir, 'resourcepacks', 'keep.zip'), Buffer.alloc(8, 1))
    await writeFile(join(gameDir, 'resourcepacks', 'drop.zip'), Buffer.alloc(8, 2))
    await writeFile(join(gameDir, 'shaderpacks', 'shader-a.zip'), Buffer.alloc(8, 3))
    await writeFile(join(gameDir, 'shaderpacks', 'shader-b.zip'), Buffer.alloc(8, 4))
    const outPath = join(root, 'pick.mrpack')
    await exportModpack({
      format: 'mrpack',
      modsDir: join(gameDir, 'mods'),
      gameDir,
      outPath,
      name: 'pick',
      mcVersion: '1.20.1',
      loader: { type: 'vanilla', version: null },
      selection: {
        mods: false,
        modData: false,
        config: false,
        options: false,
        servers: false,
        screenshots: false,
        structures: false,
        saves: false,
        icon: false,
        resourcepacks: true,
        shaderpacks: true,
        resourcepackPicks: ['keep.zip'],
        shaderpackPicks: ['shader-b.zip']
      }
    })
    const names = (await listEntries(outPath)).map((entry) => entry.name)
    expect(names).toContain('overrides/resourcepacks/keep.zip')
    expect(names).not.toContain('overrides/resourcepacks/drop.zip')
    expect(names).toContain('overrides/shaderpacks/shader-b.zip')
    expect(names).not.toContain('overrides/shaderpacks/shader-a.zip')
  }, 60_000)
})

describe('exportModpack zip format', () => {
  it('lays folders at the archive root and has no modrinth index', async () => {
    const gameDir = join(root, 'zip-instance')
    await mkdir(join(gameDir, 'mods'), { recursive: true })
    await mkdir(join(gameDir, 'config'), { recursive: true })
    await writeFile(join(gameDir, 'mods', 'plain.jar'), Buffer.alloc(16, 5))
    await writeFile(join(gameDir, 'config', 'a.toml'), 'x=1')
    await writeFile(join(gameDir, 'options.txt'), 'guiScale:2\n')

    const outPath = join(root, 'plain.zip')
    const result = await exportModpack({
      format: 'zip',
      modsDir: join(gameDir, 'mods'),
      gameDir,
      outPath,
      name: 'zip-pack',
      mcVersion: '1.20.1',
      loader: { type: 'forge', version: '47.4.29' },
      selection: { servers: false, icon: false }
    })

    expect(result.path).toBe(outPath)
    const names = (await listEntries(outPath)).map((entry) => entry.name)
    expect(names).toContain('mods/plain.jar')
    expect(names).toContain('config/a.toml')
    expect(names).toContain('options.txt')
    expect(names.some((name) => name.startsWith('overrides/'))).toBe(false)
    expect(names).not.toContain('modrinth.index.json')
  }, 60_000)
})
