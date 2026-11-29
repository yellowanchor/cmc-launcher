import { spawn } from 'node:child_process'
import { closeSync, openSync, readFileSync } from 'node:fs'
import { readdir, writeFile } from 'node:fs/promises'
import { join } from 'node:path'
import type { LoaderType, Progress } from '@shared/types'
import { downloadMany } from '../net/download'
import { getPaths } from '../paths'
import { ensureDir, exists, readJson, writeJson } from '../util/fsx'
import { log } from '../util/log'

/**
 * Forge / NeoForge "installer jar" support.
 *
 * Unlike Fabric and Quilt (which publish a ready-made version JSON), Forge and
 * NeoForge have no metadata endpoint at all: the only supported way to produce
 * a launchable `versions/<id>/<id>.json` is to run their official installer. So
 * we download `forge-<mc>-<build>-installer.jar` (or
 * `neoforge-<build>-installer.jar`), run it with `--installClient <dir>` and
 * let it populate `versions/` and `libraries/` exactly like the vanilla
 * launcher would.
 *
 * Two quirks learned the hard way:
 *  - The installer refuses to run without a `launcher_profiles.json` in the
 *    target directory ("There is no Minecraft launcher profile in ..."), so we
 *    write a minimal one first.
 *  - It prints progress to stdout and takes minutes on a cold cache, so we
 *    redirect stdout/stderr to a log file and tail it (Electron's sandbox
 *    forbids pipe stdio — see `spawnGame`).
 */

const INSTALLER_TIMEOUT_MS = 20 * 60 * 1000
const TAIL_POLL_MS = 400

/** Minimal launcher profile the Forge installer accepts. */
const LAUNCHER_PROFILES = { profiles: {}, settings: {}, version: 3 }

export interface InstallerRequest {
  mcVersion: string
  type: Extract<LoaderType, 'forge' | 'neoforge'>
  version: string
  javaPath: string
  onProgress?: (progress: Progress) => void
  onLog?: (line: string) => void
  signal?: AbortSignal
}

/** File name + candidate download URLs for one installer jar. */
export function installerSource(
  type: 'forge' | 'neoforge',
  mcVersion: string,
  version: string
): { file: string; urls: string[] } {
  if (type === 'forge') {
    const full = `${mcVersion}-${version}`
    const file = `forge-${full}-installer.jar`
    return {
      file,
      urls: [
        `https://bmclapi2.bangbang93.com/maven/net/minecraftforge/forge/${full}/${file}`,
        `https://maven.minecraftforge.net/net/minecraftforge/forge/${full}/${file}`
      ]
    }
  }
  const file = `neoforge-${version}-installer.jar`
  return {
    file,
    urls: [
      `https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/${version}/${file}`,
      `https://maven.neoforged.net/releases/net/neoforged/neoforge/${version}/${file}`
    ]
  }
}

/**
 * The installer aborts immediately when the target directory has no launcher
 * profile. Because CMC is a portable launcher it never writes one, so we
 * create a stub (never overwriting an existing file).
 */
export async function ensureLauncherProfiles(): Promise<void> {
  const file = join(getPaths().gameDir, 'launcher_profiles.json')
  if (await exists(file)) return
  await writeJson(file, LAUNCHER_PROFILES)
  log('install', 'created launcher_profiles.json for the Forge installer')
}

/** Download the installer jar into the launcher temp directory. */
async function downloadInstaller(req: InstallerRequest): Promise<string> {
  const { file, urls } = installerSource(req.type, req.mcVersion, req.version)
  const dir = join(getPaths().dataDir, 'tmp', 'installers')
  await ensureDir(dir)
  const dest = join(dir, file)
  if (await exists(dest)) return dest

  log('install', `downloading ${file}`)
  const { failed } = await downloadMany(
    [{ urls, dest, label: file }],
    {
      concurrency: 1,
      signal: req.signal,
      onProgress: (done, total, bytesDone, bytesTotal, label) => {
        req.onProgress?.({
          phase: 'installer',
          done,
          total,
          bytesDone,
          bytesTotal,
          current: label
        })
      }
    }
  )
  if (failed.length > 0) {
    throw new Error(`安装器下载失败：${failed[0].error.message}`)
  }
  return dest
}

