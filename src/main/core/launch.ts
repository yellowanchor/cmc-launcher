import { spawn, type ChildProcess } from 'node:child_process'
import { closeSync, mkdirSync, openSync, readSync, statSync, writeFileSync } from 'node:fs'
import { join } from 'node:path'
import type { ArgEntry, VersionJson } from './version'
import type { ProcessPriority } from '@shared/types'
import { isAllowed } from './rules'
import type { RuleContext } from './rules'
import { resolveLibraries, type ResolvedLibrary } from './maven'
import { clientJarFor, libraryPath, versionNativesDir } from './install'
import { getPaths } from '../paths'
import { log } from '../util/log'
import { applyProcessPriority } from '../util/processPriority'
import { windowArgs, type GameWindowSize } from './windowSize'

export interface LaunchAccount {
  name: string
  uuid: string
  accessToken: string
  userType: 'legacy' | 'mojang' | 'msa'
  xuid?: string
  clientId?: string
}

export interface LaunchPlan {
  javaPath: string
  mainClass: string
  args: string[]
  classpath: string
  nativesDir: string
  gameDir: string
  /** Windows priority class to apply after spawn (omitted = leave default). */
  processPriority?: ProcessPriority
}

export interface LaunchRequest {
  instanceId: string
  versionId: string
  json: VersionJson
  account: LaunchAccount
  gameDir: string
  javaPath: string
  /** Major version of the runtime that will actually run the game. */
  javaMajor?: number
  memoryMB: number
  jvmArgs: string[]
  ctx: RuleContext
  extraGameArgs?: string[]
  /** Resolved game window (see core/windowSize.ts); omitted → launcher defaults. */
  windowSize?: GameWindowSize
  /** Windows priority class applied right after spawn; omitted → untouched. */
  processPriority?: ProcessPriority
}

/**
 * Extra GC flags that are only safe on modern JVMs.
 *
 * Deliberately empty: every G1 heap-sizing flag we would like to tune is either
 * nonexistent (`G1NewSpaceSizePercent`) or marked *experimental* on current JVMs
 * (JDK 25 rejects `-XX:G1NewSizePercent` without `-XX:+UnlockExperimentalVMOptions`),
 * and any rejected flag aborts the JVM before Minecraft draws a window — which
 * the user sees as "the window flashed and closed". The launcher therefore only
 * ships well-established product flags (see store/settings.ts).
 */
export function jvmTuningArgs(_javaMajor: number): string[] {
  return []
}

/** Translate a fatal JVM / Minecraft message into one actionable sentence. */
export function crashHint(output: string): string | null {
  const badOption = /Unrecognized VM option '([^']*)'/.exec(output)?.[1]
  if (badOption) {
    return `启动失败：JVM 不认识参数 ${badOption}（Unrecognized VM option）。请清空设置里的“自定义 JVM 参数”，或改用该 Java 版本支持的参数。`
  }
  const improper = /Improperly specified VM option '([^']*)'/.exec(output)?.[1]
  if (improper) {
    return `启动失败：JVM 参数 ${improper} 不合法（Improperly specified VM option）。请清空设置里的“自定义 JVM 参数”后重试。`
  }
  const experimental = /VM option '([^']*)' is experimental/.exec(output)?.[1]
  if (experimental) {
    return `启动失败：参数 ${experimental} 在当前 Java 上是实验性选项，需要 -XX:+UnlockExperimentalVMOptions，建议直接删掉它。`
  }
  if (/Could not create the Java Virtual Machine/.test(output)) {
    return '启动失败：Java 虚拟机创建失败，通常是 -Xmx 超出可用内存或 JVM 参数非法。请调低内存 / 清空自定义参数。'
  }
  if (/UnsupportedClassVersionError/.test(output)) {
    return '启动失败：Java 版本过低（UnsupportedClassVersionError），请在设置里改用更高版本的 Java。'
  }
  if (/Could not find or load main class/.test(output)) {
    return '启动失败：找不到主类，通常是版本文件或库不完整，请先点“下载 / 校验文件”。'
  }
  return null
}

/** Flatten an argument array, dropping entries whose rules exclude this OS. */
export function collectArgs(entries: ArgEntry[] | undefined, ctx: RuleContext): string[] {
  const out: string[] = []
  for (const entry of entries ?? []) {
    if (typeof entry === 'string') {
      out.push(entry)
      continue
    }
    if (!isAllowed(entry.rules, ctx)) continue
    const value = entry.value
    out.push(...(Array.isArray(value) ? value : [value]))
  }
  return out
}

