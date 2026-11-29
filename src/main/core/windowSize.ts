import type { WindowSizeMode } from '@shared/types'

/**
 * Window geometry handed to the game (PCL's `LaunchArgumentWindowType`).
 *
 * PCL resolves the five modes in `ModLaunch.vb:1517-1538`, substitutes the
 * result into `${resolution_width}` / `${resolution_height}`, and adds
 * `--fullscreen` for mode 0. The same rules live here so the launcher and the
 * smoke runner share one implementation.
 */
export interface GameWindowSize {
  mode: WindowSizeMode
  /** `true` → the game gets `--fullscreen` instead of explicit width/height. */
  fullscreen: boolean
  width: number
  height: number
}

/** PCL falls back to 854×480 for "默认" and for unknown values. */
export const DEFAULT_WINDOW_WIDTH = 854
export const DEFAULT_WINDOW_HEIGHT = 480
/** PCL clamps custom sizes to `Math.Max(100, value)`. */
export const MIN_WINDOW_SIZE = 100
export const MAX_WINDOW_SIZE = 99999

/** PCL's option list, in its own order. */
export const WINDOW_MODES: WindowSizeMode[] = ['fullscreen', 'default', 'launcher', 'custom', 'maximized']

export function normalizeWindowMode(raw: unknown): WindowSizeMode {
  return WINDOW_MODES.includes(raw as WindowSizeMode) ? (raw as WindowSizeMode) : 'default'
}

export function clampWindowSize(raw: unknown, fallback: number): number {
  const value = typeof raw === 'number' ? raw : Number(raw)
  if (!Number.isFinite(value)) return fallback
  return Math.min(MAX_WINDOW_SIZE, Math.max(MIN_WINDOW_SIZE, Math.round(value)))
}

export interface ResolveWindowSizeInput {
  mode: WindowSizeMode
  /** Custom width (only read for `mode === 'custom'`). */
  width: number
  /** Custom height (only read for `mode === 'custom'`). */
  height: number
  /** Client area of the launcher window, used by `mode === 'launcher'`. */
  launcherSize?: { width: number; height: number }
  /** Primary screen work area, used by `mode === 'maximized'`. */
  workArea?: { width: number; height: number }
}

export function resolveWindowSize(input: ResolveWindowSizeInput): GameWindowSize {
  switch (normalizeWindowMode(input.mode)) {
    case 'fullscreen':
      return { mode: 'fullscreen', fullscreen: true, width: 0, height: 0 }
    case 'custom':
      return {
        mode: 'custom',
        fullscreen: false,
        width: clampWindowSize(input.width, DEFAULT_WINDOW_WIDTH),
        height: clampWindowSize(input.height, DEFAULT_WINDOW_HEIGHT)
      }
    case 'launcher': {
      const width = input.launcherSize?.width ?? 0
      const height = input.launcherSize?.height ?? 0
      // A zero size means "no launcher window" (CLI smoke runs): fall back to
      // the vanilla default instead of asking the game for a 0×0 window.
      if (width < MIN_WINDOW_SIZE || height < MIN_WINDOW_SIZE) {
        return {
          mode: 'launcher',
          fullscreen: false,
          width: DEFAULT_WINDOW_WIDTH,
          height: DEFAULT_WINDOW_HEIGHT
        }
      }
      return {
        mode: 'launcher',
        fullscreen: false,
        width: clampWindowSize(width, DEFAULT_WINDOW_WIDTH),
        height: clampWindowSize(height, DEFAULT_WINDOW_HEIGHT)
      }
    }
    case 'maximized': {
      const width = input.workArea?.width ?? 0
      const height = input.workArea?.height ?? 0
      if (width < MIN_WINDOW_SIZE || height < MIN_WINDOW_SIZE) {
        return {
          mode: 'maximized',
          fullscreen: false,
          width: DEFAULT_WINDOW_WIDTH,
          height: DEFAULT_WINDOW_HEIGHT
        }
      }
      return { mode: 'maximized', fullscreen: false, width, height }
    }
    default:
      return {
        mode: 'default',
        fullscreen: false,
        width: DEFAULT_WINDOW_WIDTH,
        height: DEFAULT_WINDOW_HEIGHT
      }
  }
}

/** Game arguments for a resolved size (`--fullscreen` or `--width/--height`). */
export function windowArgs(size: GameWindowSize): string[] {
  if (size.fullscreen) return ['--fullscreen']
  return ['--width', String(size.width), '--height', String(size.height)]
}

/** One-line description used in the launcher log and in the settings card. */
export function describeWindowSize(size: GameWindowSize): string {
  if (size.fullscreen) return '全屏'
  return `${size.width} × ${size.height}`
}