/** Stream new lines of a growing log file until `stop()` is called. */
function tailLog(
  file: string,
  onLine: (line: string) => void
): { stop: () => void } {
  let offset = 0
  let stopped = false
  const timer = setInterval(() => {
    if (stopped) return
    try {
      const text = readFileSync(file, 'utf8')
      if (text.length <= offset) return
      const chunk = text.slice(offset)
      offset = text.length
      for (const line of chunk.split(/\r?\n/)) {
        if (line.trim()) onLine(line)
      }
    } catch {
      // The file may not exist yet on the first ticks.
    }
  }, TAIL_POLL_MS)
  timer.unref?.()
  return {
    stop: () => {
      stopped = true
      clearInterval(timer)
    }
  }
}

/**
 * Run the installer jar against the shared `.minecraft` directory.
 * Resolves once the process exits with code 0.
 */
export async function runInstaller(req: InstallerRequest): Promise<void> {
  const jar = await downloadInstaller(req)
  await ensureLauncherProfiles()

  const gameDir = getPaths().gameDir
  await ensureDir(gameDir)
  const logPath = join(
    getPaths().logsDir,
    `installer-${req.type}-${req.mcVersion}-${req.version}.log`
  )

  req.onProgress?.({
    phase: 'installer',
    done: 1,
    total: 3,
    bytesDone: 0,
    bytesTotal: 0,
    current: `${req.type === 'forge' ? 'Forge' : 'NeoForge'} ${req.version}`
  })

  // NeoForge's installer downloads from `maven.neoforged.net`, which is not
  // reachable from every network (connect timeout). The installer lists every
  // library it wants in its own log, so the fallback is: run it with
  // `--offline` (fails fast, no network waits), read what is missing, fetch
  // those jars from the BMCLAPI mirror, then run it again. Forge's installer
  // uses CreeperHost, which works here, so it starts with a normal online run.
  const MAX_ROUNDS = 4
  const startOffline = req.type === 'neoforge'
  let code: number | null = null
  for (let round = 0; round < MAX_ROUNDS; round++) {
    const offline = startOffline || round > 0
    const attemptLog = round === 0 ? logPath : `${logPath}.r${round}`
    code = await runInstallerProcess({
      javaPath: req.javaPath,
      jar,
      gameDir,
      args: [...(offline ? ['--offline'] : [])],
      logPath: attemptLog,
      onLog: req.onLog,
      signal: req.signal
    })
    if (code === 0) break
    req.signal?.throwIfAborted()

    const missing = await parseMissingLibraries(attemptLog)
    if (missing.length === 0) {
      // A failed online run does not enumerate missing files; an offline run
      // does. Give the installer one more round in offline mode to find out.
      if (!offline && round + 1 < MAX_ROUNDS) continue
      break
    }
    log('install', `installer round ${round + 1}: seeding ${missing.length} libraries from the mirror`)
    req.onProgress?.({
      phase: 'installer',
      done: 1,
      total: 3,
      bytesDone: 0,
      bytesTotal: 0,
      current: `补齐支持库 ${round + 1}/${MAX_ROUNDS - 1}`
    })
    const failed = await seedLibraries(missing)
    if (failed > 0) {
      log('install', `installer still missing ${failed} libraries after seeding`)
    }
  }

  if (code !== 0) {
    // Turn the installer's common stack traces into something actionable.
    let failureLog = ''
    try {
      failureLog = readFileSync(logPath, 'utf8')
    } catch {
      /* the log may not exist yet */
    }
    const hint = /AccessDeniedException|PermissionDenied/i.test(failureLog)
      ? '安装器无法写入临时目录（权限被拒绝），请确认 CMC/tmp 目录可写'
      : /SocketTimeoutException|Connect timed out|UnknownHostException/i.test(failureLog)
        ? '安装器连不上下载服务器（网络超时），稍后重试或换镜像'
        : /UnsupportedClassVersionError|Java version/i.test(failureLog)
          ? 'Java 版本和这个加载器不匹配'
          : '网络中断或 Java 版本过低'
    throw new Error(`安装器退出码 ${code ?? 'null'}，详情见 ${logPath}（${hint}）`)
  }
  req.onProgress?.({
    phase: 'installer',
    done: 3,
    total: 3,
    bytesDone: 0,
    bytesTotal: 0,
    current: '安装器完成'
  })
}

