import { describe, expect, it } from 'vitest'
import {
  DEFAULT_WINDOW_HEIGHT,
  DEFAULT_WINDOW_WIDTH,
  MIN_WINDOW_SIZE,
  clampWindowSize,
  describeWindowSize,
  normalizeWindowMode,
  resolveWindowSize,
  windowArgs
} from './windowSize'

describe('normalizeWindowMode', () => {
  it('keeps the five PCL modes and falls back to default', () => {
    expect(normalizeWindowMode('fullscreen')).toBe('fullscreen')
    expect(normalizeWindowMode('launcher')).toBe('launcher')
    expect(normalizeWindowMode('maximized')).toBe('maximized')
    expect(normalizeWindowMode('custom')).toBe('custom')
    expect(normalizeWindowMode('default')).toBe('default')
  })

  it('treats junk as default instead of throwing', () => {
    expect(normalizeWindowMode('gigantic')).toBe('default')
    expect(normalizeWindowMode(undefined)).toBe('default')
    expect(normalizeWindowMode(42)).toBe('default')
  })
})

describe('clampWindowSize', () => {
  it('clamps to the PCL range and rounds to integers', () => {
    expect(clampWindowSize(1, 854)).toBe(MIN_WINDOW_SIZE)
    expect(clampWindowSize(999999, 854)).toBe(99999)
    expect(clampWindowSize(1280.6, 854)).toBe(1281)
  })

  it('falls back when the value is not a number', () => {
    expect(clampWindowSize('wide', 854)).toBe(854)
    expect(clampWindowSize(Number.NaN, 480)).toBe(480)
  })
})

describe('resolveWindowSize', () => {
  it('default mode is 854x480, matching PCL', () => {
    const size = resolveWindowSize({ mode: 'default', width: 1920, height: 1080 })
    expect(size).toMatchObject({ mode: 'default', fullscreen: false })
    expect(size.width).toBe(DEFAULT_WINDOW_WIDTH)
    expect(size.height).toBe(DEFAULT_WINDOW_HEIGHT)
  })

  it('fullscreen mode only asks for --fullscreen', () => {
    const size = resolveWindowSize({ mode: 'fullscreen', width: 0, height: 0 })
    expect(size.fullscreen).toBe(true)
    expect(windowArgs(size)).toEqual(['--fullscreen'])
  })

  it('custom mode keeps the requested size and clamps tiny values', () => {
    const size = resolveWindowSize({ mode: 'custom', width: 1600, height: 900 })
    expect(windowArgs(size)).toEqual(['--width', '1600', '--height', '900'])

    const tiny = resolveWindowSize({ mode: 'custom', width: 10, height: 20 })
    expect(tiny.width).toBe(MIN_WINDOW_SIZE)
    expect(tiny.height).toBe(MIN_WINDOW_SIZE)
  })

  it('launcher mode mirrors the launcher client area', () => {
    const size = resolveWindowSize({
      mode: 'launcher',
      width: 0,
      height: 0,
      launcherSize: { width: 1180, height: 712 }
    })
    expect(windowArgs(size)).toEqual(['--width', '1180', '--height', '712'])
  })

  it('launcher mode falls back to the default when there is no window', () => {
    const size = resolveWindowSize({ mode: 'launcher', width: 0, height: 0 })
    expect(size.width).toBe(DEFAULT_WINDOW_WIDTH)
    expect(size.height).toBe(DEFAULT_WINDOW_HEIGHT)
  })

  it('maximized mode uses the screen work area', () => {
    const size = resolveWindowSize({
      mode: 'maximized',
      width: 0,
      height: 0,
      workArea: { width: 1920, height: 1032 }
    })
    expect(windowArgs(size)).toEqual(['--width', '1920', '--height', '1032'])
  })

  it('maximized mode falls back to the default without a screen', () => {
    const size = resolveWindowSize({ mode: 'maximized', width: 0, height: 0 })
    expect(size.width).toBe(DEFAULT_WINDOW_WIDTH)
  })

  it('unknown modes behave like default', () => {
    const size = resolveWindowSize({
      mode: 'nonsense' as unknown as 'default',
      width: 800,
      height: 600
    })
    expect(size.width).toBe(DEFAULT_WINDOW_WIDTH)
    expect(size.height).toBe(DEFAULT_WINDOW_HEIGHT)
  })
})

describe('describeWindowSize', () => {
  it('renders fullscreen and pixel sizes for the log line', () => {
    expect(describeWindowSize({ mode: 'fullscreen', fullscreen: true, width: 0, height: 0 })).toBe('全屏')
    expect(describeWindowSize({ mode: 'custom', fullscreen: false, width: 1280, height: 720 })).toBe(
      '1280 × 720'
    )
  })
})
