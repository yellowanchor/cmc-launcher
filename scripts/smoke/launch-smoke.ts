/**
 * End-to-end P1 smoke test, run under plain Node (no Electron required):
 *   install vanilla → resolve Java → build the command line → boot the game.
 *
 * Build: pnpm exec vite build --config scripts/smoke/vite.smoke.config.ts
 * Run:   node .cache/smoke/launch-smoke.js
 *
 * Env:
 *   CMC_DATA_DIR      launcher root / .minecraft parent (default: current directory)
 *   CMC_SMOKE_VERSION version id (default 1.21.4)
 *   CMC_SMOKE_USER    offline player name (default SmokeBot)
 *   CMC_SMOKE_RUN_MS  how long to keep the game alive (default 150000)
 *   CMC_SMOKE_REPORT  report path (default .cache/smoke/report.json)
 *   CMC_SMOKE_PRIORITY  high | normal | low — Windows priority class for the game
 *   CMC_SMOKE_WINDOW    default | fullscreen | launcher | maximized | custom:1024x600
 */
import { join } from 'node:path'
import { writeFileSync } from 'node:fs'
import type { GcMode, ProcessPriority } from '@shared/types'
import { writeJson } from '../../src/main/util/fsx'

process.env['CMC_DATA_DIR'] = process.env['CMC_DATA_DIR'] ?? process.cwd()

const VERSION = process.env['CMC_SMOKE_VERSION'] ?? '1.21.4'
const USERNAME = process.env['CMC_SMOKE_USER'] ?? 'SmokeBot'
const RUN_MS = Number(process.env['CMC_SMOKE_RUN_MS'] ?? 150000)
const REPORT = process.env['CMC_SMOKE_REPORT'] ?? join(process.cwd(), '.cache', 'smoke', 'report.json')
/** Optional custom version name, the same one the download page asks for. */
const NAME = process.env['CMC_SMOKE_NAME'] ?? ''

interface Line {
  stream: string
  text: string
}

const lines: Line[] = []
const markers = [
  'Setting user',
  'Backend library',
  'LWJGL Version',
  'OpenAL initialized',
  'Sound engine started',
  'Created:',
  'Stopping!',
  'Exception',
  'Error',
  'Caused by'
]

function record(stream: string, text: string): void {
  lines.push({ stream, text })
  const tail = text.length > 300 ? `${text.slice(0, 300)}…` : text
  console.log(`[${stream}] ${tail}`)
}

