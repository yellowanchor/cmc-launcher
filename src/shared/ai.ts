/**
 * Shared AI-analysis contracts.
 *
 * Everything here is plain data + pure functions so both the main process and
 * the renderer can import it (no `node:` imports!). The launcher never ships an
 * API key, a model name or a proxy address: the player brings their own
 * endpoint (OpenAI compatible / Anthropic) or hands the packaged context to a
 * local agent CLI.
 */

export type AiProviderKind = 'http' | 'anthropic' | 'agent'

/** Which slices of evidence go into the package sent to the model. */
export interface AiInclude {
  launcherLog: boolean
  gameStdout: boolean
  gameStderr: boolean
  latestLog: boolean
  crashReport: boolean
  versionInfo: boolean
  mods: boolean
  systemInfo: boolean
}

export interface AiHttpConfig {
  /** Base URL without the trailing `/chat/completions`, e.g. `https://api.deepseek.com/v1`. */
  baseUrl: string
  model: string
  temperature: number
  maxOutputTokens: number
  timeoutMs: number
  stream: boolean
  /** Extra JSON merged into the request body (vendor flags such as `enable_thinking`). */
  extraBody: string
}

export interface AiAnthropicConfig {
  baseUrl: string
  model: string
  maxOutputTokens: number
  timeoutMs: number
}

export interface AiAgentConfig {
  /** Id of a preset in `<dataDir>/ai/agents/*.json`. */
  presetId: string
  timeoutMs: number
}

export interface AiConfig {
  /** Master switch. Off by default: nothing is collected or sent. */
  enabled: boolean
  /** Only meaningful when `enabled` is true. */
  autoAnalyze: boolean
  provider: AiProviderKind
  http: AiHttpConfig
  anthropic: AiAnthropicConfig
  agent: AiAgentConfig
  include: AiInclude
  /** Hard cap for the assembled context (context.json / context.md). */
  maxTotalKB: number
  /** How many report folders to keep on disk. */
  keepReports: number
  /** Agent presets the player explicitly approved (running them happens only after confirmation). */
  approvedPresets: string[]
}

/** One local-agent adapter. Shipped as JSON under `res/agents/`, copied into `CMC/ai/agents/`. */
export interface AgentPreset {
  id: string
  label: string
  /** Probe used by "检测命令": if it fails the preset is shown as unavailable. */
  detect: string[]
  /** argv, never a shell line: placeholders are substituted per element. */
  command: string[]
  promptMode: 'arg' | 'stdin'
  env: Record<string, string>
  cwd: 'launcher' | 'game'
  notes?: string
}

export type CrashClassification = 'crash' | 'graceful'

export interface CrashExit {
  code: number | null
  error?: string
  uptimeMs: number
  /** True when the launcher itself stopped the game (or the launcher is quitting). */
  stoppedByUser: boolean
  /** True when the game printed `Stopping!` / `Stopping server`. */
  sawStopping: boolean
  classified: CrashClassification
  hint?: string
}

export interface CrashVersionInfo {
  id: string
  name: string
  mcVersion: string
  loader: { type: string; version: string | null } | null
  requiredJavaMajor: number | null
  memoryMB: number
  windowMode: string
  isolation: boolean
  jvmArgs: string[]
}

export interface CrashModInfo {
  name: string
  size: number
  enabled: boolean
}

export interface CrashJavaInfo {
  path: string
  version: string
  vendor: string
  arch: string
}

export interface CrashSystemInfo {
  launcherVersion: string
  electron: string
  node: string
  os: string
  arch: string
  totalMemMB: number
}

/** Everything the model / local agent gets to see. */
export interface CrashContext {
  createdAt: string
  system: CrashSystemInfo
  version: CrashVersionInfo
  java: CrashJavaInfo | null
  exit: CrashExit
  logs: {
    launcherLog: string
    gameStdout: string
    gameStderr: string
    latestLog: string
    crashReport: string
  }
  /** Paths of the files the sections above came from, for the agent hand-off. */
  sources: Record<string, string>
  notes: string[]
}

