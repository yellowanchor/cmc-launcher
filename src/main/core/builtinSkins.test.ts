import { describe, expect, it } from 'vitest'
import { BUILTIN_SKINS } from './builtinSkins'

/** A skin texture must be a PNG whose IHDR reports 64×64 (modern) or 64×32. */
function pngSize(bytes: Buffer): { width: number; height: number } {
  expect(bytes.subarray(1, 4).toString('ascii')).toBe('PNG')
  return { width: bytes.readUInt32BE(16), height: bytes.readUInt32BE(20) }
}

describe('built-in skins', () => {
  it('ships 64×64 PNG textures for Steve and Alex', () => {
    for (const key of ['steve', 'alex'] as const) {
      const bytes = Buffer.from(BUILTIN_SKINS[key], 'base64')
      expect(bytes.length).toBeGreaterThan(500)
      expect(pngSize(bytes)).toEqual({ width: 64, height: 64 })
    }
  })

  it('keeps the two presets distinct', () => {
    expect(BUILTIN_SKINS.steve).not.toBe(BUILTIN_SKINS.alex)
  })
})
