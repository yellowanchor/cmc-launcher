import { app, BrowserWindow, Menu, shell } from 'electron'
import { join } from 'node:path'
import { registerIpc, setMainWindow, stopGame } from './ipc'
import { loadSettings } from './store/settings'
import { applyProxy } from './util/proxy'
import { setDownloadSpeedLimit } from './net/download'
import { setVerifySsl, shouldVerifySsl } from './util/tls'
import { getPaths } from './paths'
import { log } from './util/log'
import { tintWindowsBorder } from './util/windowChrome'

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

/** Alt would otherwise pop the default application menu; a launcher has none. */
Menu.setApplicationMenu(null)

function createWindow(): void {
  window = new BrowserWindow({
    width: 1180,
    height: 780,
    minWidth: 940,
    minHeight: 620,
    show: false,
    backgroundColor: '#0b0f14',
    title: 'CMC 启动器',
    // The default menu (File / Edit / View / Window) shows up whenever Alt is
    // pressed; a launcher never needs it, so drop it entirely.
    autoHideMenuBar: true,
    // Frameless: the system title strip is gone and the renderer draws its own
    // minimise / close buttons inside the header (see App.tsx).
    frame: false,
    // Always open at the same size, but the user may still drag the edges: keep
    // WS_THICKFRAME (Electron's default) so the native resize border is present.
    // Windows tints that border with the accent colour, so the 1px line is
    // repainted to the background colour right after creation (windowChrome.ts).
    //
    // `maximizable: false` drops WS_MAXIMIZEBOX: a launcher should not be dragged
    // into a full screen / snapped state, and the header has no maximise button.
    maximizable: false,
    fullscreenable: false,
    webPreferences: {
      preload: join(__dirname, '../preload/index.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: false
    }
  })

  // Repaint the DWM resize border so the light 1px outline Windows puts around
  // frameless/thick-framed windows disappears (best effort, async). It has to
  // run *after* the window is shown — Windows recreates the frame on show and
  // silently drops an attribute set while the window is still hidden.
  window.once('ready-to-show', () => {
    window?.show()
    if (window) tintWindowsBorder(window)
  })
  window.on('restore', () => {
    if (window) tintWindowsBorder(window)
  })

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

  // Dev-only automation hook:
  //   `CMC_SMOKE_JS`   JavaScript to run in the page once it loads (e.g. click a tab)
  //   `CMC_SMOKE_SHOT` capture the window to that PNG path afterwards and quit
  // Without `CMC_SMOKE_SHOT` the snippet still runs but the launcher keeps running,
  // which is how visibility/launch behaviour is exercised from a script.
  const shot = process.env['CMC_SMOKE_SHOT']
  const script = process.env['CMC_SMOKE_JS']
  if (shot || script) {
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
          .then(async () => {
            if (!shot) return
            const image = await win.webContents.capturePage()
            const { writeFile } = await import('node:fs/promises')
            await writeFile(shot, image.toPNG())
            log('system', `smoke screenshot written to ${shot}`)
          })
          .finally(() => {
            if (shot) app.quit()
          })
      }, 2500)
    })
  }
}

app.whenReady().then(() => {
  const paths = getPaths()
  log('system', `CMC 启动器就绪，数据目录: ${paths.root}`)
  registerIpc()
  // 设置 → 下载 → 验证 SSL：off accepts self-signed certs (corporate proxies).
  app.on('certificate-error', (event, _wc, _url, _error, _cert, callback) => {
    if (shouldVerifySsl()) return
    event.preventDefault()
    callback(true)
  })

  void loadSettings()
    .then((settings) => {
      setDownloadSpeedLimit(settings.download?.speedLimitKb ?? 0)
      setVerifySsl(settings.verifySsl !== false)
      return applyProxy(settings.network?.proxy ?? '')
    })
    .catch(() => undefined)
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
