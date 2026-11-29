import { mkdirSync, mkdtempSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'

let root = ''
let resDir = ''
let iconsStore: typeof import('./icons')

beforeAll(async () => {
  // `paths.ts` caches the data root on first use, so the env has to be set
  // before the module graph is imported (dynamic import below).
  root = mkdtempSync(join(tmpdir(), 'cmc-icons-'))
  resDir = join(root, 'res', 'icons')
  mkdirSync(join(resDir, 'blocks'), { recursive: true })
  mkdirSync(join(resDir, 'loaders'), { recursive: true })
  // 1×1 PNG is enough — the store only copies bytes around.
  const png = Buffer.from(
    '89504e470d0a1a0a0000000d494844520000000100000001080600000' +
      '01f15c4890000000d4944415478da63f8cfc0f01f000000ffff03000006000557bfabd40000000049454e44ae426082',
    'hex'
  )
  writeFileSync(join(resDir, 'blocks', 'cobblestone.png'), png)
  writeFileSync(join(resDir, 'loaders', 'fabric.png'), png)
  writeFileSync(join(resDir, 'blocks', 'readme.txt'), 'not an image')
  process.env['CMC_DATA_DIR'] = root
  process.env['CMC_RES_DIR'] = resDir
  iconsStore = await import('./icons')
})

afterAll(() => {
  delete process.env['CMC_DATA_DIR']
  delete process.env['CMC_RES_DIR']
})

describe('icon library', () => {
  it('copies shipped icons into CMC/icons and skips non-images', async () => {
    await iconsStore.ensureBuiltinIcons()
    const icons = await iconsStore.listPickerIcons()
    const builtin = icons.filter((icon) => icon.source === 'builtin')
    expect(builtin.map((icon) => icon.id).sort()).toEqual([
      'builtin:blocks/cobblestone',
      'builtin:loaders/fabric'
    ])
    // Labels come from the PCL-style table, not the file name.
    expect(builtin.find((icon) => icon.id === 'builtin:blocks/cobblestone')?.label).toBe('圆石')
    expect(builtin.every((icon) => icon.dataUrl.startsWith('data:image/png;base64,'))).toBe(true)
  })

  it('lists loose files dropped into CMC/icons as user icons', async () => {
    mkdirSync(join(root, 'CMC', 'icons'), { recursive: true })
    writeFileSync(join(root, 'CMC', 'icons', 'my-pack.png'), Buffer.from('89504e470d0a1a0a', 'hex'))
    const icons = await iconsStore.listPickerIcons()
    const user = icons.filter((icon) => icon.source === 'user')
    expect(user.map((icon) => icon.id)).toEqual(['user:my-pack.png'])
    expect(user[0]?.label).toBe('my-pack')
  })

  it('resolves a picker id back to a real file', async () => {
    expect(await iconsStore.iconFilePath('builtin:blocks/cobblestone')).toMatch(/cobblestone\.png$/)
    expect(await iconsStore.iconFilePath('user:my-pack.png')).toMatch(/my-pack\.png$/)
    expect(await iconsStore.iconFilePath('builtin:blocks/missing')).toBeNull()
  })
})
