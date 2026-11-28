import { describe, expect, it } from 'vitest'
import {
  loaderVersionId,
  matchesNeoforge,
  neoforgePrefix,
  parseMavenVersions,
  sortLoaderVersions,
  type LoaderVersion
} from './loader'

describe('neoforge version mapping', () => {
  it('maps a Minecraft version to its NeoForge prefix', () => {
    expect(neoforgePrefix('1.21.4')).toBe('21.4.')
    expect(neoforgePrefix('1.20.6')).toBe('20.6.')
    // Plain 1.21 releases use the 21.0.x line.
    expect(neoforgePrefix('1.21')).toBe('21.0.')
    expect(neoforgePrefix('not-a-version')).toBeNull()
  })

  it('accepts only builds of the matching line', () => {
    expect(matchesNeoforge('1.21.4', '21.4.137')).toBe(true)
    expect(matchesNeoforge('1.21.4', '21.1.80')).toBe(false)
    expect(matchesNeoforge('1.21.1', '21.1.80')).toBe(true)
    expect(matchesNeoforge('1.21.1', '21.1.80-beta')).toBe(true)
  })
})

describe('parseMavenVersions', () => {
  it('collects every <version> entry in document order', () => {
    const xml = `<?xml version="1.0" encoding="UTF-8"?>
      <metadata>
        <versioning>
          <versions>
            <version>21.4.100</version>
            <version> 21.4.137 </version>
          </versions>
        </versioning>
      </metadata>`
    expect(parseMavenVersions(xml)).toEqual(['21.4.100', '21.4.137'])
  })

  it('returns an empty list for documents without versions', () => {
    expect(parseMavenVersions('<metadata></metadata>')).toEqual([])
  })
})

describe('sortLoaderVersions', () => {
  const make = (version: string, stable: boolean): LoaderVersion => ({
    type: 'fabric',
    version,
    stable,
    releasedAt: null
  })

  it('puts stable builds first, then newest version first', () => {
    const sorted = sortLoaderVersions([
      make('0.16.9', true),
      make('0.17.0-beta.1', false),
      make('0.16.14', true),
      make('0.12.0', true)
    ])
    expect(sorted.map((v) => v.version)).toEqual(['0.16.14', '0.16.9', '0.12.0', '0.17.0-beta.1'])
  })
})

describe('loaderVersionId', () => {
  it('follows each vendor convention', () => {
    expect(loaderVersionId('fabric', '1.21.4', '0.16.14')).toBe('fabric-loader-0.16.14-1.21.4')
    expect(loaderVersionId('quilt', '1.21.4', '0.27.1')).toBe('quilt-loader-0.27.1-1.21.4')
    expect(loaderVersionId('forge', '1.20.1', '47.2.0')).toBe('1.20.1-forge-47.2.0')
    expect(loaderVersionId('neoforge', '1.21.4', '21.4.137')).toBe('1.21.4-neoforge-21.4.137')
  })
})
