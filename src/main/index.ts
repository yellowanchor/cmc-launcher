import { app, BrowserWindow, shell } from 'electron'
import { join } from 'node:path'
import { registerIpc, setMainWindow, stopGame } from './ipc'
import { getPaths } from './paths'
import { log } from './util/log'

// In dev the Chromium profile lives inside the project instead of %APPDATA%:
// keeps dev runs isolated and avoids a stale/corrupt global profile aborting
// startup. Packaged builds keep the default per-app profile.
// Screenshot runs (scripts/smoke/ui-shot.mjs) get their own profile so they never
// collide with the single-instance lock of a launcher window the developer has open.
if (!app.isPackaged) {
  const profileDir = process.env['CMC_SMOKE_SHOT'] ? 'electron-smoke-userdata' : 'electron-userdata'
  app.setPath('userData', join(app.getAppPath(), '.cache', profileDir))
}

const gotLock = app.requestSingleInstanceLock()
if (!gotLock) {
  app.quit()
}

// Chromium's sandbox cannot initialize inside some restricted environments
// (CI, sandboxed IDEs, service sessions): startup then dies with
// STATUS_BREAKPOINT (0x80000003) before any JS runs. Dev runs therefore disable
// it unconditionally — the renderer only loads our own local bundle — while a
// packaged build keeps the sandbox unless CMC_NO_SANDBOX=1 is set explicitly.
if (!app.isPackaged || process.env['CMC_NO_SANDBOX'] === '1') {
  app.commandLine.appendSwitch('no-sandbox')
  app.commandLine.appendSwitch('disable-gpu-sandbox')
}

let window: BrowserWindow | null = null

function createWindow(): void {
  window = new BrowserWindow({
    width: 1180,
    height: 780,
    minWidth: 940,
    minHeight: 620,
    show: false,
    backgroundColor: '#0b0f14',
    title: 'CMC 启动器',
    autoHideMenuBar: true,
    webPreferences: {
      preload: join(__dirname, '../preload/index.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: false
    }
  })

  window.once('ready-to-show', () => window?.show())

  window.webContents.setWindowOpenHandler(({ url }) => {
    void shell.openExternal(url)
    return { action: 'deny' }
  })

  const devUrl = process.env['ELECTRON_RENDERER_URL']
  if (devUrl) {
    void window.loadURL(devUrl)
  } else {
    void window.loadFile(join(__dirname, '../renderer/index.html'))
  }

  setMainWindow(window)

  // Dev-only visual smoke hook: `CMC_SMOKE_SHOT=<png>` captures the window and quits.
  // `CMC_SMOKE_JS` may hold a snippet (e.g. click a tab) that runs right before the
  // capture, so screenshots can cover views that are not the default tab.
  const shot = process.env['CMC_SMOKE_SHOT']
  if (shot) {
    const script = process.env['CMC_SMOKE_JS']
    const win = window
    win.webContents.once('did-finish-load', () => {
      setTimeout(() => {
        void (script
          ? win.webContents.executeJavaScript(script).catch((error: unknown) => {
              log('stderr', `smoke script failed: ${String(error)}`)
            })
          : Promise.resolve()
        )
          // Give React a beat to re-render after the script clicked something.
          .then(() => new Promise((resolve) => setTimeout(resolve, Number(process.env['CMC_SMOKE_WAIT'] ?? 700))))
          .then(() =>
            win.webContents.capturePage().then(async (image) => {
              const { writeFile } = await import('node:fs/promises')
              await writeFile(shot, image.toPNG())
              log('system', `smoke screenshot written to ${shot}`)
            })
          )
          .finally(() => app.quit())
      }, 2500)
    })
  }
}

app.whenReady().then(() => {
  const paths = getPaths()
  log('system', `CMC 启动器就绪，数据目录: ${paths.root}`)
  registerIpc()
  createWindow()

  app.on('activate', () => {
    if (BrowserWindow.getAllWindows().length === 0) createWindow()
  })
})

app.on('second-instance', () => {
  if (window) {
    if (window.isMinimized()) window.restore()
    window.focus()
  }
})

app.on('window-all-closed', () => {
  stopGame()
  if (process.platform !== 'darwin') app.quit()
})

app.on('before-quit', () => stopGame())
