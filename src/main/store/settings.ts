import { totalmem } from 'node:os'
import { existsSync } from 'node:fs'
import type { GcMode, ProcessPriority, Settings } from '@shared/types'
import { GC_MODES } from '@shared/gc'
import { getPaths } from '../paths'
import { readJson, writeJson } from '../util/fsx'
import { clampMemoryMB } from '../core/memory'
import {
  DEFAULT_WINDOW_HEIGHT,
  DEFAULT_WINDOW_WIDTH,
  clampWindowSize,
  normalizeWindowMode
} from '../core/windowSize'
import { normalizeVisibility } from '../util/visibility'

const DEFAULT_JVM_ARGS = [
  '-XX:+UseG1GC',
  // NOTE: the G1 new-generation sizing flags are version dependent
  // (`-XX:G1NewSizePercent`, not the nonexistent `G1NewSpaceSizePercent`) and on
  // current JVMs they are experimental, so the launcher ships no -XX tuning at
  // all. A rejected flag aborts the JVM immediately ("Unrecognized VM option"),
  // which the user sees as the game window flashing and closing.
  '-XX:MaxGCPauseMillis=50',
  '-XX:+ParallelRefProcEnabled',
  '-Dfile.encoding=UTF-8',
  '-Dstdout.encoding=UTF-8',
  '-Dstderr.encoding=UTF-8'
]

/**
 * Flags that must never reach the JVM.
 *
 * Older CMC builds saved these into settings.json, so drop them on every read and
 * write: a single bad flag makes the game exit before it can open a window.
 */
const REMOVED_JVM_ARGS = ['-XX:G1NewSpaceSizePercent', '-XX:G1NewSizePercent']

/** Strip flags that are known to abort JVM startup. */
export function sanitizeJvmArgs(args: string[]): string[] {
  return args.filter((arg) => !REMOVED_JVM_ARGS.some((bad) => arg.startsWith(bad)))
}

/** Half of physical memory, clamped to a sane 2–8 GB window. */
export function defaultMemoryMB(): number {
  const totalGB = totalmem() / 1024 ** 3
  const half = Math.round((totalGB / 2) * 1024)
  return Math.max(2048, Math.min(8192, half))
}

/** Suggested JVM flags for a fresh install (G1 + UTF-8 console). */
export function defaultJvmArgs(): string[] {
  return [...DEFAULT_JVM_ARGS]
}

/** Only the three levels PCL exposes; anything else falls back to `normal`. */
/** PCL's default is 4 = 调优 G1GC; anything unknown falls back to it. */
export function normalizeGcMode(raw: unknown): GcMode {
  return GC_MODES.includes(raw as GcMode) ? (raw as GcMode) : 'tuned-g1gc'
}

export function normalizePriority(raw: unknown): ProcessPriority {
  if (raw === 'high' || raw === 'low') return raw
  return 'normal'
}

export function defaultSettings(): Settings {
  return {
    memoryMode: 'auto',
    memoryMB: defaultMemoryMB(),
    memoryOptimize: false,
    // PCL's own default is 中 (Normal); see Settings.vb"LaunchArgumentPriority".
    processPriority: 'normal',
    // PCL's default is 5 ("保持不变").
    launcherVisibility: 'keep',
    // PCL's default window size is "默认" = 854×480.
    versionIsolation: true,
    windowMode: 'default',
    windowWidth: DEFAULT_WINDOW_WIDTH,
    windowHeight: DEFAULT_WINDOW_HEIGHT,
    // PCL ships 调优 G1GC by default (Settings.vb "LaunchAdvanceGC", 4).
    gcMode: 'tuned-g1gc',
    javaPath: null,
    jvmArgs: [...DEFAULT_JVM_ARGS],
    download: {
      source: 'official-first',
      versionSource: 'official-first',
      concurrency: 12,
      timeoutMs: 20000,
      speedLimitKb: 0
    },
    verifySsl: true,
    community: { fileNameFormat: 'bracket', modStyle: 'name-first' },
    languageAutoZh: true,
    network: { retries: 2, proxy: '' },
    interface: { animations: true, animSpeed: 1 },
    cloud: { enabled: false, url: '', user: '', remoteDir: 'mcsave' },
    curseForgeKey: '',
    msClientId: '',
    closeToTray: true,
    theme: 'dark',
    backgroundImage: null,
    showLogPanel: false
  }
}