export interface AiReportMeta {
  id: string
  createdAt: string
  versionId: string
  versionName: string
  provider: AiProviderKind
  ok: boolean
  bytes: number
  /** True when the six fixed sections were all present in the model output. */
  complete: boolean
}

export type AiPhase =
  | 'context-ready'
  | 'collecting'
  | 'sending'
  | 'receiving'
  | 'done'
  | 'failed'

export interface AiEvent {
  phase: AiPhase
  message?: string
  chunk?: string
  reportId?: string
  reportPath?: string
}

/** What the settings page needs: config, masked keys, report count, presets. */
export interface AiPresetView {
  id: string
  label: string
  available: boolean
  command: string[]
  notes?: string
}

export interface AiConfigView {
  config: AiConfig
  keys: { http: string | null; anthropic: string | null }
  reports: number
  presets: AiPresetView[]
}

export interface AiTestResult {
  ok: boolean
  message: string
}

export interface AiReportView {
  meta: AiReportMeta | null
  markdown: string
  complete: boolean
}

/** The report must follow these headings, in this order (PCL-style fixed layout). */
export const REPORT_SECTIONS = [
  '结论',
  '直接原因',
  '证据',
  '修复步骤',
  '还需要的信息',
  '本次上下文清单'
] as const

/** Chinese ordinals used in the rendered report (`## 一、结论`). */
const SECTION_ORDINALS = ['一', '二', '三', '四', '五', '六'] as const

export function defaultInclude(): AiInclude {
  return {
    launcherLog: true,
    gameStdout: true,
    gameStderr: true,
    latestLog: true,
    crashReport: true,
    versionInfo: true,
    mods: true,
    systemInfo: true
  }
}

export function defaultAiConfig(): AiConfig {
  return {
    enabled: false,
    autoAnalyze: false,
    provider: 'http',
    http: {
      baseUrl: 'https://api.openai.com/v1',
      model: 'gpt-4o-mini',
      temperature: 0.2,
      maxOutputTokens: 1800,
      timeoutMs: 120000,
      stream: true,
      extraBody: ''
    },
    anthropic: {
      baseUrl: 'https://api.anthropic.com',
      model: 'claude-sonnet-4-5',
      maxOutputTokens: 1800,
      timeoutMs: 120000
    },
    agent: { presetId: '', timeoutMs: 600000 },
    include: defaultInclude(),
    maxTotalKB: 96,
    keepReports: 30,
    approvedPresets: []
  }
}

function clampNumber(raw: unknown, fallback: number, min: number, max: number): number {
  const value = typeof raw === 'number' && Number.isFinite(raw) ? raw : fallback
  return Math.min(max, Math.max(min, Math.round(value)))
}

function boolOr(raw: unknown, fallback: boolean): boolean {
  return typeof raw === 'boolean' ? raw : fallback
}

function strOr(raw: unknown, fallback: string): string {
  return typeof raw === 'string' ? raw : fallback
}

/**
 * Repair whatever sits in `CMC/ai/config.json`.
 *
 * Users hand-edit this file, older builds wrote fewer fields and a broken
 * endpoint must never crash the launcher, so every field is clamped and the
 * whole record falls back to defaults.
 */
