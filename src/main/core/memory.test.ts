import { describe, expect, it } from 'vitest'
import {
  MEMORY_STEP_MB,
  autoMemoryMB,
  clampMemoryMB,
  countModFiles,
  formatGB,
  memorySegments
} from './memory'

describe('clampMemoryMB', () => {
  it('snaps to the slider grid', () => {
    expect(clampMemoryMB(4095)).toBe(4096)
    expect(clampMemoryMB(4400)).toBe(4608)
    expect(clampMemoryMB(1000) % MEMORY_STEP_MB).toBe(0)
  })

  it('clamps into the allowed range and survives junk input', () => {
    expect(clampMemoryMB(1)).toBe(512)
    expect(clampMemoryMB(1_000_000)).toBe(65536)
    expect(clampMemoryMB(Number.NaN)).toBe(2048)
  })
})

describe('countModFiles', () => {
  it('counts jars, zips and litemods but skips disabled ones', () => {
    expect(
      countModFiles(['a.jar', 'b.jar.disabled', 'c.zip', 'd.litemod', 'readme.txt', 'noext'])
    ).toBe(3)
  })

  it('is case insensitive', () => {
    expect(countModFiles(['Sodium.JAR', 'Iris.JAR.DISABLED'])).toBe(1)
  })
})

describe('autoMemoryMB', () => {
  it('never gives the game the last gigabyte', () => {
    // 3 GB free on a modded pack: PCL's stages would ask for ~2.5 GB.
    const gave = autoMemoryMB({ availableMB: 3072, modCount: 100, modable: true })
    expect(gave).toBeLessThanOrEqual(2048)
  })

  it('grows with the mod count', () => {
    const few = autoMemoryMB({ availableMB: 16384, modCount: 0, modable: true })
    const many = autoMemoryMB({ availableMB: 16384, modCount: 400, modable: true })
    expect(many).toBeGreaterThan(few)
  })

  it('gives vanilla versions a smaller heap than modded ones', () => {
    const vanilla = autoMemoryMB({ availableMB: 16384, modCount: 200, modable: false })
    const modded = autoMemoryMB({ availableMB: 16384, modCount: 200, modable: true })
    expect(modded).toBeGreaterThan(vanilla)
  })

  it('returns a slider-aligned value within the legal range', () => {
    for (const availableMB of [1024, 2048, 4096, 8192, 16384, 32768]) {
      const gave = autoMemoryMB({ availableMB, modCount: 50, modable: true })
      expect(gave % MEMORY_STEP_MB).toBe(0)
      expect(gave).toBeGreaterThanOrEqual(512)
      expect(gave).toBeLessThanOrEqual(65536)
    }
  })
})

describe('memorySegments', () => {
  it('splits used / game / free so the parts add up to 100%', () => {
    const seg = memorySegments(32768, 16384, 8192)
    expect(seg.usedPct).toBeCloseTo(50, 5)
    expect(seg.gamePct).toBeCloseTo(25, 5)
    expect(seg.freePct).toBeCloseTo(25, 5)
  })

  it('clamps an oversized request to the available memory', () => {
    const seg = memorySegments(16384, 12288, 8192)
    expect(seg.gameMB).toBe(4096)
    expect(seg.freePct).toBe(0)
    expect(seg.usedPct + seg.gamePct + seg.freePct).toBeCloseTo(100, 5)
  })
})

describe('formatGB', () => {
  it('prints one decimal and never a negative number', () => {
    expect(formatGB(9216)).toBe('9.0 GB')
    expect(formatGB(0)).toBe('0.0 GB')
    expect(formatGB(-5)).toBe('0.0 GB')
  })
})
