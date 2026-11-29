import { describe, expect, it } from 'vitest'
import { gcArgs, stripGcArgs, windowsBuildNumber } from './gc'
import { pickGcEngine } from '@shared/gc'

/**
 * These presets come from PCL's 「内存管理」 (`ModLaunch.vb`, `LaunchAdvanceGC`).
 * The important invariants: every preset unlocks experimental options first
 * (otherwise modern JDKs abort the VM), ZGC never reaches Java 14 or older, and
 * the user's own GC flags are dropped so the preset actually wins.
 */
describe('GC preset selection', () => {
  it('keeps ZGC away from Java versions that cannot run it', () => {
    expect(pickGcEngine('auto-zgc', 8, 22631)).toBe('g1gc')
    expect(pickGcEngine('auto-zgc', 14, 22631)).toBe('g1gc')
    expect(pickGcEngine('auto-zgc', 15, 22631)).toBe('zgc')
    expect(pickGcEngine('generational-zgc', 20, 22631)).toBe('g1gc')
    expect(pickGcEngine('generational-zgc', 21, 22631)).toBe('zgc')
  })

  it('falls back to G1GC on Windows builds older than 1809 and never on custom', () => {
    expect(pickGcEngine('auto-zgc', 25, 17762)).toBe('g1gc')
    expect(pickGcEngine('auto-zgc', 25, 17763)).toBe('zgc')
    expect(pickGcEngine('custom', 25, 22631)).toBeNull()
  })
})

describe('gcArgs', () => {
  it('adds nothing at all for the custom mode', () => {
    expect(gcArgs('custom', 21, 22631)).toEqual([])
  })

  it('unlocks experimental options before any G1 sizing flag', () => {
    const args = gcArgs('tuned-g1gc', 21, 22631)
    expect(args[0]).toBe('-XX:+UnlockExperimentalVMOptions')
    expect(args).toContain('-XX:+UseG1GC')
    expect(args).toContain('-XX:G1NewSizePercent=20')
    expect(args).toContain('-XX:G1ReservePercent=20')
    expect(args).toContain('-XX:G1HeapRegionSize=32M')
    expect(args).toContain('-XX:MaxGCPauseMillis=50')
    // Java 12+ tuning only, and never the Java 8-only flag.
    expect(args).toContain('-XX:MinHeapFreeRatio=25')
    expect(args).toContain('-XX:MaxHeapFreeRatio=40')
    expect(args).not.toContain('-XX:+ParallelRefProcEnabled')
  })

  it('keeps the tuned preset minimal on Java 8', () => {
    const args = gcArgs('tuned-g1gc', 8, 22631)
    expect(args).toContain('-XX:+ParallelRefProcEnabled')
    expect(args).not.toContain('-XX:MinHeapFreeRatio=25')
    expect(args).not.toContain('-XX:UseCompactObjectHeaders')
  })

  it('enables generational ZGC only where it is still experimental', () => {
    expect(gcArgs('generational-zgc', 21, 22631)).toEqual([
      '-XX:+UnlockExperimentalVMOptions',
      '-XX:+UseZGC',
      '-XX:+ZGenerational'
    ])
    // Java 23+ makes generational ZGC the default, Java 25 adds compact headers.
    const modern = gcArgs('generational-zgc', 25, 22631)
    expect(modern).toContain('-XX:+UseZGC')
    expect(modern).not.toContain('-XX:+ZGenerational')
    expect(modern).toContain('-XX:+UseCompactObjectHeaders')
  })

  it('drops user GC flags but keeps everything else', () => {
    const user = [
      '-XX:+UseG1GC',
      '-XX:MaxGCPauseMillis=100',
      '-XX:+UseZGC',
      '-XX:+ZGenerational',
      '-Dfile.encoding=UTF-8',
      '-Dfml.ignoreInvalidMinecraftCertificates=True'
    ]
    expect(stripGcArgs(user)).toEqual([
      '-Dfile.encoding=UTF-8',
      '-Dfml.ignoreInvalidMinecraftCertificates=True'
    ])
  })

  it('reads a Windows build number on Windows only', () => {
    const build = windowsBuildNumber()
    if (process.platform === 'win32') expect(build).toBeGreaterThan(0)
    else expect(build).toBeNull()
  })
})
