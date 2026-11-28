/** Minimal electron surface used by the main-process modules under test. */
export const app = {
  isPackaged: false,
  getAppPath: (): string => process.env.CMC_APP_ROOT ?? process.cwd(),
  getPath: (name: string): string => (name === 'exe' ? 'C:/cmc/CMC.exe' : 'C:/cmc/userdata'),
  getVersion: (): string => '0.1.0-test'
}

export class BrowserWindow {
  static getAllWindows(): BrowserWindow[] {
    return []
  }
  webContents = { send: (): void => undefined }
  isDestroyed(): boolean {
    return true
  }
}

export const ipcMain = { handle: (): void => undefined }
export const shell = { openPath: async (): Promise<string> => '' }