const LEGACY_FILE_NAME_FORMAT: Record<string, Settings['community']['fileNameFormat']> = {
  'name-version': 'name-last',
  'version-name': 'name-first',
  name: 'bracket'
}

export function normalizeFileNameFormat(
  value: unknown
): Settings['community']['fileNameFormat'] {
  const allowed = new Set(['bracket-full', 'bracket', 'name-first', 'name-last', 'original'])
  if (typeof value === 'string') {
    if (allowed.has(value)) return value as Settings['community']['fileNameFormat']
    return LEGACY_FILE_NAME_FORMAT[value] ?? 'bracket'
  }
  return 'bracket'
}

export async function loadSettings(): Promise<Settings> {
  const stored = await readJson<Partial<Settings> | null>(getPaths().settingsFile, null)
  const base = defaultSettings()
  if (!stored) return base
  return {
    ...base,
    ...stored,
    download: { ...base.download, ...(stored.download ?? {}) },
    network: { ...base.network, ...(stored.network ?? {}) },
    // Older builds stored name-version / version-name / name; map them onto the
    // PCL2-style formats so a saved preference keeps working.
    community: {
      ...base.community,
      ...(stored.community ?? {}),
      fileNameFormat: normalizeFileNameFormat(stored.community?.fileNameFormat)
    },
    interface: { ...base.interface, ...(stored.interface ?? {}) },
    // Unknown or older values must not break the memory card.
    memoryMode: stored.memoryMode === 'custom' ? 'custom' : 'auto',
    memoryMB: clampMemoryMB(typeof stored.memoryMB === 'number' ? stored.memoryMB : base.memoryMB),
    memoryOptimize: stored.memoryOptimize === true,
    processPriority: normalizePriority(stored.processPriority),
    versionIsolation: stored.versionIsolation !== false,
    windowMode: normalizeWindowMode(stored.windowMode),
    launcherVisibility: normalizeVisibility(stored.launcherVisibility),
    windowWidth: clampWindowSize(stored.windowWidth, base.windowWidth),
    windowHeight: clampWindowSize(stored.windowHeight, base.windowHeight),
    gcMode: normalizeGcMode(stored.gcMode),
    jvmArgs: sanitizeJvmArgs(Array.isArray(stored.jvmArgs) ? stored.jvmArgs : base.jvmArgs),
    backgroundImage:
      typeof stored.backgroundImage === 'string' && existsSync(stored.backgroundImage)
        ? stored.backgroundImage
        : null,
    showLogPanel: stored.showLogPanel === true
  }
}

export async function saveSettings(next: Settings): Promise<Settings> {
  const merged: Settings = {
    ...defaultSettings(),
    ...next,
    download: { ...defaultSettings().download, ...next.download },
    memoryMode: next.memoryMode === 'custom' ? 'custom' : 'auto',
    memoryMB: clampMemoryMB(next.memoryMB),
    memoryOptimize: next.memoryOptimize === true,
    processPriority: normalizePriority(next.processPriority),
    versionIsolation: next.versionIsolation !== false,
    windowMode: normalizeWindowMode(next.windowMode),
    launcherVisibility: normalizeVisibility(next.launcherVisibility),
    windowWidth: clampWindowSize(next.windowWidth, DEFAULT_WINDOW_WIDTH),
    windowHeight: clampWindowSize(next.windowHeight, DEFAULT_WINDOW_HEIGHT),
    gcMode: normalizeGcMode(next.gcMode),
    jvmArgs: sanitizeJvmArgs(next.jvmArgs ?? defaultJvmArgs()),
    showLogPanel: next.showLogPanel === true
  }
  await writeJson(getPaths().settingsFile, merged)
  return merged
}