function substitute(template: string, values: Record<string, string>): string {
  return template.replace(/\$\{([a-zA-Z0-9_]+)\}/g, (whole, key: string) => values[key] ?? whole)
}

/**
 * 26.x passes `-Djava.library.path=<natives>/java` plus per-library scratch dirs
 * (`jna`, `lwjgl`, `netty`). If those directories are missing the game fails with
 * "Failed to find an appropriate directory to extract the native library", so we
 * create the layout up front instead of trusting the game to do it.
 */
export function ensureNativesLayout(nativesDir: string): void {
  for (const sub of ['', 'java', 'lwjgl', 'jna', 'netty']) {
    mkdirSync(sub ? join(nativesDir, sub) : nativesDir, { recursive: true })
  }
}

export function buildClasspath(request: LaunchRequest, libs: ResolvedLibrary[]): string {
  const sep = process.platform === 'win32' ? ';' : ':'
  const jars = libs.filter((l) => l.kind === 'jar').map((l) => libraryPath(l.download.path))
  return [clientJarFor(request.versionId), ...jars].join(sep)
}

/**
 * Build the java command line for a merged version JSON.
 * Mirrors the vanilla launcher: jvm arguments come from the version JSON with
 * placeholders substituted, then the user's extra flags, then main class + game args.
 */
export function buildLaunchPlan(request: LaunchRequest): LaunchPlan {
  const paths = getPaths()
  const ctx = request.ctx
  const libs = resolveLibraries(request.json.libraries ?? [], ctx)
  const classpath = buildClasspath(request, libs)
  const nativesDir = versionNativesDir(request.versionId)
  ensureNativesLayout(nativesDir)

  const values: Record<string, string> = {
    auth_player_name: request.account.name,
    version_name: request.versionId,
    game_directory: request.gameDir,
    assets_root: paths.assetsDir,
    game_assets: join(paths.assetsDir, 'virtual', 'legacy'),
    assets_index_name: request.json.assetIndex?.id ?? request.json.assets ?? 'legacy',
    auth_uuid: request.account.uuid,
    auth_access_token: request.account.accessToken,
    auth_session: request.account.accessToken,
    auth_xuid: request.account.xuid ?? '',
    clientid: request.account.clientId ?? '',
    user_type: request.account.userType,
    user_properties: '{}',
    version_type: request.json.type ?? 'release',
    natives_directory: nativesDir,
    launcher_name: 'CMC',
    launcher_version: '0.1.0',
    classpath,
    classpath_separator: process.platform === 'win32' ? ';' : ':',
    library_directory: paths.librariesDir,
    // Some version JSONs carry ${resolution_width}/${resolution_height}; PCL
    // fills them with the resolved window size (ModLaunch.vb:1537-1538).
    resolution_width: String(request.windowSize?.width ?? 854),
    resolution_height: String(request.windowSize?.height ?? 480)
  }

  const fromJson = collectArgs(request.json.arguments?.jvm, ctx).map((arg) => substitute(arg, values))
  const memoryFlags = [`-Xms${Math.min(1024, request.memoryMB)}M`, `-Xmx${request.memoryMB}M`]
  const jvm: string[] = [
    ...memoryFlags,
    ...jvmTuningArgs(request.javaMajor ?? 0),
    '-Dfile.encoding=UTF-8',
    '-Dstdout.encoding=UTF-8',
    '-Dstderr.encoding=UTF-8',
    ...fromJson,
    ...(fromJson.some((a) => a.startsWith('-Djava.library.path')) ? [] : [`-Djava.library.path=${nativesDir}`]),
    ...request.jvmArgs.map((arg) => substitute(arg, values))
  ]

  const legacy = request.json.minecraftArguments
  const rawGame = legacy
    ? legacy.split(/\s+/).filter(Boolean).map((arg) => substitute(arg, values))
    : collectArgs(request.json.arguments?.game, ctx).map((arg) => substitute(arg, values))

  const mainClass = request.json.mainClass ?? 'net.minecraft.client.main.Main'
  const sizeArgs = request.windowSize ? windowArgs(request.windowSize) : []
  const args = [...jvm, mainClass, ...rawGame, ...sizeArgs, ...(request.extraGameArgs ?? [])]

  return {
    javaPath: request.javaPath,
    mainClass,
    args,
    classpath,
    nativesDir,
    gameDir: request.gameDir,
    processPriority: request.processPriority
  }
}

export interface RunningGame {
  child: ChildProcess
  stop: () => void
}

