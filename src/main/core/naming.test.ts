import { mkdtempSync, mkdirSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, beforeAll, describe, expect, it } from 'vitest'

// `paths.ts` caches the data root on first import, so point it at a scratch
// directory *before* any business module is loaded.
let root = ''
beforeAll(() => {
  root = mkdtempSync(join(tmpdir(), 'cmc-naming-'))
  process.env['CMC_DATA_DIR'] = root
})
afterAll(() => {
  rmSync(root, { recursive: true, force: true })
  delete process.env['CMC_DATA_DIR']
})

describe('version naming', () => {
  it('replaces characters Windows forbids in a folder name', async () => {
    const { sanitizeVersionName } = await import('./install')
    expect(sanitizeVersionName('落幕曲')).toBe('落幕曲')
    expect(sanitizeVersionName('a/b\\c:d*e?f"g<h>i|j')).toBe('a_b_c_d_e_f_g_h_i_j')
    expect(sanitizeVersionName('  带空格  ')).toBe('带空格')
  })

  it('strips trailing dots and spaces and clamps the length', async () => {
    const { sanitizeVersionName } = await import('./install')
    expect(sanitizeVersionName('name. . ')).toBe('name')
    expect(sanitizeVersionName('x'.repeat(200))).toHaveLength(64)
    expect(sanitizeVersionName('   ')).toBe('')
  })

  it('suffixes duplicates instead of overwriting an installed version', async () => {
    const { getPaths } = await import('../paths')
    const { uniqueVersionId } = await import('./install')
    const versions = getPaths().versionsDir
    mkdirSync(join(versions, '落幕曲'), { recursive: true })
    expect(uniqueVersionId('落幕曲')).toBe('落幕曲 (2)')
    mkdirSync(join(versions, '落幕曲 (2)'), { recursive: true })
    expect(uniqueVersionId('落幕曲')).toBe('落幕曲 (3)')
    expect(uniqueVersionId('没用过')).toBe('没用过')
  })
})
