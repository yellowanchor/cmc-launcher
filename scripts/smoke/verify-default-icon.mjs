// Verifies that a fresh install picks up the built-in loader icon automatically.
// Runs the launcher headlessly (via CMC_SMOKE_JS), waits for the install to
// finish, then inspects versions/<id>/CMC/instance.json.
import { spawnSync } from 'node:child_process'
import { existsSync, readFileSync, readdirSync } from 'node:fs'
import { join } from 'node:path'

const root = process.cwd()
const versionsDir = join(root, '.minecraft', 'versions')
const target = process.env['CMC_ICON_TARGET'] ?? '1.20.1-Fabric 0.20.1'

const script = `
(() => {
  const setSel = (el, v) => {
    const setter = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value').set
    setter.call(el, v)
    el.dispatchEvent(new Event('change', { bubbles: true }))
  }
  [...document.querySelectorAll('header button')].find((b) => b.textContent.trim() === '下载')?.click()
  setTimeout(() => {
    const v = [...document.querySelectorAll('main button')].find(
      (b) => b.textContent.trim().startsWith('1.20.1') && b.textContent.includes('/')
    )
    v?.click()
    setTimeout(() => {
      const sel = document.querySelector('main select')
      if (sel) setSel(sel, 'fabric')
      setTimeout(() => {
        [...document.querySelectorAll('main button')]
          .find((b) => b.textContent.includes('下载 / 校验文件'))
          ?.click()
      }, 1500)
    }, 2000)
  }, 3000)
})()
`

const electron = join(root, 'node_modules', 'electron', 'dist', 'electron.exe')
const child = spawnSync(electron, ['.', '--no-sandbox'], {
  cwd: root,
  env: {
    ...process.env,
    ELECTRON_RUN_AS_NODE: undefined,
    CMC_NO_SANDBOX: '1',
    CMC_SMOKE_JS: script
  },
  timeout: 240000,
  stdio: 'ignore'
})
console.log('[install-icon] electron exit', child.status)

const metaPath = join(versionsDir, target, 'CMC', 'instance.json')
const dir = join(versionsDir, target, 'CMC')
console.log('[install-icon] exists instance.json:', existsSync(metaPath))
if (existsSync(dir)) console.log('[install-icon] CMC dir:', readdirSync(dir).join(', '))
if (existsSync(metaPath)) {
  const meta = JSON.parse(readFileSync(metaPath, 'utf8'))
  console.log('[install-icon] icon =', meta.icon)
  console.log('[install-icon] icon file exists =', meta.icon ? existsSync(meta.icon) : false)
}
