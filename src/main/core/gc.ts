import os from 'node:os'
import type { GcMode } from '@shared/types'
import { pickGcEngine } from '@shared/gc'

/**
 * JVM garbage-collector arguments, mirroring PCL's 「内存管理」
 * (`ModLaunch.vb` `#Region "内存管理"`, upstream `LaunchAdvanceGC` 0..4).
 *
 * Two things learned from PCL: every preset first unlocks experimental options
 * (`-XX:G1NewSizePercent` is experimental on newer JDKs and aborts the VM
 * otherwise), and any pre-existing GC flags in the user's JVM arguments are
 * dropped so the preset really wins.
 */

/** Matches the GC flags PCL strips before adding its own. */
const GC_ARG = /^-XX:[+-]?(Use\w+GC|ZGenerational|UseCompactObjectHeaders|G1\w+Percent|G1\w+Size|(Max|Min)(GCPauseMillis|HeapFreeRatio))/

/** Drop GC related flags so a preset can take over (PCL does the same). */
export function stripGcArgs(args: string[]): string[] {
  return args.filter((arg) => !GC_ARG.test(arg))
}

/** Windows build number, or null on other platforms / unparsable versions. */
export function windowsBuildNumber(): number | null {
  if (process.platform !== 'win32') return null
  const parts = os.release().split('.')
  const build = Number(parts[2])
  return Number.isFinite(build) ? build : null
}

/**
 * Build the GC arguments for one launch. Returns an empty array for the
 * `custom` mode, where the user's own JVM arguments are left untouched.
 */
export function gcArgs(
  mode: GcMode,
  javaMajor: number,
  windowsBuild: number | null = windowsBuildNumber()
): string[] {
  const engine = pickGcEngine(mode, javaMajor, windowsBuild)
  if (!engine) return []

  const args: string[] = ['-XX:+UnlockExperimentalVMOptions']
  // JDK 24+ ships compact object headers; PCL turns them on for every preset.
  if (javaMajor >= 24) args.push('-XX:+UseCompactObjectHeaders')

  if (engine === 'zgc') {
    args.push('-XX:+UseZGC')
    // Generational ZGC is opt-in on 21–22 and the default from 23 on.
    if (javaMajor === 21 || javaMajor === 22) args.push('-XX:+ZGenerational')
    return args
  }

  args.push('-XX:+UseG1GC', '-XX:G1NewSizePercent=20', '-XX:G1ReservePercent=20', '-XX:G1HeapRegionSize=32M', '-XX:MaxGCPauseMillis=50')
  if (mode === 'tuned-g1gc') {
    args.push('-XX:+PerfDisableSharedMem')
    if (javaMajor <= 7) args.push('-XX:MaxPermSize=512m')
    if (javaMajor === 8) args.push('-XX:+ParallelRefProcEnabled')
    if (javaMajor >= 12) args.push('-XX:MinHeapFreeRatio=25', '-XX:MaxHeapFreeRatio=40')
  } else if (javaMajor <= 7) {
    args.push('-XX:MaxPermSize=512m')
  }
  return args
}
