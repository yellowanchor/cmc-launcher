import { describe, expect, it } from 'vitest'
import { mirrorUrl } from './forge'

describe('mirrorUrl', () => {
  it('rewrites NeoForge release URLs to the BMCLAPI maven mirror', () => {
    expect(
      mirrorUrl('https://maven.neoforged.net/releases/org/ow2/asm/asm-util/9.7/asm-util-9.7.jar')
    ).toBe('https://bmclapi2.bangbang93.com/maven/org/ow2/asm/asm-util/9.7/asm-util-9.7.jar')
  })

  it('rewrites Forge maven URLs', () => {
    expect(
      mirrorUrl('https://maven.minecraftforge.net/net/minecraftforge/forge/1.20.1-47.4.29/forge-1.20.1-47.4.29-universal.jar')
    ).toBe(
      'https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/1.20.1-47.4.29/forge-1.20.1-47.4.29-universal.jar'
    )
  })

  it('returns null for hosts it cannot mirror', () => {
    expect(mirrorUrl('https://libraries.minecraft.net/com/google/guava/guava/25.1-jre/guava-25.1-jre.jar')).toBeNull()
  })
})
