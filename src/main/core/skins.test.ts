import { describe, expect, it } from 'vitest'
import { packFormatFor } from './skins'

describe('packFormatFor', () => {
  it('maps the versions this launcher installs', () => {
    expect(packFormatFor('1.20.1')).toBe(15)
    expect(packFormatFor('1.21.1')).toBe(34)
    expect(packFormatFor('1.21.4')).toBe(46)
    expect(packFormatFor('1.20.4')).toBe(22)
    expect(packFormatFor('1.19.2')).toBe(9)
    expect(packFormatFor('1.12.2')).toBe(3)
    expect(packFormatFor('1.7.10')).toBe(1)
  })

  it('ignores a loader prefix and unknown versions fall back safely', () => {
    expect(packFormatFor('Forge 1.20.1-47.4.29')).toBe(15)
    expect(packFormatFor('weird')).toBe(46)
  })
})