export function normalizeAiConfig(raw: unknown): AiConfig {
  const base = defaultAiConfig()
  if (!raw || typeof raw !== 'object') return base
  const input = raw as Partial<AiConfig>
  const http = (input.http ?? {}) as Partial<AiHttpConfig>
  const anthropic = (input.anthropic ?? {}) as Partial<AiAnthropicConfig>
  const agent = (input.agent ?? {}) as Partial<AiAgentConfig>
  const include = (input.include ?? {}) as Partial<AiInclude>
  const provider: AiProviderKind =
    input.provider === 'anthropic' || input.provider === 'agent' || input.provider === 'http'
      ? input.provider
      : 'http'
  return {
    enabled: boolOr(input.enabled, base.enabled),
    autoAnalyze: boolOr(input.autoAnalyze, base.autoAnalyze),
    provider,
    http: {
      baseUrl: strOr(http.baseUrl, base.http.baseUrl).trim(),
      model: strOr(http.model, base.http.model).trim(),
      temperature: clampNumber(http.temperature, base.http.temperature, 0, 2),
      maxOutputTokens: clampNumber(http.maxOutputTokens, base.http.maxOutputTokens, 128, 32000),
      timeoutMs: clampNumber(http.timeoutMs, base.http.timeoutMs, 5000, 600000),
      stream: boolOr(http.stream, base.http.stream),
      extraBody: strOr(http.extraBody, base.http.extraBody)
    },
    anthropic: {
      baseUrl: strOr(anthropic.baseUrl, base.anthropic.baseUrl).trim(),
      model: strOr(anthropic.model, base.anthropic.model).trim(),
      maxOutputTokens: clampNumber(
        anthropic.maxOutputTokens,
        base.anthropic.maxOutputTokens,
        128,
        32000
      ),
      timeoutMs: clampNumber(anthropic.timeoutMs, base.anthropic.timeoutMs, 5000, 600000)
    },
    agent: {
      presetId: strOr(agent.presetId, base.agent.presetId).trim(),
      timeoutMs: clampNumber(agent.timeoutMs, base.agent.timeoutMs, 10000, 3600000)
    },
    include: {
      launcherLog: boolOr(include.launcherLog, true),
      gameStdout: boolOr(include.gameStdout, true),
      gameStderr: boolOr(include.gameStderr, true),
      latestLog: boolOr(include.latestLog, true),
      crashReport: boolOr(include.crashReport, true),
      versionInfo: boolOr(include.versionInfo, true),
      mods: boolOr(include.mods, true),
      systemInfo: boolOr(include.systemInfo, true)
    },
    maxTotalKB: clampNumber(input.maxTotalKB, base.maxTotalKB, 8, 1024),
    keepReports: clampNumber(input.keepReports, base.keepReports, 1, 500),
    approvedPresets: Array.isArray(input.approvedPresets)
      ? input.approvedPresets.filter((id): id is string => typeof id === 'string')
      : []
  }
}

/** Keep the last `maxLines` lines; report how many were dropped. */
export function truncateLines(text: string, maxLines: number): { text: string; omitted: number } {
  if (!text) return { text: '', omitted: 0 }
  const lines = text.split(/\r?\n/)
  if (lines.length <= maxLines) return { text, omitted: 0 }
  return { text: lines.slice(lines.length - maxLines).join('\n'), omitted: lines.length - maxLines }
}

