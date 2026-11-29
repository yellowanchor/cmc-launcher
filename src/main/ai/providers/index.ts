import type { AiConfig, AiProviderKind, CrashContext } from '@shared/ai'
import { getApiKey } from '../config'
import type { AiProvider, AnalyzeOptions, AnalyzeResult } from '../provider'
import { httpErrorMessage, linkAbort } from '../provider'
import { AnthropicProvider } from './anthropic'
import { AgentProvider } from './agent'
import { HttpProvider } from './http'

export function createProvider(config: AiConfig): AiProvider {
  switch (config.provider) {
    case 'anthropic':
      return new AnthropicProvider(config)
    case 'agent':
      return new AgentProvider(config)
    case 'http':
    default:
      return new HttpProvider(config)
  }
}

/** One-shot analysis through the configured provider. */
export async function runAnalysis(
  config: AiConfig,
  ctx: CrashContext,
  opts: AnalyzeOptions
): Promise<AnalyzeResult> {
  return createProvider(config).analyze(ctx, opts)
}

export interface TestResult {
  ok: boolean
  message: string
}

/**
 * Cheapest possible connectivity check per provider:
 *  - http:      GET <base>/models (falls back to a 1-token chat request)
 *  - anthropic: GET <base>/v1/models
 *  - agent:     run the preset's `detect` command
 */
export async function testProvider(
  config: AiConfig,
  provider: AiProviderKind = config.provider
): Promise<TestResult> {
  try {
    if (provider === 'agent') {
      const { listAgentPresets } = await import('./agent')
      const rows = await listAgentPresets()
      const hit = rows.find((row) => row.preset.id === config.agent.presetId)
      if (!hit) return { ok: false, message: '没有找到这个 agent 预设。' }
      return hit.available
        ? { ok: true, message: `${hit.preset.label} 可用。` }
        : { ok: false, message: `没有检测到 ${hit.preset.label}，检查命令是否在 PATH 里。` }
    }
    if (provider === 'anthropic') {
      const { testAnthropic } = await import('./anthropic')
      const controller = new AbortController()
      const message = await testAnthropic(config, controller.signal)
      return { ok: true, message }
    }
    const key = await getApiKey('http')
    if (!key) return { ok: false, message: '还没有填写 API Key。' }
    if (!config.http.baseUrl.trim()) return { ok: false, message: '还没有填写接口地址。' }
    const link = linkAbort(new AbortController().signal, 15000)
    try {
      const base = config.http.baseUrl.replace(/\/+$/, '').replace(/\/chat\/completions$/, '')
      const response = await fetch(`${base}/models`, {
        headers: { Authorization: `Bearer ${key}` },
        signal: link.signal
      }).catch((error: unknown) => {
        throw new Error(error instanceof Error ? error.message : String(error))
      })
      if (response.ok) {
        const payload = (await response.json().catch(() => ({}))) as { data?: unknown[] }
        const count = Array.isArray(payload.data) ? payload.data.length : 0
        return { ok: true, message: `连接成功${count ? `，列出 ${count} 个模型` : ''}。` }
      }
      const text = await response.text().catch(() => '')
      // Some gateways do not expose /models; a 404 still proves the host answers.
      if (response.status === 404) {
        return { ok: true, message: '接口地址可以访问（该服务不提供 /models 列表）。' }
      }
      return { ok: false, message: httpErrorMessage(response.status, text) }
    } finally {
      link.dispose()
    }
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error)
    return { ok: false, message }
  }
}
