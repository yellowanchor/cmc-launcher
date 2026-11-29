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
