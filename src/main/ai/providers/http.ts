import type { AiConfig, CrashContext } from '@shared/ai'
import { getApiKey } from '../config'
import type { AiProvider, AnalyzeOptions, AnalyzeResult } from '../provider'
import {
  buildUserMessage,
  consumeSse,
  httpErrorMessage,
  linkAbort,
  systemPrompt
} from '../provider'

interface ChatMessage {
  role: 'system' | 'user' | 'assistant'
  content: string
}

interface ChatCompletion {
  choices?: { message?: { content?: string }; delta?: { content?: string } }[]
  usage?: { prompt_tokens?: number; completion_tokens?: number }
}

function joinUrl(base: string, path: string): string {
  const trimmed = base.replace(/\/+$/, '')
  // Accept both `.../v1` and the full `.../chat/completions` form users paste.
  if (trimmed.endsWith('/chat/completions')) {
    return path === 'chat/completions' ? trimmed : trimmed.replace(/\/chat\/completions$/, `/${path}`)
  }
  return `${trimmed}/${path}`
}

function parseExtraBody(raw: string): Record<string, unknown> {
  if (!raw.trim()) return {}
  try {
    const parsed = JSON.parse(raw) as unknown
    return parsed && typeof parsed === 'object' ? (parsed as Record<string, unknown>) : {}
  } catch {
    return {}
  }
}

/**
 * OpenAI-compatible chat provider. Works with OpenAI, DeepSeek, Moonshot,
 * 智谱, SiliconFlow, Ollama (`/v1`), LM Studio, vLLM and any gateway that speaks
 * the same protocol; the player only supplies base URL, model and key.
 */
export class HttpProvider implements AiProvider {
  readonly kind = 'http' as const

  constructor(private readonly config: AiConfig) {}

  async analyze(ctx: CrashContext, opts: AnalyzeOptions): Promise<AnalyzeResult> {
    const key = await getApiKey('http')
    if (!key) throw new Error('还没有填写 API Key（设置 → AI 分析）。')
    const { http } = this.config
    if (!http.baseUrl.trim()) throw new Error('还没有填写接口地址（Base URL）。')
    if (!http.model.trim()) throw new Error('还没有填写模型名。')

    const messages: ChatMessage[] = [
      { role: 'system', content: systemPrompt() },
      { role: 'user', content: buildUserMessage(ctx) }
    ]
    const body: Record<string, unknown> = {
      model: http.model,
      messages,
      temperature: http.temperature,
      max_tokens: http.maxOutputTokens,
      stream: http.stream,
      ...parseExtraBody(http.extraBody)
    }

    const link = linkAbort(opts.signal, http.timeoutMs)
    try {
      const response = await fetch(joinUrl(http.baseUrl, 'chat/completions'), {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          Authorization: `Bearer ${key}`
        },
        body: JSON.stringify(body),
        signal: link.signal
      }).catch((error: unknown) => {
        throw new Error(friendlyFetchError(error))
      })

      if (!response.ok) {
        const text = await response.text().catch(() => '')
        throw new Error(httpErrorMessage(response.status, text))
      }

      if (http.stream && response.body) {
        let text = ''
        await consumeSse(
          response.body,
          (delta) => {
            text += delta
            opts.onChunk?.(delta)
          },
          (payload) => (payload as ChatCompletion).choices?.[0]?.delta?.content ?? ''
        )
        if (!text.trim()) throw new Error('接口返回了空内容，请检查模型名是否支持 chat/completions。')
        return { text }
      }

      const payload = (await response.json()) as ChatCompletion
      const text = payload.choices?.[0]?.message?.content ?? ''
      if (!text.trim()) throw new Error('接口返回了空内容，请检查模型名是否支持 chat/completions。')
      opts.onChunk?.(text)
      return {
        text,
        usage: {
          inputTokens: payload.usage?.prompt_tokens,
          outputTokens: payload.usage?.completion_tokens
        }
      }
    } finally {
      link.dispose()
    }
  }
}

function friendlyFetchError(error: unknown): string {
  const message = error instanceof Error ? error.message : String(error)
  if (/abort/i.test(message)) return '请求被取消或超时。'
  if (/ENOTFOUND|EAI_AGAIN/i.test(message)) return '域名解析失败，检查网络或代理。'
  if (/ECONNREFUSED/i.test(message)) return '连接被拒绝，接口地址可能不对或服务未启动。'
  return `请求失败：${message}`
}
