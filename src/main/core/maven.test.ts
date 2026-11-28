import { describe, expect, it } from 'vitest'
import { currentContext } from './rules'
import { isNativeClassifierCompatible, resolveLibrary, type Library } from './maven'

const ctx = currentContext()

function lib(name: string): Library {
  return {
    name,
    downloads: {
      artifact: { path: 'x/y.jar', sha1: '', size: 0, url: 'https://example.invalid/x/y.jar' }
    }
  }
}

describe('isNativeClassifierCompatible', () => {
  it('keeps plain windows natives on x64', () => {
    expect(isNativeClassifierCompatible('natives-windows', 'x64')).toBe(true)
    expect(isNativeClassifierCompatible('natives-windows-x64', 'x64')).toBe(true)
    expect(isNativeClassifierCompatible('natives-windows-amd64', 'x64')).toBe(true)
  })

  it('drops arm64 natives on x64 (MC 26.x ships both without os.arch rules)', () => {
    expect(isNativeClassifierCompatible('natives-windows-arm64', 'x64')).toBe(false)
    expect(isNativeClassifierCompatible('natives-windows-x86', 'x64')).toBe(false)
  })

  it('drops x64 natives on arm64', () => {
    expect(isNativeClassifierCompatible('natives-windows-x64', 'arm64')).toBe(false)
    expect(isNativeClassifierCompatible('natives-windows-arm64', 'arm64')).toBe(true)
  })

  it('ignores classifiers that are not native archives', () => {
    expect(isNativeClassifierCompatible('sources', 'x64')).toBe(true)
    expect(isNativeClassifierCompatible('natives-windows-x86', 'x64')).toBe(false)
  })
})

describe('resolveLibrary arch filtering', () => {
  it('excludes a foreign-arch natives jar', () => {
    expect(resolveLibrary(lib('org.lwjgl:lwjgl:3.4.3:natives-windows-arm64'), ctx)).toBeNull()
  })

  it('keeps the matching-arch natives jar and plain jars', () => {
    const wanted = lib(`org.lwjgl:lwjgl:3.4.3:natives-${process.platform === 'win32' ? 'windows' : 'linux'}`)
    expect(resolveLibrary(wanted, ctx)?.kind).toBe('jar')
    expect(resolveLibrary(lib('org.lwjgl:lwjgl:3.4.3'), ctx)?.kind).toBe('jar')
  })
})