async function main(): Promise<void> {
  const { getPaths } = await import('../../src/main/paths')
  const { installVanilla } = await import('../../src/main/core/install')
  const { resolveVersion } = await import('../../src/main/core/version')
  const { ensureJava, scanJava } = await import('../../src/main/core/java')
  const { buildLaunchPlan, spawnGame } = await import('../../src/main/core/launch')
  const { ensureNativesExtracted } = await import('../../src/main/core/install')
  const { currentContext } = await import('../../src/main/core/rules')
  const { offlineAccount } = await import('../../src/main/auth/offline')
  const { resolveWindowSize } = await import('../../src/main/core/windowSize')

  if (process.env['CMC_SMOKE_MODE'] === 'java') {
    const paths = getPaths()
    console.log(`dataRoot=${paths.root}`)
    console.log(`jdkDir=${paths.jdkDir}`)
    const found = await scanJava(true)
    console.log(`runtimes=${found.length}`)
    for (const c of found) console.log(`- ${c.path} major=${c.major} version=${c.version} source=${c.source}`)
    return
  }

  if (process.env['CMC_SMOKE_MODE'] === 'gc') {
    // Verify every GC preset is actually accepted by the installed JVMs: a single
    // rejected -XX flag aborts the JVM before Minecraft can draw a window.
    const { gcArgs } = await import('../../src/main/core/gc')
    const { runCapture } = await import('../../src/main/util/proc')
    const found = await scanJava(true)
    const modes = ['auto-zgc', 'generational-zgc', 'g1gc', 'tuned-g1gc'] as const
    const wanted = process.env['CMC_SMOKE_GC_JAVA']?.split(',').map((v) => Number(v)) ?? [8, 17, 21, 25]
    for (const candidate of found) {
      if (!wanted.includes(candidate.major)) continue
      for (const mode of modes) {
        const args = [...gcArgs(mode, candidate.major), '-version']
        const result = await runCapture(candidate.path, args, { timeoutMs: 20000 })
        const ok = result.code === 0
        const detail = ok ? '' : ` ${result.text.split('\n').slice(0, 3).join(' | ')}`
        console.log(`GC-PROBE java=${candidate.major} mode=${mode} code=${result.code} ${ok ? 'OK' : 'FAIL'}${detail}`)
        if (ok) console.log(`   args=${args.slice(0, -1).join(' ')}`)
      }
    }
    return
  }

  const started = Date.now()
  const report: Record<string, unknown> = { version: VERSION, username: USERNAME }

  try {
    // `CMC_SMOKE_LOADER=fabric:0.19.3` installs a loader on top of VERSION and
    // launches the merged version instead — the P2-b end-to-end check.
    const loaderSpec = process.env['CMC_SMOKE_LOADER'] ?? ''
    const [loaderType, loaderVersion] = loaderSpec.split(':')
    let targetVersion = VERSION
    let install: unknown
    if (loaderType && loaderVersion) {
      const { installLoader } = await import('../../src/main/core/install')
      install = await installLoader({
        mcVersion: VERSION,
        type: loaderType as 'fabric' | 'quilt' | 'forge' | 'neoforge',
        version: loaderVersion,
        ...(NAME ? { name: NAME } : {}),
        onProgress: (p) => {
          if (p.done === p.total || p.done % 50 === 0) {
            console.log(`progress ${p.phase} ${p.done}/${p.total} ${p.current}`)
          }
        }
      })
      targetVersion = (install as { versionId: string }).versionId
      console.log(`REPORT-INSTALL-LOADER ${loaderSpec} -> ${targetVersion}`)
    } else {
      install = await installVanilla(NAME ? NAME : VERSION, {
        ...(NAME ? { aliasOf: VERSION, mcVersion: VERSION, loader: null } : {}),
        onProgress: (p) => {
          if (p.done === p.total || p.done % 50 === 0) {
            console.log(`progress ${p.phase} ${p.done}/${p.total} ${p.current}`)
          }
        }
      })
    }
    report.install = install
    report.version = targetVersion
    console.log(`REPORT-INSTALL ${JSON.stringify(install)}`)

    const json = await resolveVersion(targetVersion, 'official-first')
    const requiredMajor = json.javaVersion?.majorVersion ?? 8
    report.requiredJavaMajor = requiredMajor

    const javaPath = await ensureJava(requiredMajor, (p) =>
      console.log(`java ${p.phase} ${p.received ?? ''}`)
    )
    report.javaPath = javaPath
    console.log(`REPORT-JAVA ${javaPath}`)

    const paths = getPaths()
    // Mirror the real launcher: a fresh game folder inside .minecraft, so the
    // smoke run never overwrites the player's own worlds.
    const gameDir = join(paths.minecraftDir, 'smoke-game')
    await ensureNativesExtracted(targetVersion, json)
    // `CMC_SMOKE_WINDOW=default|fullscreen|launcher|custom:1024x600|maximized`
    // exercises the window-size pipeline without opening the launcher UI.
    const rawWindow = process.env['CMC_SMOKE_WINDOW'] ?? 'default'
    const [windowModeRaw, windowDims] = rawWindow.split(':')
    const [dimsW, dimsH] = (windowDims ?? '').split('x').map((v) => Number(v))
    const windowSize = resolveWindowSize({
      mode: windowModeRaw as 'default',
      width: Number.isFinite(dimsW) ? dimsW : 854,
      height: Number.isFinite(dimsH) ? dimsH : 480,
      launcherSize: { width: 1180, height: 712 },
      workArea: { width: 1920, height: 1032 }
    })
    // Same sync the launcher does: options.txt stores `fullscreen:` and that
    // saved value wins over --width/--height on every later start.
    const { applyWindowPreference } = await import('../../src/main/core/optionsTxt')
    const optionsPatch = await applyWindowPreference(gameDir, windowSize)
    console.log(`REPORT-OPTIONS ${optionsPatch}`)
    // `CMC_SMOKE_GC=auto-zgc|generational-zgc|g1gc|tuned-g1gc|custom` mirrors the
    // settings page so a smoke run can prove the preset JVM accepts the flags.
    const { gcArgs, stripGcArgs } = await import('../../src/main/core/gc')
    const gcMode = (process.env['CMC_SMOKE_GC'] ?? 'tuned-g1gc') as GcMode
    const gcPresetArgs = gcArgs(gcMode, requiredMajor)
    console.log(`GC-MODE ${gcMode} -> ${gcPresetArgs.join(' ') || '(none)'}`)
    const plan = buildLaunchPlan({
      instanceId: 'smoke',
      versionId: targetVersion,
      json,
      account: offlineAccount(USERNAME),
      gameDir,
      javaPath,
      javaMajor: requiredMajor,
      memoryMB: 2048,
      gcArgs: gcPresetArgs,
      jvmArgs: gcMode === 'custom' ? [] : stripGcArgs([]),
      ctx: currentContext(),
      windowSize,
      // `CMC_SMOKE_PRIORITY=high|normal|low` lets the smoke run prove that the
      // priority helper really reaches the live game process.
      processPriority: (process.env['CMC_SMOKE_PRIORITY'] as ProcessPriority | undefined) ?? undefined
    })
    report.mainClass = plan.mainClass

    // Debug hook: inject extra JVM flags (e.g. -Dorg.lwjgl.util.Debug=true) just
    // before the main class so we can probe launcher-level problems.
    const extraJvm = (process.env.CMC_SMOKE_JVM_EXTRA ?? '').split(' ').filter(Boolean)
    if (extraJvm.length > 0) {
      const at = plan.args.indexOf(plan.mainClass)
      plan.args.splice(at < 0 ? 0 : at, 0, ...extraJvm)
    }

    report.command = `${plan.javaPath} ${plan.args.join(' ')}`
    if (process.env.CMC_SMOKE_ARGS_FILE) {
      writeFileSync(process.env.CMC_SMOKE_ARGS_FILE, JSON.stringify({ java: plan.javaPath, args: plan.args }, null, 2))
    }

    const exited = new Promise<{ code: number | null; error?: string }>((resolve) => {
      const game = spawnGame(plan, {
        onLog: (stream, text) => record(stream, text),
        onExit: (code, error) => resolve({ code, error: error?.message })
      })
      report.pid = game.child.pid
      setTimeout(() => {
        record('system', 'smoke timeout reached, terminating game')
        game.stop()
      }, RUN_MS)
    })

    const exit = await exited
    report.exit = exit
    report.hitMarkers = markers.filter((m) => lines.some((l) => l.text.includes(m)))
    report.elapsedMs = Date.now() - started
  } catch (error) {
    report.error = error instanceof Error ? `${error.message}\n${error.stack ?? ''}` : String(error)
  }

  await writeJson(REPORT, { ...report, lines: lines.slice(-400) })
  console.log(`REPORT ${JSON.stringify({ ...report, lines: undefined })}`)
}

main()
  .catch((error) => {
    console.error('smoke crashed', error)
    process.exitCode = 1
  })
  .finally(() => {
    // The game process may keep handles open after we are done.
    setTimeout(() => process.exit(process.exitCode ?? 0), 250)
  })