interface RunOnceOptions {
  javaPath: string
  jar: string
  gameDir: string
  args: string[]
  logPath: string
  onLog?: (line: string) => void
  signal?: AbortSignal
}

/** Spawn the installer once and wait for its exit code. */
async function runInstallerProcess(options: RunOnceOptions): Promise<number | null> {
  const errPath = `${options.logPath}.err`
  log('install', `running installer round: ${options.args.join(' ') || '(online)'}`)
  const outFd = openSync(options.logPath, 'w')
  const errFd = openSync(errPath, 'w')

  // The installer unpacks its processors into `java.io.tmpdir`, which is `%TEMP%`
  // by default. Electron's restricted token cannot create directories there
  // (`AccessDeniedException: …\Temp\forge_installer…`), so point TMP/TEMP at a
  // folder we own instead.
  const scratch = join(getPaths().dataDir, 'tmp', 'proc')
  await ensureDir(scratch)

  const child = spawn(
    options.javaPath,
    ['-jar', options.jar, '--installClient', options.gameDir, ...options.args],
    {
      cwd: options.gameDir,
      env: { ...process.env, TEMP: scratch, TMP: scratch, TMPDIR: scratch },
      // Sandboxed Electron cannot use pipe stdio (spawn EPERM); files work.
      stdio: ['ignore', outFd, errFd],
      windowsHide: true
    }
  )
  closeSync(outFd)
  closeSync(errFd)

  const tailer = tailLog(options.logPath, (line) => {
    options.onLog?.(line)
    // The installer is chatty; only keep the interesting lines in our log.
    if (/error|failed|exception|complete|installing|extract/i.test(line)) {
      log('installer', line)
    }
  })
  const errTailer = tailLog(errPath, (line) => log('installer', `! ${line}`))

  const timeout = setTimeout(() => {
    log('install', 'installer timed out, killing it')
    child.kill()
  }, INSTALLER_TIMEOUT_MS)
  timeout.unref?.()

  const abortHandler = (): void => {
    log('install', 'installer aborted by user')
    child.kill()
  }
  options.signal?.addEventListener('abort', abortHandler, { once: true })

  const code = await new Promise<number | null>((resolve) => {
    child.on('error', (error) => {
      log('install', `installer spawn failed: ${String(error)}`)
      resolve(-1)
    })
    child.on('exit', (exitCode) => resolve(exitCode))
  })

  clearTimeout(timeout)
  options.signal?.removeEventListener('abort', abortHandler)
  // Give the tailer one last tick so the final lines reach the UI.
  await new Promise((resolve) => setTimeout(resolve, TAIL_POLL_MS + 100))
  tailer.stop()
  errTailer.stop()
  return code
}

interface MissingLibrary {
  dest: string
  url: string
}

/**
 * Read the installer log and collect every library it could not find locally.
 * With `--offline` the installer prints the exact local path plus the URL it
 * would have used, which is everything we need to fetch it from a mirror.
 */
async function parseMissingLibraries(logPath: string): Promise<MissingLibrary[]> {
  let text = ''
  try {
    text = readFileSync(logPath, 'utf8')
  } catch {
    return []
  }
  const found = new Map<string, MissingLibrary>()
  const pattern =
    /Found no cached library at (.+?), expecting download from (\S+?),? (?:but running in offline mode|for optional library)\./g
  for (const match of text.matchAll(pattern)) {
    const dest = match[1]
    const url = match[2]
    if (dest && url) found.set(dest, { dest, url })
  }
  return [...found.values()]
}

/** Rewrite a vendor maven URL to the BMCLAPI mirror when possible. */
export function mirrorUrl(url: string): string | null {
  const mirror = 'https://bmclapi2.bangbang93.com/maven/'
  // Vendor roots that BMCLAPI mirrors 1:1.
  const roots = [
    'https://maven.neoforged.net/releases/',
    'https://maven.minecraftforge.net/',
    'https://files.minecraftforge.net/maven/'
  ]
  for (const root of roots) {
    if (url.startsWith(root)) return mirror + url.slice(root.length)
  }
  const markers = ['/releases/', '/maven2/', '/maven/']
  for (const marker of markers) {
    const index = url.indexOf(marker)
    if (index >= 0) return mirror + url.slice(index + marker.length)
  }
  return null
}

/**
 * Download every missing library, preferring the BMCLAPI mirror and falling
 * back to the vendor URL. Returns how many could not be fetched.
 */
