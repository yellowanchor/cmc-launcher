import { mkdtempSync, rmSync, writeFileSync, readFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { afterAll, describe, expect, it } from 'vitest'
import { applyLanguagePreference, applyWindowPreference, patchOptionsFullscreen, patchOptionsLanguage } from './optionsTxt'
import type { GameWindowSize } from './windowSize'

const dirs: string[] = []

function tempDir(): string {
  const dir = mkdtempSync(join(tmpdir(), 'cmc-options-'))
  dirs.push(dir)
  return dir
}

const windowed: GameWindowSize = { mode: 'default', fullscreen: false, width: 854, height: 480 }
const full: GameWindowSize = { mode: 'fullscreen', fullscreen: true, width: 0, height: 0 }

describe('patchOptionsFullscreen', () => {
  it('flips an existing fullscreen line and keeps every other line', () => {
    const before = ['version:3955', 'fullscreen:true', 'guiScale:0', ''].join('\n')
    const after = patchOptionsFullscreen(before, false)
    expect(after).toBe(['version:3955', 'fullscreen:false', 'guiScale:0', ''].join('\n'))
  })

  it('keeps CRLF files CRLF', () => {
    const before = 'fullscreen:false\r\nguiScale:0\r\n'
    const after = patchOptionsFullscreen(before, true)
    expect(after).toBe('fullscreen:true\r\nguiScale:0\r\n')
  })

  it('adds the key when the file predates it', () => {
    expect(patchOptionsFullscreen('guiScale:0\n', true)).toBe('guiScale:0\nfullscreen:true\n')
    expect(patchOptionsFullscreen('guiScale:0', true)).toBe('guiScale:0\nfullscreen:true')
  })

  it('is a no-op when the value already matches', () => {
    const before = 'fullscreen:false\nguiScale:0\n'
    expect(patchOptionsFullscreen(before, false)).toBe(before)
  })
})

describe('applyWindowPreference', () => {
  afterAll(() => {
    for (const dir of dirs) rmSync(dir, { recursive: true, force: true })
  })

  it('reports missing when the instance never ran', async () => {
    const dir = tempDir()
    await expect(applyWindowPreference(dir, windowed)).resolves.toBe('missing')
  })

  it('rewrites a saved fullscreen:true before a windowed launch', async () => {
    const dir = tempDir()
    writeFileSync(join(dir, 'options.txt'), 'version:3955\nfullscreen:true\n')
    await expect(applyWindowPreference(dir, windowed)).resolves.toBe('patched')
    expect(readFileSync(join(dir, 'options.txt'), 'utf8')).toContain('fullscreen:false')
  })

  it('rewrites back to fullscreen when the user picks 全屏', async () => {
    const dir = tempDir()
    writeFileSync(join(dir, 'options.txt'), 'fullscreen:false\n')
    await expect(applyWindowPreference(dir, full)).resolves.toBe('patched')
    expect(readFileSync(join(dir, 'options.txt'), 'utf8')).toContain('fullscreen:true')
  })

  it('reports unchanged when the file already agrees', async () => {
    const dir = tempDir()
    writeFileSync(join(dir, 'options.txt'), 'fullscreen:false\n')
    await expect(applyWindowPreference(dir, windowed)).resolves.toBe('unchanged')
  })
})

describe('patchOptionsLanguage', () => {
  it('seeds lang when absent and keeps the existing EOL', () => {
    expect(patchOptionsLanguage('fullscreen:false\n')).toBe('fullscreen:false\nlang:zh_cn\n')
    expect(patchOptionsLanguage('fullscreen:false\r\n')).toBe('fullscreen:false\r\nlang:zh_cn\r\n')
  })

  it('never overrides a language the player already picked', () => {
    expect(patchOptionsLanguage('lang:en_us\n')).toBe('lang:en_us\n')
  })
})

describe('applyLanguagePreference', () => {
  it('writes the line once, then reports unchanged', async () => {
    const dir = tempDir()
    writeFileSync(join(dir, 'options.txt'), 'fov:0\n', 'utf8')
    await expect(applyLanguagePreference(dir, true)).resolves.toBe('patched')
    expect(readFileSync(join(dir, 'options.txt'), 'utf8')).toContain('lang:zh_cn')
    await expect(applyLanguagePreference(dir, true)).resolves.toBe('unchanged')
    await expect(applyLanguagePreference(dir, false)).resolves.toBe('unchanged')
  })
})
