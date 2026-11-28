/**
 * Dev-only helper: launch the built app with a throwaway Electron profile,
 * wait for the renderer to load, capture a screenshot, then quit.
 *
 * Why a helper script instead of `electron .`:
 *  - GUI-subsystem programs are not awaited by most shells, so we spawn
 *    synchronously from Node and read the exit code here.
 *  - `%APPDATA%\Electron` is unusable in restricted environments; the main
 *    process already redirects userData in dev mode, and `--no-sandbox` avoids
 *    the GPU-sandbox crash on locked-down machines.
 *  - DSH exports ELECTRON_RUN_AS_NODE=1, which would turn Electron into plain
 *    Node, so it must be removed from the child environment.
 *
 * Usage: node scripts/smoke/ui-shot.mjs [out.png]
 *        CMC_SMOKE_JS="<js>" node scripts/smoke/ui-shot.mjs [out.png]   # run JS first
 */
import { spawnSync } from 'node:child_process'
import { mkdirSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..', '..')
const out = resolve(process.argv[2] ?? join(root, '.cache', 'smoke', 'ui.png'))
mkdirSync(dirname(out), { recursive: true })

const electron = join(root, 'node_modules', 'electron', 'dist', 'electron.exe')
const env = { ...process.env }
delete env.ELECTRON_RUN_AS_NODE
env.CMC_NO_SANDBOX = '1'
env.CMC_SMOKE_SHOT = out

const result = spawnSync(electron, ['.', '--no-sandbox'], {
  cwd: root,
  env,
  stdio: 'inherit',
  timeout: 90000
})

console.log(`[ui-shot] exit=${String(result.status)} screenshot=${out}`)
process.exit(result.status ?? 1)
