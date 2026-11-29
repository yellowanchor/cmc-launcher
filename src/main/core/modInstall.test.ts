import { describe, expect, it } from 'vitest'
import { targetFileName } from './modInstall'

const JAR = 'create-1.21.1-6.0.4.jar'

describe('targetFileName', () => {
  it('uses PCL2 bracket + original file name', () => {
    expect(targetFileName(JAR, '机械动力', 'bracket')).toBe('[机械动力] create-1.21.1-6.0.4.jar')
    expect(targetFileName(JAR, '机械动力', 'bracket-full')).toBe('【机械动力】create-1.21.1-6.0.4.jar')
  })

  it('puts the chinese name before or after the original name', () => {
    expect(targetFileName(JAR, '机械动力', 'name-first')).toBe('机械动力-create-1.21.1-6.0.4.jar')
    expect(targetFileName(JAR, '机械动力', 'name-last')).toBe('create-1.21.1-6.0.4-机械动力.jar')
  })

  it('keeps the original when asked to', () => {
    expect(targetFileName(JAR, '机械动力', 'original')).toBe(JAR)
  })

  it('sanitises characters that break a windows path', () => {
    expect(targetFileName(JAR, 'a/b:c', 'bracket')).toBe('[a_b_c] create-1.21.1-6.0.4.jar')
  })

  it('falls back to .jar when the original has no extension', () => {
    expect(targetFileName('create', '机械动力', 'bracket')).toBe('[机械动力] create.jar')
  })
})
