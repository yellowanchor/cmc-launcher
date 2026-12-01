import { spawnSync } from 'node:child_process'
import { appendFileSync } from 'node:fs'
import { dirname, join as joinPath } from 'node:path'

/** Temporary: 0.0.1 packaging diagnostics (enabled with CMC_START_TRACE=1). */
function trace(line: string): void {
  if (process.env['CMC_START_TRACE'] !== '1') return
  try {
    const base = process.env['CMC_TRACE_DIR'] || (app.isReady() ? dirname(app.getPath('exe')) : process.cwd())
    appendFileSync(joinPath(base, 'cmc-start.log'), new Date().toISOString() + '  ' + line + '\n')
  } catch {
    /* ignore */
  }
}
trace('boot argv=' + JSON.stringify(process.argv))

import { app, BrowserWindow, Menu, shell } from 'electron'
import { join } from 'node:path'
import { registerIpc, setMainWindow, stopGame } from './ipc'
import { loadSettings } from './store/settings'
import { applyProxy } from './util/proxy'
import { setDownloadSpeedLimit } from './net/download'
import { setVerifySsl, shouldVerifySsl } from './util/tls'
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

// Chromium's sandbox dies with STATUS_BREAKPOINT (0x80000003) inside restricted
// environments (CI jobs, sandboxed IDEs), so automation opts out explicitly with
// CMC_NO_SANDBOX=1. Normal runs MUST keep the sandbox: `--no-sandbox` also drops
// the process integrity level to Low, and a Low-integrity launcher cannot spawn
// explorer.exe (0xC0000142) or talk to the shell, which made every "open folder"
// button fail with access-denied.
if (process.env['CMC_NO_SANDBOX'] === '1' || process.argv.includes('--no-sandbox')) {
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
    // Fully transparent canvas: the painted panel inside #root carries the colour.
    backgroundColor: '#00000000',
    title: 'CMC 启动器',
    // The default menu (File / Edit / View / Window) shows up whenever Alt is
    // pressed; a launcher never needs it, so drop it entirely.
    autoHideMenuBar: true,
    // Frameless: the system title strip is gone and the renderer draws its own
    // minimise / close buttons inside the header (see App.tsx).
    frame: false,
    // No WS_THICKFRAME: that style is what makes Windows draw its 1px accent
    // border around the window. Windows also resets the border colour on
    // show / focus changes, which is why painting it away with
    // DWMWA_BORDER_COLOR always came back (flash on launch, and a border that
    // stayed visible once a second instance took focus). Without the style
    // there is no border at all, and no native edge resizing either.
    thickFrame: false,
    // The window itself is a transparent canvas with a fixed margin: the renderer
    // paints the rounded panel and its drop shadow inside that margin, which is
    // the only way to get a real shadow without a system frame.
    transparent: true,
    // Always open at the same size; the user resizes by dragging the edges,
    // which ResizeHandles.tsx implements in the renderer.
    //
    // `maximizable: false` drops WS_MAXIMIZEBOX: a launcher should not be dragged
    // into a full screen / snapped state, and the header has no maximise button.
    maximizable: false,
    // Windows must not do the edge hit-testing itself: with WS_THICKFRAME gone
    // the outer pixels become a dead band (Chromium eats the press and nothing
    // resizes). Non-resizable keeps every pointer event in the renderer, where
    // ResizeHandles.tsx drives window:resize:* and the main process moves the
    // frame with setBounds.
    resizable: false,
    fullscreenable: false,
    webPreferences: {
      preload: join(__dirname, '../preload/index.js'),
      contextIsolation: true,
      nodeIntegration: false,
      sandbox: false
    }
  })

  // No DWM border tinting any more: the window has no WS_THICKFRAME (see
  // thickFrame: false above), so Windows never paints the 1px accent outline.
  // That removes both the flash on launch and the border that used to stay
  // visible after a second instance stole focus.

  window.once('ready-to-show', () => {
    window?.show()
    // One-shot spawn health probe. Folder buttons depend on being able to start
    // explorer.exe; when a security product blocks child processes every spawn
    // fails with 0xC0000142 and we need this line in the log to tell it apart
    // from a bad path.
    setTimeout(() => {
      try {
        const cmd = process.env['ComSpec'] ?? 'cmd.exe'
        const groups = spawnSync(cmd, ['/c', 'whoami', '/groups'], { timeout: 8000, windowsHide: true, encoding: 'utf8' })
        const level = String(groups.stdout ?? '')
          .split(/\r?\n/)
          .filter((line) => line.includes('S-1-16-'))
          .map((line) => (line.includes('S-1-16-4096') ? 'low' : line.includes('S-1-16-8192') ? 'medium' : line.includes('S-1-16-12288') ? 'high' : 'other'))
          .join(',')
        log('system', `integrity=${level || 'unknown'} no-sandbox=${String(process.argv.includes('--no-sandbox') || process.env['CMC_NO_SANDBOX'] === '1')}`)
      } catch (error) {
        log('system', `integrity probe failed: ${error instanceof Error ? error.message : String(error)}`)
      }
    }, 2500)
      if (process.env['CMC_TEST_RUNAS'] === '1') {
        const out = join(getPaths().root, '.cache', 'runas-medium.txt')
        const inner = `C:\\Windows\\System32\\whoami.exe /groups > "${out}"`
        const runas = spawnSync('runas.exe', ['/trustlevel:0x20000', `cmd /c ${inner}`], {
          timeout: 15000,
          stdio: 'ignore'
        })
        setTimeout(() => {
          let text = 'no file'
          try {
            text = require('node:fs').readFileSync(out, 'utf8')
          } catch (error) {
            text = 'read failed: ' + (error instanceof Error ? error.message : String(error))
          }
          const level = text
            .split(/\r?\n/)
            .filter((line) => line.includes('S-1-16-'))
            .join(' | ')
          log('system', `runas probe exit=${String(runas.status)} level=${level || text.slice(0, 120)}`)
        }, 5000)
      }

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

trace('app ready scheduled')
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
