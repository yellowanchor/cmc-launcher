import type { GcMode } from './types'

/**
 * Which collector an {@link GcMode} actually ends up using for a given Java.
 *
 * Pure so the renderer can show the same answer the launcher will use:
 * `G:\mc启动器\CMC\src\main\core\gc.ts` builds the JVM flags from it and the
 * settings card calls it directly.
 */
export type GcEngine = 'g1gc' | 'zgc'

/** ZGC needs Windows 10 1809 (build 17763) or newer, same check PCL does. */
export const ZGC_MIN_WINDOWS_BUILD = 17763

export function pickGcEngine(
  mode: GcMode,
  javaMajor: number,
  windowsBuild?: number | null
): GcEngine | null {
  if (mode === 'custom') return null
  // ZGC landed in Java 15, generational ZGC in Java 21 (default from 23 on).
  let engine: GcEngine =
    (mode === 'auto-zgc' && javaMajor < 15) || (mode === 'generational-zgc' && javaMajor < 21)
      ? 'g1gc'
      : mode === 'g1gc' || mode === 'tuned-g1gc'
        ? 'g1gc'
        : 'zgc'
  // Old Windows builds cannot host ZGC, so fall back instead of failing to start.
  if (engine === 'zgc' && typeof windowsBuild === 'number' && windowsBuild < ZGC_MIN_WINDOWS_BUILD) {
    engine = 'g1gc'
  }
  return engine
}

/** Every preset, in the order PCL lists them. */
export const GC_MODES: GcMode[] = ['auto-zgc', 'generational-zgc', 'g1gc', 'tuned-g1gc', 'custom']

export const GC_MODE_LABELS: Record<GcMode, string> = {  'auto-zgc': '尽量使用 ZGC',
  'generational-zgc': '尽量使用分代 ZGC',
  g1gc: '标准 G1GC',
  'tuned-g1gc': '调优 G1GC',
  custom: '自定义（不添加 GC 参数）'
}

export const GC_MODE_DESCRIPTIONS: Record<GcMode, string> = {
  'auto-zgc': 'Java 21+ 用分代 ZGC，Java 15–20 用非分代 ZGC，14 及以下用 G1GC。',
  'generational-zgc': 'Java 21+ 用分代 ZGC，Java 20 及以下用 G1GC。',
  g1gc: '总是用 G1GC，附带 Mojang 官方参数。',
  'tuned-g1gc': '总是用 G1GC，附带 PCL 调优参数（PCL 默认值）。',
  custom: '启动器不添加任何 GC 参数，只使用你在「附加 JVM 参数」里填的内容。'
}

/** Human readable label for the collector actually chosen. */
export function describeGcEngine(engine: GcEngine | null, javaMajor: number): string {
  if (!engine) return '不添加（自定义）'
  return engine === 'zgc' ? `ZGC${javaMajor >= 21 ? '（分代）' : ''}` : 'G1GC'
}
