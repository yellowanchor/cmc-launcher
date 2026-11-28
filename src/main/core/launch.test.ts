import { describe, expect, it } from 'vitest'
import { crashHint, jvmTuningArgs } from './launch'

describe('jvmTuningArgs', () => {
  it('adds no experimental GC flags on any JVM', () => {
    // JDK 25 rejects -XX:G1NewSizePercent without UnlockExperimentalVMOptions,
    // and JDK 8 does not know the mistyped G1NewSpaceSizePercent at all.
    for (const major of [8, 17, 21, 25]) {
      const args = jvmTuningArgs(major)
      expect(args.filter((arg) => arg.startsWith('-XX'))).toEqual([])
    }
  })
})

describe('crashHint', () => {
  it('explains an unknown JVM option instead of a silent flash', () => {
    const output = [
      "Unrecognized VM option 'G1NewSpaceSizePercent=20'",
      "Did you mean 'G1NewSizePercent=<value>'?",
      'Error: Could not create the Java Virtual Machine.'
    ].join('\n')
    expect(crashHint(output)).toContain('G1NewSpaceSizePercent=20')
  })

  it('explains an experimental flag rejected by a modern JVM', () => {
    const output = [
      "Error: VM option 'G1NewSizePercent' is experimental and must be enabled via -XX:+UnlockExperimentalVMOptions.",
      "Improperly specified VM option 'G1NewSizePercent=20'",
      'Error: Could not create the Java Virtual Machine.'
    ].join('\n')
    expect(crashHint(output)).toContain('G1NewSizePercent')
  })

  it('explains a Java that is too old and a missing main class', () => {
    expect(crashHint('java.lang.UnsupportedClassVersionError: net/minecraft/client/main/Main')).toContain('Java 版本过低')
    expect(crashHint('Error: Could not find or load main class net.minecraft.client.main.Main')).toContain('找不到主类')
  })

  it('stays quiet for ordinary crashes', () => {
    expect(crashHint('[Render thread/ERROR]: java.lang.NullPointerException')).toBeNull()
  })
})
