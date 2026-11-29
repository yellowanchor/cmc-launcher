import { describe, expect, it } from 'vitest'
import { totalmem } from 'node:os'
import {
  defaultJvmArgs,
  defaultMemoryMB,
  defaultSettings,
  normalizePriority,
  sanitizeJvmArgs
} from './settings'

describe('defaultMemoryMB', () => {
  it('stays within sane bounds on any machine', () => {
    const mb = defaultMemoryMB()
    expect(mb).toBeGreaterThanOrEqual(2048)
    expect(mb).toBeLessThanOrEqual(8192)
    expect(mb % 1024).toBe(0)
    expect(mb).toBeLessThan(totalmem() / 1024 / 1024)
  })
})

describe('defaultJvmArgs', () => {
  it('enables a modern collector and forces utf-8 console output', () => {
    const args = defaultJvmArgs()
    expect(args).toContain('-XX:+UseG1GC')
    expect(args).toContain('-Dfile.encoding=UTF-8')
    // No deprecated CMS/G1 flags that newer JVMs refuse to start with.
    expect(args.some((arg) => arg.startsWith('-XX:+UseConcMarkSweepGC'))).toBe(false)
  })

  it('never ships an -XX flag the JVM does not know', () => {
    // Regression: "G1NewSpaceSizePercent" made every launch abort with
    // "Unrecognized VM option" (window flashed and closed).
    const args = defaultJvmArgs()
    expect(args.some((arg) => arg.includes('G1NewSpaceSizePercent'))).toBe(false)
    // Version-gated tuning is deliberately empty, not in the static defaults.
    expect(args.some((arg) => arg.includes('G1NewSizePercent'))).toBe(false)
  })
})

describe('sanitizeJvmArgs', () => {
  it('drops flags saved by older builds that abort JVM startup', () => {
    const cleaned = sanitizeJvmArgs([
      '-XX:+UseG1GC',
      '-XX:G1NewSpaceSizePercent=20',
      '-XX:G1NewSizePercent=20',
      '-Dfile.encoding=UTF-8'
    ])
    expect(cleaned).toEqual(['-XX:+UseG1GC', '-Dfile.encoding=UTF-8'])
  })

  it('keeps user-supplied flags it does not know about', () => {
    expect(sanitizeJvmArgs(['-Djava.awt.headless=false'])).toEqual(['-Djava.awt.headless=false'])
  })
})

describe('normalizePriority', () => {
  it("accepts PCL's three levels and defaults everything else to normal", () => {
    expect(normalizePriority('high')).toBe('high')
    expect(normalizePriority('low')).toBe('low')
    expect(normalizePriority('normal')).toBe('normal')
    expect(normalizePriority('HIGH')).toBe('normal')
    expect(normalizePriority(0)).toBe('normal')
    expect(normalizePriority(undefined)).toBe('normal')
  })
})
describe('versionIsolation default', () => {
  it('is on unless explicitly turned off', () => {
    // The global switch feeds `createInstance`, so a missing/false-y value must
    // never silently disable isolation for newly installed versions.
    expect(defaultSettings().versionIsolation).toBe(true)
  })
})
