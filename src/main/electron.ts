import { createRequire } from 'node:module'

/** Loose structural types: main-process code only needs a few Electron members. */
export interface ElectronAppLike {
  isPackaged: boolean
  getAppPath(): string
  getPath(name: string): string
  getVersion(): string
  quit(): void
  whenReady(): Promise<void>
  requestSingleInstanceLock(): boolean
  on(event: string, listener: (...args: unknown[]) => void): void
}

export interface ElectronWindowLike {
  isDestroyed(): boolean
  webContents: { send(channel: string, ...args: unknown[]): void }
}

export interface ElectronModuleLike {
  app: ElectronAppLike
  BrowserWindow: {
    getAllWindows(): ElectronWindowLike[]
    new (...args: unknown[]): unknown
  }
  ipcMain: { handle(channel: string, listener: (...args: unknown[]) => unknown): void }
  shell: { openPath(path: string): Promise<string> }
  safeStorage?: unknown
  dialog?: unknown
}

/**
 * Electron is resolved lazily (instead of a top-level `import`) so that
 * main-process modules also run under plain Node: CLI smoke runs and vitest.
 * Under plain Node the `electron` package resolves to a string (the executable
 * path), which is detected and treated as "not available".
 */
export function electron(): ElectronModuleLike | null {
  try {
    const req = createRequire(__filename)
    const mod = req('electron') as ElectronModuleLike | string | undefined
    if (!mod || typeof mod === 'string') return null
    if (!mod.app || typeof mod.app.getAppPath !== 'function') return null
    return mod
  } catch {
    return null
  }
}

export function electronApp(): ElectronAppLike | null {
  return electron()?.app ?? null
}
