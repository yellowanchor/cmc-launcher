import { describe, expect, it } from 'vitest'
import { compareMcVersions } from './modrinth'

describe('compareMcVersions', () => {
  it('orders by numeric segments, newest first', () => {
    const sorted = ['1.20.1', '26.3', '1.21.4', '1.21.10', '1.16.5'].sort(compareMcVersions)
    expect(sorted).toEqual(['26.3', '1.21.10', '1.21.4', '1.20.1', '1.16.5'])
  })

  it('keeps a release ahead of its pre-releases', () => {
    const sorted = ['26.3-rc-1', '26.3', '26.3-rc-2'].sort(compareMcVersions)
    expect(sorted[0]).toBe('26.3')
  })

  it('falls back to equality for the same version', () => {
    expect(compareMcVersions('1.21.4', '1.21.4')).toBe(0)
  })
})
