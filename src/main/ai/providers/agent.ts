import { spawn } from 'node:child_process'
import { closeSync, existsSync, openSync, readSync, statSync } from 'node:fs'
import { join } from 'node:path'
import type { AiConfig, AgentPreset, CrashContext } from '@shared/ai'
import { buildFixedPrompt, formatKB } from '@shared/ai'
import { aiAgentsDir, readAgentPresetFiles } from '../config'
import { electronApp } from '../../electron'
import { log } from '../../util/log'
import type { AiProvider, AnalyzeOptions, AnalyzeResult } from '../provider'
import { httpErrorMessage } from '../provider'

const PLACEHOLDER = /\{(context|contextMd|report|prompt|promptFile|gameDir)\}/g

export async function findPreset(
  presets: AgentPreset[],
  id: string
): Promise<AgentPreset | null> {
  const all = presets.length > 0 ? presets : await readAgentPresetFiles()
  return all.find((preset) => preset.id === id) ?? null
}

/** Replace `{context}`-style placeholders; unknown tokens are left untouched. */
export function buildAgentArgs(
  preset: AgentPreset,
  values: { context: string; contextMd: string; report: string; prompt: string; promptFile: string; gameDir: string }
): string[] {
  if (preset.promptMode === 'stdin') {
    return preset.command.filter((part) => !part.includes('{prompt}'))
  }
  return preset.command.map((part) => part.replace(PLACEHOLDER, (_, key: string) => values[key as keyof typeof values] ?? ''))
}

/**
 * Local CLI agent. Arguments are passed as an array (never through a shell) and
 * stdout/stderr are redirected to files instead of pipes: Electron's sandboxed
 * child processes cannot always create named pipes, and redirecting also gives
 * the user a durable log of what the agent did.
 */
export class AgentProvider implements AiProvider {
  readonly kind = 'agent' as const

  constructor(private readonly config: AiConfig) {}

  async analyze(ctx: CrashContext, opts: AnalyzeOptions): Promise<AnalyzeResult> {
    const preset = await findPreset([], this.config.agent.presetId)
    if (!preset) throw new Error('还没有选择本地 agent（设置 → AI 分析 → 本地 agent）。')
    if (!preset.command.length) throw new Error('这个 agent 预设没有命令。')

    const promptFile = join(opts.paths.reportDir, 'prompt.txt')
    const { writeFile } = await import('node:fs/promises')
    const prompt = buildFixedPrompt(ctx)
    await writeFile(promptFile, prompt, 'utf8').catch(() => undefined)

    const args = buildAgentArgs(preset, {
      context: opts.paths.contextJson,
      contextMd: opts.paths.contextMd,
      report: opts.paths.reportDir,
      prompt,
      promptFile,
      gameDir: ''
    })
    const exe = args[0]
    if (!existsSync(exe) && !/^[a-zA-Z0-9._-]+$/.test(exe)) {
      throw new Error(`找不到 agent 可执行文件：${exe}`)
    }

    const stdoutFile = join(opts.paths.reportDir, 'agent.stdout.log')
    const stderrFile = join(opts.paths.reportDir, 'agent.stderr.log')
    const outFd = openSync(stdoutFile, 'w')
    const errFd = openSync(stderrFile, 'w')

    log('ai', `agent start: ${exe} ${args.slice(1).join(' ')}`)

    const child = spawn(exe, args.slice(1), {
      cwd: preset.cwd === 'game' ? ctx.sources.gameDir ?? process.cwd() : electronApp()?.getAppPath() ?? process.cwd(),
      env: { ...process.env, ...(preset.env ?? {}), CMC_CONTEXT_FILE: opts.paths.contextJson, CMC_REPORT_DIR: opts.paths.reportDir },
      stdio: [preset.promptMode === 'stdin' ? 'pipe' : 'ignore', outFd, errFd],
      windowsHide: true
    })
    closeSync(outFd)
    closeSync(errFd)

    if (preset.promptMode === 'stdin' && child.stdin) {
      child.stdin.on('error', () => undefined)
      child.stdin.end(prompt)
    }

    const timer = setTimeout(() => {
      log('ai', `agent timeout after ${this.config.agent.timeoutMs}ms`)
      child.kill()
    }, this.config.agent.timeoutMs)

    const stopTail = tailFile(stdoutFile, (line) => {
      opts.onChunk?.(`${line}\n`)
      void import('../reports').then(({ appendAgentLog }) => appendAgentLog(reportIdOf(opts), line))
    })

    try {
      const code = await new Promise<number | null>((resolve) => {
        child.on('error', (error) => {
          log('ai', `agent spawn error: ${error.message}`)
          resolve(-1)
        })
        child.on('exit', (exitCode) => resolve(exitCode))
      })
      await new Promise((resolve) => setTimeout(resolve, 400))
      const stdout = readWhole(stdoutFile)
      const stderr = readWhole(stderrFile)
      const text = (stdout.trim() || stderr.trim()).trim()
      if (code !== 0) {
        throw new Error(`本地 agent 退出码 ${code ?? 'null'}${text ? `：${text.slice(-800)}` : ''}`)
      }
      if (!text) throw new Error('本地 agent 没有输出内容。')
      return { text }
    } finally {
      clearTimeout(timer)
      stopTail()
    }
  }
}

