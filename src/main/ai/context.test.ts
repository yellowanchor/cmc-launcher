import { describe, expect, it } from 'vitest'
import { classifyExit, redactContext } from './context'

const base = { stoppedByUser: false, sawStopping: false, uptimeMs: 60_000 }

describe('classifyExit', () => {
  it('treats a player-requested stop as graceful', () => {
    const result = classifyExit({ ...base, code: null, stoppedByUser: true })
    expect(result.classified).toBe('graceful')
  })

  it('treats a non-zero exit as a crash', () => {
    const result = classifyExit({ ...base, code: 1 })
    expect(result.classified).toBe('crash')
    expect(result.hint).toBeUndefined()
  })

  it('treats a spawn error as a crash with a hint', () => {
    const result = classifyExit({ ...base, code: null, error: 'spawn ENOENT' })
    expect(result.classified).toBe('crash')
    expect(result.hint).toContain('没能启动')
  })

  it('flags a window that closed immediately', () => {
    const result = classifyExit({ ...base, code: 0, uptimeMs: 3000 })
    expect(result.classified).toBe('crash')
    expect(result.hint).toContain('很快退出')
  })

  it('accepts a clean exit that printed Stopping!', () => {
    const result = classifyExit({ ...base, code: 0, sawStopping: true })
    expect(result.classified).toBe('graceful')
  })
})

describe('redactContext', () => {
  it('removes access tokens, uuids and the user profile path', () => {
    const raw = [
      'java -Xmx2G --accessToken 0123456789abcdef --uuid 069a79f4-44e9-4726-a5be-fca90e38aaf5',
      '{"accessToken":"abc.def.ghi","refreshToken":"r-fresh"}',
      'at C:\\Users\\djc\\AppData\\Roaming\\.minecraft\\versions\\26.3\\26.3.jar'
    ].join('\n')
    const out = redactContext(raw)
    expect(out).not.toContain('0123456789abcdef')
    expect(out).not.toContain('069a79f4-44e9-4726-a5be-fca90e38aaf5')
    expect(out).not.toContain('abc.def.ghi')
    expect(out).not.toContain('C:\\Users\\djc')
    expect(out).toContain('<redacted>')
    expect(out).toContain('%USERPROFILE%')
  })
})
