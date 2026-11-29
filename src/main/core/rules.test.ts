import { describe, expect, it } from 'vitest'
import { isAllowed, type RuleContext } from './rules'
import { libraryKey, mavenPath, parseMavenName } from './maven'

const win: RuleContext = { osName: 'windows', osArch: 'x64', osVersion: '10.0', features: {} }
const mac: RuleContext = { osName: 'osx', osArch: 'arm64', osVersion: '14.0', features: {} }

describe('rules.isAllowed', () => {
  it('allows everything when no rules are present', () => {
    expect(isAllowed(undefined, win)).toBe(true)
    expect(isAllowed([], mac)).toBe(true)
  })

  it('denies when the only rule targets another OS', () => {
    expect(isAllowed([{ action: 'allow', os: { name: 'osx' } }], win)).toBe(false)
    expect(isAllowed([{ action: 'allow', os: { name: 'osx' } }], mac)).toBe(true)
  })

  it('lets the last matching rule win', () => {
    const rules = [{ action: 'allow' as const }, { action: 'deny' as const, os: { name: 'windows' as const } }]
    expect(isAllowed(rules, win)).toBe(false)
    expect(isAllowed(rules, mac)).toBe(true)
  })

  it('matches boolean features exactly', () => {
    const rules = [
      { action: 'allow' as const, features: { has_custom_resolution: true } },
      { action: 'allow' as const }
    ]
    // The feature rule is skipped without the feature; the trailing allow applies.
    expect(isAllowed(rules, win)).toBe(true)
    expect(isAllowed(rules, { ...win, features: { has_custom_resolution: true } })).toBe(true)

    // A feature-only allow means "denied unless the feature is on".
    const strict = [{ action: 'allow' as const, features: { is_demo_user: true } }]
    expect(isAllowed(strict, win)).toBe(false)
    expect(isAllowed(strict, { ...win, features: { is_demo_user: true } })).toBe(true)
  })

  it('treats an invalid version regex as a non-match', () => {
    expect(isAllowed([{ action: 'allow', os: { version: '([' } }], win)).toBe(false)
  })
})

describe('maven', () => {
  it('parses group:artifact:version with optional classifier and extension', () => {
    expect(parseMavenName('net.lwjgl:lwjgl:3.3.3')).toEqual({
      group: 'net.lwjgl',
      artifact: 'lwjgl',
      version: '3.3.3',
      classifier: undefined,
      ext: 'jar'
    })
    expect(parseMavenName('net.lwjgl:lwjgl:3.3.3:natives-windows@zip')).toEqual({
      group: 'net.lwjgl',
      artifact: 'lwjgl',
      version: '3.3.3',
      classifier: 'natives-windows',
      ext: 'zip'
    })
    expect(parseMavenName('broken')).toBeNull()
  })

  it('builds repository paths', () => {
    const plain = parseMavenName('com.mojang:logging:1.5.10')!
    expect(mavenPath(plain)).toBe('com/mojang/logging/1.5.10/logging-1.5.10.jar')
    const natives = parseMavenName('org.lwjgl:lwjgl:3.3.3:natives-windows')!
    expect(mavenPath(natives)).toBe('org/lwjgl/lwjgl/3.3.3/lwjgl-3.3.3-natives-windows.jar')
  })

  it('de-duplicates by group:artifact:classifier so child versions win', () => {
    expect(libraryKey('net.lwjgl:lwjgl:3.3.3')).toBe('net.lwjgl:lwjgl:jar')
    // Different classifiers must stay distinct, otherwise the merge would drop
    // every platform native (the bug that broke the Fabric profile below).
    expect(libraryKey('net.lwjgl:lwjgl:3.3.9:natives-windows')).toBe(
      'net.lwjgl:lwjgl:natives-windows:jar'
    )
    expect(libraryKey('net.lwjgl:lwjgl:3.3.9:natives-windows')).not.toBe(
      libraryKey('net.lwjgl:lwjgl:3.3.9')
    )
  })
})
