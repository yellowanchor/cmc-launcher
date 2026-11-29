import { describe, expect, it } from 'vitest'
import { pickNewestPackVersion } from './modpackUpdates'

describe('pickNewestPackVersion', () => {
  it('returns the entry with the newest publish date', () => {
    const newest = pickNewestPackVersion([
      { id: 'a', name: 'A', version_number: '1.0', date_published: '2026-01-02T00:00:00Z' },
      { id: 'b', name: 'B', version_number: '1.1', date_published: '2026-03-04T00:00:00Z' },
      { id: 'c', name: 'C', version_number: '0.9', date_published: '2025-12-31T00:00:00Z' }
    ])
    expect(newest?.id).toBe('b')
  })

  it('returns null for an empty list', () => {
    expect(pickNewestPackVersion([])).toBeNull()
  })
})
