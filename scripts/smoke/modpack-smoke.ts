/**
 * Inspect real packs from E:\quark through the new bsdtar-based inspector.
 * Run with: pnpm exec vite build --config scripts/smoke/vite.modpack.config.ts ...
 * Simpler: this file is bundled by `vite build --ssr` similar to ai-smoke.
 */
import { inspectPack, installModpack } from '../../src/main/core/modpack'
import { getPaths } from '../../src/main/paths'

const targets = process.argv.slice(2)

async function main(): Promise<void> {
  console.log('dataDir', getPaths().dataDir)
  for (const target of targets) {
    const started = Date.now()
    try {
      const descriptor = await inspectPack(target)
      console.log(
        `OK   ${target}\n     format=${descriptor.format} layout=${descriptor.layout} name="${descriptor.name}" mc=${descriptor.mcVersion ?? '?'} loader=${descriptor.loader ? descriptor.loader.type + ' ' + descriptor.loader.version : 'none'} shipped=${descriptor.shippedVersion ?? '-'} files=${descriptor.files.length} cf=${descriptor.curseForge?.files.length ?? 0} overrides=[${descriptor.overrideDirs.join(', ')}] (${Date.now() - started}ms)`
      )
      for (const warning of descriptor.warnings) console.log('     ! ' + warning)
    } catch (error) {
      console.log(`FAIL ${target}\n     ${String(error)} (${Date.now() - started}ms)`)
    }
  }
}

async function install(target: string): Promise<void> {
  const dest = target.replace(/\.(zip|mrpack|7z)$/i, '') + '-installed'
  const result = await installModpack({ path: target, destDir: dest })
  console.log('INSTALLED ' + target + ' -> ' + result.versionId + ' @ ' + result.destDir + ' (files=' + result.installedFiles + ')')
}

const installTarget = process.argv.find((arg) => arg.startsWith('--install='))?.slice('--install='.length)
const run = installTarget ? install(installTarget) : main()
void run.catch((error: unknown) => {
  console.error('smoke failed:', error)
  process.exitCode = 1
})
