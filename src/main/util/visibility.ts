import type { LauncherVisibility } from '@shared/types'

/**
 * What the launcher should do to its own window around a game launch, mirroring
 * PCL's `LaunchArgumentVisible` (`ModLaunch.vb:2179-2196` + the reopen branch on
 * game exit).
 *
 * PCL's value mapping: 0 → close right after launch, 2 → hide then close on exit,
 * 3 → hide then re-show on exit, 4 → minimize, 5 (its default) → leave alone.
 * We keep the same five behaviours under readable names.
 */
export type WindowAction = 'close' | 'hide' | 'minimize' | 'show' | 'none'

export interface VisibilityStep {
  action: WindowAction
  /**
   * `true` only for "close right after launch": the launcher must quit while the
   * game keeps running, so the quit path must not kill the child process.
   */
  keepGame: boolean
}

export interface VisibilityPlan {
  afterStart: VisibilityStep
  afterExit: VisibilityStep
}

const NONE: VisibilityStep = { action: 'none', keepGame: false }

export const LAUNCHER_VISIBILITIES: LauncherVisibility[] = [
  'close',
  'hide-exit-close',
  'hide-exit-reopen',
  'minimize',
  'keep'
]

export function normalizeVisibility(raw: unknown): LauncherVisibility {
  return LAUNCHER_VISIBILITIES.includes(raw as LauncherVisibility)
    ? (raw as LauncherVisibility)
    : 'keep'
}

export function visibilityPlan(mode: LauncherVisibility): VisibilityPlan {
  switch (normalizeVisibility(mode)) {
    case 'close':
      // PCL really terminates itself here. An Electron app cannot: Chromium puts
      // its process tree into a kill-on-close job object, so quitting the launcher
      // would take the game down with it (verified: children die on exit even with
      // detached spawns). We therefore hide the window right away — the user sees
      // the same thing — and quit for real once the game has exited.
      return { afterStart: { action: 'hide', keepGame: true }, afterExit: { action: 'close', keepGame: false } }
    case 'hide-exit-close':
      return { afterStart: { action: 'hide', keepGame: false }, afterExit: { action: 'close', keepGame: false } }
    case 'hide-exit-reopen':
      return { afterStart: { action: 'hide', keepGame: false }, afterExit: { action: 'show', keepGame: false } }
    case 'minimize':
      return { afterStart: { action: 'minimize', keepGame: false }, afterExit: NONE }
    default:
      return { afterStart: NONE, afterExit: NONE }
  }
}

/** Chinese label used by the settings card and the log line. */
export function describeVisibility(mode: LauncherVisibility): string {
  switch (normalizeVisibility(mode)) {
    case 'close':
      return '游戏启动后立即关闭'
    case 'hide-exit-close':
      return '游戏启动后隐藏，游戏退出后自动关闭'
    case 'hide-exit-reopen':
      return '游戏启动后隐藏，游戏退出后重新打开'
    case 'minimize':
      return '游戏启动后最小化'
    default:
      return '游戏启动后仍保持不变'
  }
}