function reportIdOf(opts: AnalyzeOptions): string {
  return opts.paths.reportDir.split(/[\\/]/).pop() ?? ''
}

function readWhole(file: string): string {
  try {
    const stat = statSync(file)
    if (stat.size === 0) return ''
    const limit = 256 * 1024
    const start = Math.max(0, stat.size - limit)
    const buffer = Buffer.alloc(Math.min(limit, stat.size))
    const fd = openSync(file, 'r')
    try {
      readSync(fd, buffer, 0, buffer.length, start)
    } finally {
      closeSync(fd)
    }
    const text = buffer.toString('utf8')
    return start > 0 ? `…（已省略前 ${formatKB(start)}）\n${text}` : text
  } catch {
    return ''
  }
}

/** Poll the agent log and forward complete lines (see launch.ts for the why). */
function tailFile(file: string, onLine: (line: string) => void): () => void {
  let offset = 0
  let pending = ''
  const timer = setInterval(() => {
    let size = 0
    try {
      size = statSync(file).size
    } catch {
      return
    }
    if (size <= offset) return
    const length = size - offset
    const buffer = Buffer.alloc(length)
    const fd = openSync(file, 'r')
    try {
      readSync(fd, buffer, 0, length, offset)
    } finally {
      closeSync(fd)
    }
    offset = size
    pending += buffer.toString('utf8')
    let index = pending.indexOf('\n')
    while (index >= 0) {
      const line = pending.slice(0, index).replace(/\r$/, '')
      pending = pending.slice(index + 1)
      if (line.trim()) onLine(line)
      index = pending.indexOf('\n')
    }
  }, 400)
  timer.unref?.()
  return () => clearInterval(timer)
}

/** `detect` command decides whether the preset is installed. */
export async function detectAgent(preset: AgentPreset, timeoutMs = 8000): Promise<boolean> {
  if (!preset.detect.length) return true
  const [exe, ...args] = preset.detect
  return new Promise<boolean>((resolve) => {
    try {
      const child = spawn(exe, args, { stdio: 'ignore', windowsHide: true })
      const timer = setTimeout(() => {
        child.kill()
        resolve(false)
      }, timeoutMs)
      child.on('error', () => {
        clearTimeout(timer)
        resolve(false)
      })
      child.on('exit', (code) => {
        clearTimeout(timer)
        resolve(code === 0)
      })
    } catch {
      resolve(false)
    }
  })
}

export async function listAgentPresets(): Promise<{ preset: AgentPreset; available: boolean }[]> {
  const presets = await readAgentPresetFiles()
  const dir = aiAgentsDir()
  return Promise.all(
    presets.map(async (preset) => ({
      preset,
      available: await detectAgent(preset).catch(() => false)
    }))
  ).then((rows) => {
    log('ai', `agent presets: ${rows.map((r) => `${r.preset.id}=${r.available}`).join(', ')} (${dir})`)
    return rows
  })
}

export { httpErrorMessage }
