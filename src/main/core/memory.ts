import { readdir } from 'node:fs/promises'
import { join } from 'node:path'
import { totalmem, freemem } from 'node:os'

/**
 * Heap sizing rules shared by the settings page, the version settings page and
 * the launcher itself.
 *
 * The automatic sizing is a port of PCL's `GetRam`: it hands out physical
 * memory in four stages (100% / 70% / 40% / 15% of what is still available),
 * aiming at targets that grow with the number of installed mods. The game must
 * never be given so much memory that Windows starts swapping, so the result is
 * also capped at "available memory minus a 1 GB safety margin".
 */

/** Memory is always a multiple of this (keeps the slider and JSON tidy). */
export const MEMORY_STEP_MB = 512
export const MIN_MEMORY_MB = 512
export const MAX_MEMORY_MB = 65536

/** Files a mod folder can contain; `.jar.disabled` is disabled, not a mod. */
const MOD_EXTENSIONS = new Set(['.jar', '.zip', '.litemod'])

/** Snap to the slider grid and keep the value inside sane bounds. */
export function clampMemoryMB(raw: number): number {
  if (!Number.isFinite(raw)) return 2048
  const stepped = Math.round(raw / MEMORY_STEP_MB) * MEMORY_STEP_MB
  return Math.max(MIN_MEMORY_MB, Math.min(MAX_MEMORY_MB, stepped))
}

/** Count entries that actually load as mods (`.jar.disabled` is excluded). */
export function countModFiles(files: string[]): number {
  let count = 0
  for (const file of files) {
    const lower = file.toLowerCase()
    if (lower.endsWith('.disabled')) continue
    const dot = lower.lastIndexOf('.')
    if (dot < 0) continue
    if (MOD_EXTENSIONS.has(lower.slice(dot))) count += 1
  }
  return count
}

/** Number of enabled mods in `<gameDir>/mods` (0 when the folder is missing). */
export async function countMods(gameDir: string): Promise<number> {
  try {
    const entries = await readdir(join(gameDir, 'mods'), { withFileTypes: true })
    return countModFiles(entries.filter((entry) => entry.isFile()).map((entry) => entry.name))
  } catch {
    return 0
  }
}

export interface AutoMemoryInput {
  /** Physical memory not in use right now (MB). */
  availableMB: number
  /** Enabled mods installed for the version. */
  modCount: number
  /** Whether the version can load mods at all (loader installed). */
  modable: boolean
}

/**
 * PCL-compatible automatic heap size in MB.
 *
 * Stage targets for a moddable version are
 * `min 0.5 + mods/150`, `T1 1.5 + mods/90`, `T2 2.7 + mods/50`, `T3 4.5 +
 * mods/25` (GB); a plain vanilla version uses the fixed 0.5 / 1.5 / 2.5 / 4 GB
 * targets instead.
 */
export function autoMemoryMB({ availableMB, modCount, modable }: AutoMemoryInput): number {
  const mods = Math.max(0, Math.floor(modCount))
  const minimum = modable ? 0.5 + mods / 150 : 0.5
  const target1 = modable ? 1.5 + mods / 90 : 1.5
  const target2 = modable ? 2.7 + mods / 50 : 2.5
  const target3 = modable ? 4.5 + mods / 25 : 4

  let available = Math.max(0, availableMB) / 1024
  let give = 0

  // Stage 1: everything up to T1, 100% of what is free.
  give += Math.min(available, target1)
  available -= target1
  if (available >= 0.1) {
    const delta = target2 - target1
    give += Math.min(available * 0.7, delta)
    available -= delta / 0.7
  }
  if (available >= 0.1) {
    const delta = target3 - target2
    give += Math.min(available * 0.4, delta)
    available -= delta / 0.4
  }
  if (available >= 0.1) {
    give += Math.min(available * 0.15, target3)
  }

  let megabytes = Math.max(give, minimum) * 1024
  // Never eat the last gigabyte of RAM: Windows itself and the launcher need it.
  const headroomMB = Math.max(MIN_MEMORY_MB, availableMB - 1024)
  megabytes = Math.min(megabytes, headroomMB)
  return clampMemoryMB(megabytes)
}

/** Snapshot of the machine's memory in MB (available == free physical). */
export function systemMemoryMB(): { totalMB: number; availableMB: number; usedMB: number } {
  const totalMB = Math.round(totalmem() / 1024 ** 2)
  const availableMB = Math.round(freemem() / 1024 ** 2)
  return { totalMB, availableMB, usedMB: Math.max(0, totalMB - availableMB) }
}

export interface MemorySegments {
  /** Percent of total memory in use by the system and other apps. */
  usedPct: number
  /** Percent of total memory the game would be handed. */
  gamePct: number
  /** Percent still free afterwards. */
  freePct: number
  /** The game can never claim more than what is currently available. */
  gameMB: number
}

/**
 * Widths for the PCL-style bar: used | game | free.
 *
 * The game slice is clamped to the available memory so the three segments
 * always add up to 100% and never overflow the bar.
 */
export function memorySegments(totalMB: number, usedMB: number, gameMB: number): MemorySegments {
  const total = Math.max(1, totalMB)
  const used = Math.max(0, Math.min(total, usedMB))
  const available = Math.max(0, total - used)
  const game = Math.max(0, Math.min(available, gameMB))
  const free = Math.max(0, available - game)
  return {
    usedPct: (used / total) * 100,
    gamePct: (game / total) * 100,
    freePct: (free / total) * 100,
    gameMB: game
  }
}

/** `9216` → `9.0 GB`; `6000` → `5.9 GB` (one decimal, like PCL). */
export function formatGB(mb: number): string {
  const gb = Math.max(0, mb) / 1024
  const rounded = Math.round(gb * 10) / 10
  return `${rounded.toFixed(1)} GB`
}

/** `9216` → `9 GB`, used for slider captions. */
export function formatGBShort(mb: number): string {
  const gb = Math.round((mb / 1024) * 10) / 10
  return `${Number.isInteger(gb) ? gb.toFixed(0) : gb.toFixed(1)} GB`
}