export function formatKB(bytes: number): string {
  if (bytes < 1024) return `${bytes} B`
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`
  return `${(bytes / 1024 / 1024).toFixed(2)} MB`
}

/** System prompt shared by every provider. */
export function buildSystemPrompt(): string {
  return [
    '你是 Minecraft Java 版崩溃排查专家，服务于 CMC 启动器。',
    '你只依据用户提供的上下文（启动器日志、游戏日志、crash-report、版本/Java/Mod 清单）下结论，',
    '不要臆造文件内容或 Mod 行为；证据不足时明确指出缺什么。',
    '回答必须严格使用给定的六个小节标题，不要改标题、不要增减小节。',
    '修复步骤要可执行：说明改哪个文件/哪项设置，以及改完如何验证。'
  ].join('\n')
}

/** The fixed prompt the player can copy into any chat window. */
export function buildFixedPrompt(ctx: CrashContext): string {
  const loader = ctx.version.loader
    ? `${ctx.version.loader.type}${ctx.version.loader.version ? ` ${ctx.version.loader.version}` : ''}`
    : '原版'
  const modCount = ctx.version.id ? `（上下文里列了 Mod 清单）` : ''
  return [
    '请分析下面这次 Minecraft Java 版崩溃，并严格按六个小节输出：',
    '一、结论 二、直接原因 三、证据 四、修复步骤 五、还需要的信息 六、本次上下文清单',
    '',
    `- 版本：${ctx.version.name || ctx.version.id}（Minecraft ${ctx.version.mcVersion}，加载器 ${loader}）`,
    `- Java：${ctx.java ? `${ctx.java.version}（${ctx.java.vendor}，${ctx.java.arch}）` : '未知'}`,
    `- 内存：${ctx.version.memoryMB} MB，窗口：${ctx.version.windowMode}，版本隔离：${ctx.version.isolation ? '是' : '否'}`,
    `- 退出码：${ctx.exit.code === null ? 'null' : ctx.exit.code}，运行时长：${Math.round(ctx.exit.uptimeMs / 1000)}s，判定：${ctx.exit.classified}`,
    ctx.exit.hint ? `- 启动器给出的初步提示：${ctx.exit.hint}` : '',
    `- Mod 数量：${ctx.version.id ? '见上下文 Mod 清单' : '未知'}${modCount}`,
    '',
    '要求：',
    '1. 「证据」必须引用日志里的原始行（文件 + 行内容），不要概括。',
    '2. 「修复步骤」按优先级排列，并区分「启动器设置」「Mod / 前置依赖」「Java / 系统环境」三类。',
    '3. 若判断为 Mod 冲突，指出具体 Mod 名与建议的排查顺序（二分法）。',
    '4. 不确定的地方标注「不确定」，不要编造。',
    '',
    `完整上下文见报告目录里的 context.json / context.md（启动器数据目录 \`ai/reports/\`）。`
  ]
    .filter((line) => line !== '')
    .join('\n')
}

/** True when the six fixed sections all appear as headings. */
export function hasAllReportSections(text: string): boolean {
  if (!text) return false
  return REPORT_SECTIONS.every((name, index) => {
    const ordinal = SECTION_ORDINALS[index]
    const pattern = new RegExp(`^#{1,4}\\s*(?:${ordinal}\\s*[、.．]\\s*)?${name}`, 'm')
    return pattern.test(text)
  })
}

function fenced(title: string, body: string): string {
  const trimmed = body.trim()
  if (!trimmed) return `### ${title}\n（无）\n`
  return `### ${title}\n\`\`\`\n${trimmed}\n\`\`\`\n`
}

/** Human-readable dump of the context (goes next to context.json). */
export function renderContextMarkdown(ctx: CrashContext): string {
  const loader = ctx.version.loader
    ? `${ctx.version.loader.type}${ctx.version.loader.version ? ` ${ctx.version.loader.version}` : ''}`
    : '原版'
  const mods = ctx.version.id
    ? ctx.sources.mods || '（未收集 Mod 清单）'
    : '（未收集）'
  const lines = [
    `# CMC 崩溃上下文`,
    '',
    `- 生成时间：${ctx.createdAt}`,
    `- 启动器：${ctx.system.launcherVersion}（Electron ${ctx.system.electron} / Node ${ctx.system.node}）`,
    `- 系统：${ctx.system.os} ${ctx.system.arch}，内存 ${ctx.system.totalMemMB} MB`,
    `- 版本：${ctx.version.name || ctx.version.id}（Minecraft ${ctx.version.mcVersion}，${loader}）`,
    `- Java：${ctx.java ? ctx.java.path : '未知'}`,
    `- 退出：code=${ctx.exit.code === null ? 'null' : ctx.exit.code}，uptime=${Math.round(ctx.exit.uptimeMs / 1000)}s，判定=${ctx.exit.classified}`,
    ctx.exit.hint ? `- 初步提示：${ctx.exit.hint}` : '',
    '',
    fenced('启动器日志（尾部）', ctx.logs.launcherLog),
    fenced('游戏标准输出（尾部）', ctx.logs.gameStdout),
    fenced('游戏标准错误（尾部）', ctx.logs.gameStderr),
    fenced('latest.log（尾部）', ctx.logs.latestLog),
    fenced('crash-report', ctx.logs.crashReport),
    fenced('版本设置', ctx.sources.versionSettings || ''),
    fenced('Mod 清单', mods),
    ctx.notes.length > 0 ? `## 采集说明\n${ctx.notes.map((n) => `- ${n}`).join('\n')}\n` : ''
  ]
  return lines.filter((line) => line !== '').join('\n')
}

