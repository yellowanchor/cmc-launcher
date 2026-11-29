import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'

let root = ''
let icons: typeof import('./defaultIcon')

const PNG = Buffer.from(
  '89504e470d0a1a0a0000000d494844520000000100000001080600000' +
    '01f15c4890000000d4944415478da63f8cfc0f01f000000ffff03000006000557bfabd40000000049454e44ae426082',
  'hex'
)

/** Minimal local version: `<versions>/<id>/<id>.json` + `CMC/instance.json`. */
function makeVersion(id: string, meta: Record<string, unknown> = {}): { dir: string; gameDir: string } {
  const versionsDir = join(root, '.minecraft', 'versions')
  const dir = join(versionsDir, id)
  mkdirSync(join(dir, 'CMC'), { recursive: true })
  writeFileSync(
    join(dir, `${id}.json`),
    JSON.stringify({ id, type: 'release', mainClass: 'net.minecraft.client.main.Main', javaVersion: { majorVersion: 17 } })
  )
  const gameDir = join(root, '.minecraft')
  writeFileSync(
    join(dir, 'CMC', 'instance.json'),
    JSON.stringify({
      id,
      name: id,
      mcVersion: id,
      loader: { type: 'fabric', version: '0.20.1' },
      javaPath: null,
      memoryMB: null,
      jvmArgs: [],
      createdAt: new Date().toISOString(),
      lastPlayed: null,
      source: { type: 'manual', projectId: null, versionId: id },
      isolation: true,
      ...meta
    })
  )
  return { dir, gameDir }
}

beforeAll(async () => {
  root = mkdtempSync(join(tmpdir(), 'cmc-default-icon-'))
  const resDir = join(root, 'res', 'icons')
  mkdirSync(join(resDir, 'blocks'), { recursive: true })
  mkdirSync(join(resDir, 'loaders'), { recursive: true })
  writeFileSync(join(resDir, 'blocks', 'grass_block.png'), PNG)
  writeFileSync(join(resDir, 'loaders', 'fabric.png'), PNG)
  process.env['CMC_DATA_DIR'] = root
  process.env['CMC_RES_DIR'] = resDir
  icons = await import('./defaultIcon')
  const { ensureBuiltinIcons } = await import('./icons')
  await ensureBuiltinIcons()
})

afterAll(() => {
  delete process.env['CMC_DATA_DIR']
  delete process.env['CMC_RES_DIR']
})

describe('applyDefaultIcon', () => {
  it('gives a loader install the matching built-in icon', async () => {
    const { dir } = makeVersion('1.21.4-Fabric 0.20.1')
    const target = await icons.applyDefaultIcon('1.21.4-Fabric 0.20.1', 'fabric')
    expect(target).toBe(join(dir, 'CMC', 'icon.png'))
    const meta = JSON.parse(readFileSync(join(dir, 'CMC', 'instance.json'), 'utf8'))
    expect(meta.icon).toBe(target)
  })

  it('falls back to the grass block for unknown loader types', async () => {
    const { dir } = makeVersion('1.21.4')
    const target = await icons.applyDefaultIcon('1.21.4', 'vanilla')
    expect(target).toBe(join(dir, 'CMC', 'icon.png'))
  })

  it('never overwrites a custom icon', async () => {
    const { dir } = makeVersion('自定义包', { icon: 'C:/somewhere/mine.png' })
    expect(await icons.applyDefaultIcon('自定义包', 'fabric')).toBeNull()
    const meta = JSON.parse(readFileSync(join(dir, 'CMC', 'instance.json'), 'utf8'))
    expect(meta.icon).toBe('C:/somewhere/mine.png')
  })

  it('returns null for a version that is not installed', async () => {
    expect(await icons.applyDefaultIcon('不存在的版本', 'fabric')).toBeNull()
  })
})