export interface StartCallbacks {
  onLog: (stream: 'stdout' | 'stderr' | 'system', text: string) => void
  onExit: (code: number | null, error?: Error) => void
  /** Where stdout/stderr transcripts go; defaults to <gameDir>/logs. */
  logDir?: string
}

interface Tailer {
  close: () => void
}

/**
 * Follow an append-only file and emit complete lines.
 *
 * The launcher deliberately does NOT use `stdio: 'pipe'` for the game: the DSH
 * Windows sandbox (and some antivirus products) deny the named pipes Node needs
 * for piped stdio, which surfaces as `spawn EPERM`. Redirecting the child's
 * stdio to files and tailing them keeps log streaming working everywhere.
 */
function tailFile(path: string, stream: 'stdout' | 'stderr', onLine: (s: 'stdout' | 'stderr', line: string) => void): Tailer {
  let position = 0
  let pending = ''
  let closed = false

  const drain = (): void => {
    if (closed) return
    let fd: number | null = null
    try {
      const size = statSync(path).size
      if (size <= position) return
      fd = openSync(path, 'r')
      const length = size - position
      const buffer = Buffer.allocUnsafe(length)
      const read = readSync(fd, buffer, 0, length, position)
      position += read
      pending += buffer.subarray(0, read).toString('utf8')
      const lines = pending.split(/\r?\n/)
      pending = lines.pop() ?? ''
      for (const line of lines) if (line.trim()) onLine(stream, line)
    } catch {
      /* file may briefly not exist; retried on the next tick */
    } finally {
      if (fd !== null) closeSync(fd)
    }
  }

  const timer = setInterval(drain, 300)
  timer.unref?.()

  return {
    close: () => {
      if (closed) return
      drain()
      closed = true
      clearInterval(timer)
      if (pending.trim()) {
        onLine(stream, pending)
        pending = ''
      }
    }
  }
}

/** Spawn the game and stream its stdout/stderr line by line (via log files). */
export function spawnGame(plan: LaunchPlan, callbacks: StartCallbacks): RunningGame {
  log('launch', `java ${plan.args.slice(0, 12).join(' ')} …`)
  const logDir = callbacks.logDir ?? join(plan.gameDir, 'logs')
  mkdirSync(logDir, { recursive: true })
  const stdoutPath = join(logDir, 'game-stdout.log')
  const stderrPath = join(logDir, 'game-stderr.log')
  writeFileSync(stdoutPath, '')
  writeFileSync(stderrPath, '')

  // Keep the last lines so an instant crash can be explained in the UI: a JVM
  // that rejects a flag exits before any Minecraft code runs, which otherwise
  // looks like "the window flashed and closed".
  const recent: string[] = []
  const emit = (stream: 'stdout' | 'stderr', text: string): void => {
    recent.push(text)
    if (recent.length > 40) recent.shift()
    callbacks.onLog(stream, text)
  }

  const tailers: Tailer[] = [
    tailFile(stdoutPath, 'stdout', emit),
    tailFile(stderrPath, 'stderr', emit)
  ]

  const outFd = openSync(stdoutPath, 'a')
  const errFd = openSync(stderrPath, 'a')
  let child: ChildProcess
  try {
    child = spawn(plan.javaPath, plan.args, {
      cwd: plan.gameDir,
      env: { ...process.env },
      stdio: ['ignore', outFd, errFd],
      // `windowsHide: true` adds CREATE_NO_WINDOW, so the console-subsystem
      // java.exe does not pop its own black console window next to the game.
      windowsHide: true
    })
  } finally {
    // The child inherited duplicates of these descriptors.
    closeSync(outFd)
    closeSync(errFd)
  }

  // Windows priority is a property of the running process, so it has to be set
  // after spawn. Best effort: a failure must never stop the game.
  if (plan.processPriority && child.pid) {
    void applyProcessPriority(child.pid, plan.processPriority)
  }

  let finished = false
  const finish = (code: number | null, error?: Error): void => {
    if (finished) return
    finished = true
    setTimeout(() => {
      for (const tailer of tailers) tailer.close()
      if (code !== null && code !== 0) {
        const hint = crashHint(recent.join('\n'))
        if (hint) callbacks.onLog('system', hint)
      }
      callbacks.onExit(code, error)
    }, 500)
  }

  child.on('error', (error) => finish(null, error))
  child.on('exit', (code) => finish(code))

  return {
    child,
    stop: () => {
      try {
        child.kill()
      } catch {
        /* already gone */
      }
    }
  }
}