/** Rough byte size of the assembled context, used by the preview and the cap. */
export function contextBytes(ctx: CrashContext): number {
  // TextEncoder works in the renderer too (Buffer is main-process only).
  return new TextEncoder().encode(JSON.stringify(ctx)).length
}

/**
 * OpenAI-compatible endpoints people actually use. Picking one fills both the
 * base URL and a model name, so nobody has to remember vendor paths by heart.
 * `baseUrl: ''` marks the "type it myself" entry.
 */
export interface AiEndpoint {
  id: string
  label: string
  baseUrl: string
  models: string[]
  note?: string
}

export const AI_ENDPOINTS: AiEndpoint[] = [
  {
    id: 'openai',
    label: 'OpenAI 官方',
    baseUrl: 'https://api.openai.com/v1',
    models: ['gpt-4o-mini', 'gpt-4o', 'o4-mini']
  },
  {
    id: 'deepseek',
    label: 'DeepSeek 官方',
    baseUrl: 'https://api.deepseek.com/v1',
    models: ['deepseek-chat', 'deepseek-reasoner'],
    note: '价格低、中文好，崩溃分析够用'
  },
  {
    id: 'dashscope',
    label: '阿里通义千问（兼容模式）',
    baseUrl: 'https://dashscope.aliyuncs.com/compatible-mode/v1',
    models: ['qwen-plus', 'qwen-max', 'qwen-turbo']
  },
  {
    id: 'zhipu',
    label: '智谱 GLM',
    baseUrl: 'https://open.bigmodel.cn/api/paas/v4',
    models: ['glm-4-plus', 'glm-4-air', 'glm-4-flash']
  },
  {
    id: 'moonshot',
    label: 'Moonshot Kimi',
    baseUrl: 'https://api.moonshot.cn/v1',
    models: ['moonshot-v1-8k', 'moonshot-v1-32k', 'moonshot-v1-128k']
  },
  {
    id: 'siliconflow',
    label: '硅基流动 SiliconFlow',
    baseUrl: 'https://api.siliconflow.cn/v1',
    models: ['deepseek-ai/DeepSeek-V3', 'Qwen/Qwen2.5-72B-Instruct']
  },
  {
    id: 'openrouter',
    label: 'OpenRouter（聚合）',
    baseUrl: 'https://openrouter.ai/api/v1',
    models: ['openai/gpt-4o-mini', 'anthropic/claude-3.5-sonnet', 'deepseek/deepseek-chat']
  },
  {
    id: 'ollama',
    label: '本地 Ollama（OpenAI 兼容）',
    baseUrl: 'http://127.0.0.1:11434/v1',
    models: ['llama3.1', 'qwen2.5', 'deepseek-r1'],
    note: '需要先 ollama serve，Key 随便填一个非空字符串'
  },
  {
    id: 'custom',
    label: '自定义（手动填写）',
    baseUrl: '',
    models: []
  }
]

/** Anthropic 的常用模型，给下拉用。 */
export const ANTHROPIC_MODELS = [
  'claude-sonnet-4-5',
  'claude-opus-4-1',
  'claude-3-5-haiku-latest'
]

/** Which endpoint row matches the saved base URL (falls back to "custom"). */
export function matchEndpoint(baseUrl: string): AiEndpoint {
  const normalized = baseUrl.trim().replace(/\/+$/, '')
  const hit = AI_ENDPOINTS.find(
    (endpoint) => endpoint.baseUrl !== '' && endpoint.baseUrl.replace(/\/+$/, '') === normalized
  )
  return hit ?? AI_ENDPOINTS[AI_ENDPOINTS.length - 1]
}
