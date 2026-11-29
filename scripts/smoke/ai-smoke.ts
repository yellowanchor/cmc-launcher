import { writeFileSync } from 'node:fs'
import { mkdir } from 'node:fs/promises'
import { join } from 'node:path'
import { getPaths } from '../../src/main/paths'
import { scanJava } from '../../src/main/core/java'
import { handleGameExit, type GameSessionSnapshot } from '../../src/main/ai/bridge'
import { listReports, readReport } from '../../src/main/ai/reports'
import { loadAiConfig } from '../../src/main/ai/config'
import type { AiEvent } from '@shared/ai'

/**
 * End-to-end smoke for the AI crash pipeline: fabricate a crashed session,
 * run it through handleGameExit, then print the report that landed on disk.
 * Requires CMC/ai/config.json with `enabled` + `autoAnalyze` turned on and an
 * HTTP endpoint reachable at the configured baseUrl.
 */
async function main(): Promise<void> {
  const paths = getPaths()
  const gameDir = paths.gameDir
  const logsDir = join(gameDir, 'logs')
  await mkdir(logsDir, { recursive: true })

  writeFileSync(join(logsDir, 'game-stdout.log'), '[main/INFO]: Loading Minecraft 1.21.4 with Fabric Loader 0.19.3\n')
  writeFileSync(
    join(logsDir, 'game-stderr.log'),
    [
      'Exception in thread "main" java.lang.UnsatisfiedLinkError: no lwjgl in java.library.path',
      '    at java.base/java.lang.ClassLoader.loadLibrary(ClassLoader.java:2429)',
      '    at org.lwjgl.system.Library.loadSystem(Library.java:174)',
      ''
    ].join('\n')
  )
  writeFileSync(join(logsDir, 'latest.log'), '[14:20:01] [main/INFO]: Loading Minecraft 1.21.4\n[14:20:02] [main/ERROR]: Failed to load lwjgl\n')

  const config = await loadAiConfig()
  console.log(`CONFIG enabled=${config.enabled} autoAnalyze=${config.autoAnalyze} provider=${config.provider} baseUrl=${config.http.baseUrl}`)

  const candidates = await scanJava()
  const java = candidates[0] ?? null

  const session: GameSessionSnapshot = {
    versionId: '1.21.4',
    instanceId: '1.21.4',
    gameDir,
    startedAt: Date.now() - 5000,
    java: java ? { path: java.path, version: java.version, vendor: java.vendor, arch: java.arch } : null,
    sawStopping: false,
    stoppedByUser: false,
    tail: ['[main/INFO]: Backend library: LWJGL version 3.3.3', '[main/ERROR]: Failed to extract lwjgl library']
  }

  const events: AiEvent[] = []
  await handleGameExit(session, { code: 1 }, (event) => {
    events.push(event)
    if (event.phase === 'receiving' && event.chunk) return
    console.log(`EVENT ${event.phase}${event.message ? ` ${event.message}` : ''}${event.reportId ? ` ${event.reportId}` : ''}`)
  })

  console.log(`EVENTS phases=${events.map((event) => event.phase).join(',')}`)

  const reports = await listReports()
  console.log(`REPORTS ${reports.length}`)
  if (reports.length === 0) {
    console.log('REPORT-FAILED no report was written')
    return
  }
  const stored = await readReport(reports[0].id)
  console.log(`REPORT id=${reports[0].id} complete=${reports[0].complete} bytes=${reports[0].bytes}`)
  console.log('---REPORT-MARKDOWN-START---')
  console.log(stored?.markdown.slice(0, 1200) ?? '(missing)')
  console.log('---REPORT-MARKDOWN-END---')
}

main()
  .catch((error: unknown) => {
    console.log(`SMOKE-ERROR ${String(error)}`)
    process.exitCode = 1
  })
  .finally(() => {
    setTimeout(() => process.exit(process.exitCode ?? 0), 200)
  })