async function seedLibraries(missing: MissingLibrary[]): Promise<number> {
  let failed = 0
  const concurrency = 6
  let cursor = 0

  const worker = async (): Promise<void> => {
    for (;;) {
      const index = cursor++
      if (index >= missing.length) return
      const item = missing[index]
      const urls = [mirrorUrl(item.url), item.url].filter((u): u is string => Boolean(u))
      let saved = false
      for (const url of urls) {
        try {
          const res = await fetch(url, { signal: AbortSignal.timeout(30000) })
          if (!res.ok) continue
          const buf = Buffer.from(await res.arrayBuffer())
          if (buf.length === 0) continue
          await ensureDir(join(item.dest, '..'))
          await writeFile(item.dest, buf)
          saved = true
          break
        } catch {
          // Try the next source.
        }
      }
      if (!saved) {
        failed++
        log('install', `could not seed ${item.dest}`)
      }
    }
  }

  await Promise.all(Array.from({ length: concurrency }, () => worker()))
  return failed
}

/** Version ids currently present in `versions/`. */
export async function listVersionIds(): Promise<string[]> {
  const dir = getPaths().versionsDir
  try {
    const entries = await readdir(dir, { withFileTypes: true })
    return entries.filter((entry) => entry.isDirectory()).map((entry) => entry.name)
  } catch {
    return []
  }
}

interface VersionJsonId {
  id?: string
  inheritsFrom?: string
  mainClass?: string
}

/**
 * Find the version the installer just created: a new directory whose JSON
 * inherits from `mcVersion` and whose id mentions the loader.
 *
 * NeoForge installs as `neoforge-<build>` (no Minecraft version prefix), so we
 * cannot predict the id ahead of time — detecting it is more robust than
 * guessing per loader version.
 */
export async function detectInstalledVersion(
  mcVersion: string,
  type: 'forge' | 'neoforge',
  before: string[]
): Promise<string | null> {
  const ids = await listVersionIds()
  const fresh = ids.filter((id) => !before.includes(id))
  const candidates = fresh.length > 0 ? fresh : ids
  const lowered = type === 'forge' ? 'forge' : 'neoforge'

  for (const id of candidates) {
    if (!id.toLowerCase().includes(lowered)) continue
    const json = await readJson<VersionJsonId | null>(
      join(getPaths().versionsDir, id, `${id}.json`),
      null
    )
    if (!json) continue
    if (json.inheritsFrom !== mcVersion) continue
    return id
  }
  return null
}

/**
 * Rename a freshly installed version to a user-chosen name.
 *
 * The Forge installer decides the directory name, but CMC lets the user name
 * the instance whatever they want, so we move the directory and rewrite the
 * `id` field (Minecraft keys the version by that field).
 */
export async function renameVersion(fromId: string, toId: string): Promise<void> {
  if (fromId === toId) return
  const { rename, rm, rmdir, readdir } = await import('node:fs/promises')
  const versionsDir = getPaths().versionsDir
  const fromDir = join(versionsDir, fromId)
  const toDir = join(versionsDir, toId)

  // Windows frequently reports EPERM right after the installer exits (its
  // handles are still closing, and the AV scanner is reading the new files),
  // so retry a few times before giving up.
  let lastError: unknown = null
  for (let attempt = 0; attempt < 5; attempt++) {
    try {
      await rename(fromDir, toDir)
      lastError = null
      break
    } catch (error) {
      lastError = error
      // A previous failed attempt can leave an empty directory behind; Windows
      // then reports EPERM/EEXIST even though nothing of value is there.
      try {
        const leftovers = await readdir(toDir)
        if (leftovers.length === 0) await rmdir(toDir)
      } catch {
        // Target missing or not empty — keep retrying the rename.
      }
      await new Promise((resolve) => setTimeout(resolve, 250 * (attempt + 1)))
    }
  }
  if (lastError) throw new Error(`无法重命名版本目录：${String(lastError)}`)

  const fromJson = join(toDir, `${fromId}.json`)
  if (await exists(fromJson)) {
    const json = await readJson<Record<string, unknown> | null>(fromJson, null)
    if (json) await writeJson(join(toDir, `${toId}.json`), { ...json, id: toId })
    await rm(fromJson, { force: true })
  }
  log('install', `renamed version ${fromId} -> ${toId}`)
}
