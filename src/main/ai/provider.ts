import type { AiProviderKind, CrashContext } from '@shared/ai'
import { buildFixedPrompt, buildSystemPrompt } from '@shared/ai'

/** Everything a provider needs: the packaged context and how it is rendered. */
export interface AnalyzeOptions {
  signal: AbortSignal
  onChunk?: (text: string) => void
  /** Where the context files live, so local agents can read them from disk. */
  paths: { contextJson: string; contextMd: string; reportDir: string }
}

export interface AnalyzeResult {
  text: string
  usage?: { inputTokens?: number; outputTokens?: number }
}

export interface AiProvider {
  kind: AiProviderKind
  analyze(ctx: CrashContext, opts: AnalyzeOptions): Promise<AnalyzeResult>
}

/** The user message every provider sends: raw JSON + the fixed prompt. */
export function buildUserMessage(ctx: CrashContext): string {
  return [
    '下面是 CMC 启动器导出的崩溃上下文（JSON）：',
    '',
    '```json',
    JSON.stringify(ctx, null, 2),
    '```',
    '',
    buildFixedPrompt(ctx)
  ].join('\n')
}

export function systemPrompt(): string {
  return buildSystemPrompt()
}

/** Link the caller's abort signal with a timeout, returning a cleanup handle. */
export function linkAbort(outer: AbortSignal, timeoutMs: number): {
  signal: AbortSignal
  dispose: () => void
} {
  const controller = new AbortController()
  const timer = setTimeout(() => controller.abort(new Error(`timeout ${timeoutMs}ms`)), timeoutMs)
  const forward = (): void => controller.abort(outer.reason)
  if (outer.aborted) controller.abort(outer.reason)
  else outer.addEventListener('abort', forward, { once: true })
  return {
    signal: controller.signal,
    dispose: () => {
      clearTimeout(timer)
      outer.removeEventListener('abort', forward)
    }
  }
}

/** Read an SSE body and return concatenated `data:` deltas. */
export async function consumeSse(
  body: ReadableStream<Uint8Array>,
  onText: (delta: string) => void,
  pick: (payload: unknown) => string
): Promise<void> {
  const reader = body.getReader()
  const decoder = new TextDecoder()
  let buffer = ''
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
        if (payload === '[DONE]') return
        try {
          const parsed = JSON.parse(payload) as unknown
          const delta = pick(parsed)
          if (delta) onText(delta)
        } catch {
          // Keep-alive comments and partial frames are ignored.
        }
      }
      index = buffer.indexOf('\n')
    }
  }
}

/** Friendly Chinese message for the usual HTTP failures. */
export function httpErrorMessage(status: number, body: string): string {
  const snippet = body.slice(0, 300).replace(/\s+/g, ' ').trim()
  if (status === 401 || status === 403) return `密钥无效或没有权限（HTTP ${status}）：${snippet}`
  if (status === 404) return `接口地址或模型名不对（HTTP 404）：${snippet}`
  if (status === 429) return `请求太频繁或额度用尽（HTTP 429）：${snippet}`
  return `接口返回 HTTP ${status}：${snippet}`
}
