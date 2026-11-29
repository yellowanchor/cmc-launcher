import type { AiConfig, CrashContext } from '@shared/ai'
import { getApiKey } from '../config'
import type { AiProvider, AnalyzeOptions, AnalyzeResult } from '../provider'
import { buildUserMessage, httpErrorMessage, linkAbort, systemPrompt } from '../provider'

interface AnthropicMessageResponse {
  content?: { type: string; text?: string }[]
  usage?: { input_tokens?: number; output_tokens?: number }
}

interface AnthropicStreamEvent {
  type?: string
  delta?: { type?: string; text?: string }
}

function joinUrl(base: string, path: string): string {
  const trimmed = base.replace(/\/+$/, '')
  return trimmed.endsWith('/v1') ? `${trimmed}/${path}` : `${trimmed}/v1/${path}`
}

/**
 * Anthropic Messages API. Kept separate from the OpenAI-compatible provider
 * because the request shape (system field, content blocks, x-api-key header)
 * and the streaming event names differ.
 */
export class AnthropicProvider implements AiProvider {
  readonly kind = 'anthropic' as const

  constructor(private readonly config: AiConfig) {}

  async analyze(ctx: CrashContext, opts: AnalyzeOptions): Promise<AnalyzeResult> {
    const key = await getApiKey('anthropic')
    if (!key) throw new Error('还没有填写 API Key（设置 → AI 分析 → Anthropic）。')
    const { anthropic } = this.config
    if (!anthropic.model.trim()) throw new Error('还没有填写模型名。')

    const link = linkAbort(opts.signal, anthropic.timeoutMs)
    try {
      const response = await fetch(joinUrl(anthropic.baseUrl, 'messages'), {
        method: 'POST',
        headers: {
          'Content-Type': 'application/json',
          'x-api-key': key,
          'anthropic-version': '2023-06-01'
        },
        body: JSON.stringify({
          model: anthropic.model,
          max_tokens: anthropic.maxOutputTokens,
          system: systemPrompt(),
          stream: true,
          messages: [{ role: 'user', content: buildUserMessage(ctx) }]
        }),
        signal: link.signal
      })

      if (!response.ok) {
        const text = await response.text().catch(() => '')
        throw new Error(httpErrorMessage(response.status, text))
      }
      if (!response.body) throw new Error('接口没有返回内容。')

      const reader = response.body.getReader()
      const decoder = new TextDecoder()
      let buffer = ''
      let text = ''
      for (;;) {
        const { done, value } = await reader.read()
        if (done) break
        buffer += decoder.decode(value, { stream: true })
        let index = buffer.indexOf('\n')
        while (index >= 0) {
          const line = buffer.slice(0, index).trim()
          buffer = buffer.slice(index + 1)
          if (line.startsWith('data:')) {
            const payload = line.slice(5).trim()
            if (payload && payload !== '[DONE]') {
              try {
                const event = JSON.parse(payload) as AnthropicStreamEvent
                if (event.type === 'content_block_delta' && event.delta?.text) {
                  text += event.delta.text
                  opts.onChunk?.(event.delta.text)
                }
              } catch {
                // Ignore partial frames and ping events.
              }
            }
          }
          index = buffer.indexOf('\n')
        }
      }
      if (!text.trim()) throw new Error('接口返回了空内容，请检查模型名是否可用。')
      return { text }
    } finally {
      link.dispose()
    }
  }
}

/** Used by `testProvider`: list models with the stored key. */
export async function testAnthropic(config: AiConfig, signal: AbortSignal): Promise<string> {
  const key = await getApiKey('anthropic')
  if (!key) throw new Error('还没有填写 API Key。')
  const link = linkAbort(signal, Math.min(15000, config.anthropic.timeoutMs))
  try {
    const response = await fetch(joinUrl(config.anthropic.baseUrl, 'models'), {
      headers: { 'x-api-key': key, 'anthropic-version': '2023-06-01' },
      signal: link.signal
    })
    if (!response.ok) {
      const text = await response.text().catch(() => '')
      throw new Error(httpErrorMessage(response.status, text))
    }
    const payload = (await response.json()) as AnthropicMessageResponse & {
      data?: { id?: string }[]
    }
    const count = payload.data?.length ?? 0
    return `连接成功，可用模型 ${count} 个。`
  } finally {
    link.dispose()
  }
}
