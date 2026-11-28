import { describe, expect, it } from 'vitest'
import { mergeVersions, type VersionJson } from './version'

const parent: VersionJson = {
  id: '1.21.4',
  type: 'release',
  mainClass: 'net.minecraft.client.main.Main',
  assets: '19',
  assetIndex: { id: '19', url: 'https://example.invalid/19.json' },
  javaVersion: { component: 'java-runtime-delta', majorVersion: 21 },
  libraries: [
    { name: 'com.mojang:logging:1.5.10' },
    { name: 'org.lwjgl:lwjgl:3.3.3' }
  ],
  arguments: {
    game: [{ value: ['--username', '${auth_player_name}'] }],
    jvm: ['-Djava.library.path=${natives_directory}']
  }
} as VersionJson

const fabric: VersionJson = {
  id: 'fabric-loader-0.16.9-1.21.4',
  inheritsFrom: '1.21.4',
  mainClass: 'net.fabricmc.loader.impl.launch.knot.KnotClient',
  libraries: [
    { name: 'net.fabricmc:fabric-loader:0.16.9' },
    { name: 'org.lwjgl:lwjgl:3.3.3' }
  ],
  arguments: { game: ['--fabric'] }
} as VersionJson

describe('mergeVersions', () => {
  const merged = mergeVersions(fabric, parent)

  it('keeps the child identity but drops inheritsFrom', () => {
    expect(merged.id).toBe('fabric-loader-0.16.9-1.21.4')
    expect(merged.inheritsFrom).toBeUndefined()
    expect(merged.mainClass).toBe('net.fabricmc.loader.impl.launch.knot.KnotClient')
  })

  it('inherits what the child does not define', () => {
    expect(merged.assetIndex?.id).toBe('19')
    expect(merged.assets).toBe('19')
    expect(merged.javaVersion?.majorVersion).toBe(21)
  })

  it('de-duplicates libraries by group:artifact, child first', () => {
    expect(merged.libraries?.map((l) => l.name)).toEqual([
      'net.fabricmc:fabric-loader:0.16.9',
      'org.lwjgl:lwjgl:3.3.3',
      'com.mojang:logging:1.5.10'
    ])
  })

  it('appends arguments parent first', () => {
    const game = merged.arguments?.game ?? []
    const flat = game.flatMap((entry) => (typeof entry === 'string' ? [entry] : entry.value))
    expect(flat).toEqual(['--username', '${auth_player_name}', '--fabric'])
    expect(merged.arguments?.jvm).toContain('-Djava.library.path=${natives_directory}')
  })
})
