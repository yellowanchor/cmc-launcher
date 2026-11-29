import { describe, expect, it } from 'vitest'
import {
  LAUNCHER_VISIBILITIES,
  describeVisibility,
  normalizeVisibility,
  visibilityPlan
} from './visibility'

describe('normalizeVisibility', () => {
  it('keeps the five PCL behaviours', () => {
    for (const mode of LAUNCHER_VISIBILITIES) {
      expect(normalizeVisibility(mode)).toBe(mode)
    }
  })

  it('falls back to keep for junk, matching PCL\u2019s default', () => {
    expect(normalizeVisibility('vanish')).toBe('keep')
    expect(normalizeVisibility(undefined)).toBe('keep')
    expect(normalizeVisibility(5)).toBe('keep')
  })
})

describe('visibilityPlan', () => {
  it('hides immediately and quits once the game exits', () => {
    // We cannot really terminate the launcher here without killing the game
    // (Chromium's job object), so "close" is hide-now / quit-at-game-exit.
    const plan = visibilityPlan('close')
    expect(plan.afterStart).toEqual({ action: 'hide', keepGame: true })
    expect(plan.afterExit).toEqual({ action: 'close', keepGame: false })
  })

  it('hides and then closes when the game exits', () => {
    const plan = visibilityPlan('hide-exit-close')
    expect(plan.afterStart.action).toBe('hide')
    expect(plan.afterStart.keepGame).toBe(false)
    expect(plan.afterExit.action).toBe('close')
    expect(plan.afterExit.keepGame).toBe(false)
  })

  it('hides and comes back when the game exits', () => {
    const plan = visibilityPlan('hide-exit-reopen')
    expect(plan.afterStart.action).toBe('hide')
    expect(plan.afterExit.action).toBe('show')
  })

  it('minimizes and leaves the window alone afterwards', () => {
    const plan = visibilityPlan('minimize')
    expect(plan.afterStart.action).toBe('minimize')
    expect(plan.afterExit.action).toBe('none')
  })

  it('does nothing in the default keep mode', () => {
    const plan = visibilityPlan('keep')
    expect(plan.afterStart.action).toBe('none')
    expect(plan.afterExit.action).toBe('none')
    // Junk input behaves like keep rather than throwing.
    expect(visibilityPlan('nonsense' as unknown as 'keep').afterStart.action).toBe('none')
  })
})

describe('describeVisibility', () => {
  it('renders the PCL labels for the settings card and log', () => {
    expect(describeVisibility('close')).toBe('游戏启动后立即关闭')
    expect(describeVisibility('hide-exit-reopen')).toBe('游戏启动后隐藏，游戏退出后重新打开')
    expect(describeVisibility('keep')).toBe('游戏启动后仍保持不变')
  })
})
