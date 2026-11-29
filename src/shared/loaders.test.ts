import { describe, expect, it } from 'vitest'
import { defaultVersionName, LOADER_LABELS, LOADER_TYPES } from './loaders'

describe('defaultVersionName', () => {
  it('uses the plain Minecraft version for vanilla installs', () => {
    expect(defaultVersionName('1.20.1', 'vanilla', '')).toBe('1.20.1')
  })

  it('appends the loader and its build, PCL style', () => {
    expect(defaultVersionName('26.3', 'fabric', '0.20.1')).toBe('26.3-Fabric 0.20.1')
    expect(defaultVersionName('1.20.1', 'forge', '47.4.29')).toBe('1.20.1-Forge 47.4.29')
    expect(defaultVersionName('1.21.1', 'neoforge', '21.1.80')).toBe('1.21.1-NeoForge 21.1.80')
  })

  it('falls back to the Minecraft version when a loader has no build', () => {
    expect(defaultVersionName('1.20.1', 'fabric', '')).toBe('1.20.1')
  })

  it('covers every loader type with a label', () => {
    for (const type of LOADER_TYPES) expect(LOADER_LABELS[type]).toBeTruthy()
  })
})
