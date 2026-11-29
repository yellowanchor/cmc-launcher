import { useCallback, useEffect, useState } from 'react'
import {
  AI_ENDPOINTS,
  ANTHROPIC_MODELS,
  matchEndpoint,
  type AiConfig,
  type AiConfigView,
  type AiEndpoint
} from '@shared/ai'
import * as cmc from '../lib/api'
import { AiContextPreview } from './AiContextPreview'
import { IconCheck, IconCross } from './Icons'

interface Props {
  versionId?: string
  onError: (message: string | null) => void
  onReportsChanged: () => void
}

type Provider = 'http' | 'anthropic' | 'agent'

const PROVIDER_LABELS: Record<Provider, string> = {
  http: '自定义接口（OpenAI 兼容）',
  anthropic: 'Anthropic',
  agent: '本地 agent'
}

const INCLUDE_ITEMS: { key: keyof AiConfig['include']; label: string }[] = [
  { key: 'launcherLog', label: '启动器日志（cmc-*.log）' },
  { key: 'gameStdout', label: '游戏 stdout' },
  { key: 'gameStderr', label: '游戏 stderr' },
  { key: 'latestLog', label: '游戏 latest.log' },
  { key: 'crashReport', label: '崩溃报告（crash-reports）' },
  { key: 'versionInfo', label: '版本设置（内存 / Java / 窗口 / 隔离）' },
  { key: 'mods', label: 'Mod 清单' },
  { key: 'systemInfo', label: '系统信息（系统 / Java / 内存）' }
]

/**
 * Optional AI crash analysis. Everything is off by default: nothing leaves the
 * machine until the player flips the switch and configures their own endpoint.
 */
export function AiSettingsCard({ versionId, onError, onReportsChanged }: Props): React.JSX.Element {
  const [view, setView] = useState<AiConfigView | null>(null)
  const [busy, setBusy] = useState<string | null>(null)
  const [status, setStatus] = useState<{ ok: boolean; message: string } | null>(null)
  const [keyInput, setKeyInput] = useState('')
  const [showAdvanced, setShowAdvanced] = useState(false)
  const [preview, setPreview] = useState<cmc.AiPreview | null>(null)

  const reload = useCallback(async () => {
    try {
      setView(await cmc.ai.config())
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }, [onError])

  useEffect(() => {
    void reload()
  }, [reload])

  const config = view?.config

  const save = useCallback(
    async (patch: { config?: Partial<AiConfig>; keys?: { http?: string; anthropic?: string } }) => {
      if (!config) return
      setBusy('save')
      try {
        const next = await cmc.ai.save({
          config: patch.config ? { ...config, ...patch.config } : undefined,
          keys: patch.keys
        })
        setView(next)
        setStatus(null)
        onReportsChanged()
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      } finally {
        setBusy(null)
      }
    },
    [config, onError, onReportsChanged]
  )

  const runTest = useCallback(
    async (provider: Provider) => {
      setBusy('test')
      try {
        const result = await cmc.ai.test(provider)
        setStatus(result)
      } finally {
        setBusy(null)
      }
    },
    []
  )

  const openPreview = useCallback(async () => {
    setBusy('preview')
    try {
      setPreview(await cmc.ai.preview(versionId ?? ''))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(null)
    }
  }, [onError, versionId])

  const provider = (config?.provider ?? 'http') as Provider
  const preset = view?.presets.find((item) => item.id === config?.agent.presetId) ?? null
  const approved = config ? config.approvedPresets.includes(config.agent.presetId) : false
  /** Which vendor row the saved base URL belongs to (used by the dropdown). */
  const httpEndpoint: AiEndpoint = matchEndpoint(config?.http.baseUrl ?? '')

  return (
    <div className="card space-y-3">
      <div className="flex items-start justify-between gap-3">
        <div>
          <h3 className="text-sm font-semibold text-ink-100">AI 崩溃分析（可选）</h3>
          <p className="mt-1 text-xs text-ink-400">
            默认关闭。开启后崩溃时会把下面勾选的日志整理成一份上下文，交给你自己配置的接口或本地 agent 分析。
            启动器不内置任何 API，也不会上传到我们自己的服务器。
          </p>
        </div>
        <span className={`shrink-0 rounded-full px-2 py-0.5 text-xs ${config?.enabled ? 'bg-accent/15 text-accent' : 'bg-ink-800 text-ink-400'}`}>
          {config?.enabled ? '已开启' : '已关闭'}
        </span>
      </div>

      <label className="flex items-center gap-2 text-xs text-ink-300">
        <input
          type="checkbox"
          checked={config?.enabled ?? false}
          onChange={(event) => void save({ config: { enabled: event.target.checked } })}
        />
        启用 AI 分析
      </label>
      <label className={`flex items-center gap-2 text-xs ${config?.enabled ? 'text-ink-300' : 'text-ink-500'}`}>
        <input
          type="checkbox"
          disabled={!config?.enabled}
          checked={config?.autoAnalyze ?? false}
          onChange={(event) => void save({ config: { autoAnalyze: event.target.checked } })}
        />
        崩溃后自动分析（不弹窗，报告存到 CMC/ai/reports）
      </label>

      <div className={`space-y-3 ${config?.enabled ? '' : 'pointer-events-none opacity-50'}`}>
        <div>
          <p className="mb-1.5 text-xs text-ink-400">提供方</p>
          <div className="flex flex-wrap gap-2">
            {(Object.keys(PROVIDER_LABELS) as Provider[]).map((item) => (
              <button
                key={item}
                type="button"
                onClick={() => void save({ config: { provider: item } })}
                className={`rounded-md border px-3 py-1.5 text-xs ${
                  provider === item
                    ? 'border-accent-dim bg-ink-800 text-accent'
                    : 'border-ink-700 text-ink-300 hover:border-ink-500'
                }`}
              >
                {PROVIDER_LABELS[item]}
              </button>
            ))}
          </div>
        </div>

        {provider === 'http' && config ? (
          <div className="space-y-2">
            <Field label="服务商">
              <select
                className="input"
                value={httpEndpoint.id}
                onChange={(event) => {
                  const next = AI_ENDPOINTS.find((item) => item.id === event.target.value)
                  if (!next) return
                  if (next.baseUrl === '') {
                    // "自定义" keeps whatever the player already typed.
                    void save({ config: { http: { ...config.http } } })
                    return
                  }
                  void save({
                    config: {
                      http: { ...config.http, baseUrl: next.baseUrl, model: next.models[0] ?? config.http.model }
                    }
                  })
                }}
              >
                {AI_ENDPOINTS.map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.label}
                  </option>
                ))}
              </select>
            </Field>
            {httpEndpoint.note ? (
              <p className="text-[11px] text-ink-500">{httpEndpoint.note}</p>
            ) : null}
            <Field label="接口地址（Base URL）">
              <input
                className="input"
                value={config.http.baseUrl}
                placeholder="https://api.openai.com/v1"
                onChange={(event) => void save({ config: { http: { ...config.http, baseUrl: event.target.value } } })}
              />
            </Field>
            <Field label="模型">
              {httpEndpoint.models.length > 0 ? (
                <div className="space-y-2">
                  <select
                    className="input"
                    value={httpEndpoint.models.includes(config.http.model) ? config.http.model : '__custom'}
                    onChange={(event) => {
                      if (event.target.value === '__custom') return
                      void save({ config: { http: { ...config.http, model: event.target.value } } })
                    }}
                  >
                    {httpEndpoint.models.map((model) => (
                      <option key={model} value={model}>
                        {model}
                      </option>
                    ))}
                    <option value="__custom">自定义模型名…</option>
                  </select>
                  {!httpEndpoint.models.includes(config.http.model) ? (
                    <input
                      className="input"
                      value={config.http.model}
                      placeholder="填服务商文档里的模型名"
                      onChange={(event) =>
                        void save({ config: { http: { ...config.http, model: event.target.value } } })
                      }
                    />
                  ) : null}
                </div>
              ) : (
                <input
                  className="input"
                  value={config.http.model}
                  placeholder="gpt-4o-mini / deepseek-chat / …"
                  onChange={(event) => void save({ config: { http: { ...config.http, model: event.target.value } } })}
                />
              )}
            </Field>
            <Field label={`API Key${view?.keys.http ? `（已保存 ${view.keys.http}）` : ''}`}>
              <div className="flex gap-2">
                <input
                  className="input"
                  type="password"
                  value={keyInput}
                  placeholder="sk-..."
                  onChange={(event) => setKeyInput(event.target.value)}
                />
                <button
                  type="button"
                  className="btn btn-primary"
                  disabled={busy === 'save'}
                  onClick={() => {
                    void save({ keys: { http: keyInput } }).then(() => setKeyInput(''))
                  }}
                >
                  保存
                </button>
                <button type="button" className="btn" disabled={busy === 'test'} onClick={() => void runTest('http')}>
                  测试
                </button>
              </div>
            </Field>
          </div>
        ) : null}

        {provider === 'anthropic' && config ? (
          <div className="space-y-2">
            <Field label="模型">
              <select
                className="input"
                value={ANTHROPIC_MODELS.includes(config.anthropic.model) ? config.anthropic.model : '__custom'}
                onChange={(event) => {
                  if (event.target.value === '__custom') return
                  void save({ config: { anthropic: { ...config.anthropic, model: event.target.value } } })
                }}
              >
                {ANTHROPIC_MODELS.map((model) => (
                  <option key={model} value={model}>
                    {model}
                  </option>
                ))}
                <option value="__custom">自定义模型名…</option>
              </select>
              {!ANTHROPIC_MODELS.includes(config.anthropic.model) ? (
                <input
                  className="input mt-2"
                  value={config.anthropic.model}
                  placeholder="claude-…"
                  onChange={(event) =>
                    void save({ config: { anthropic: { ...config.anthropic, model: event.target.value } } })
                  }
                />
              ) : null}
            </Field>
            <Field label={`API Key${view?.keys.anthropic ? `（已保存 ${view.keys.anthropic}）` : ''}`}>
              <div className="flex gap-2">
                <input
                  className="input"
                  type="password"
                  value={keyInput}
                  placeholder="sk-ant-..."
                  onChange={(event) => setKeyInput(event.target.value)}
                />
                <button
                  type="button"
                  className="btn btn-primary"
                  disabled={busy === 'save'}
                  onClick={() => {
                    void save({ keys: { anthropic: keyInput } }).then(() => setKeyInput(''))
                  }}
                >
                  保存
                </button>
                <button
                  type="button"
                  className="btn"
                  disabled={busy === 'test'}
                  onClick={() => void runTest('anthropic')}
                >
                  测试
                </button>
              </div>
            </Field>
          </div>
        ) : null}

        {provider === 'agent' && config ? (
          <div className="space-y-2">
            <Field label="本地 agent 预设">
              <select
                className="input"
                value={config.agent.presetId}
                onChange={(event) => void save({ config: { agent: { ...config.agent, presetId: event.target.value } } })}
              >
                <option value="">（未选择）</option>
                {(view?.presets ?? []).map((item) => (
                  <option key={item.id} value={item.id}>
                    {item.label}
                    {item.available ? '' : '（未检测到）'}
                  </option>
                ))}
              </select>
            </Field>
            <p className="rounded-md border border-ink-700 bg-ink-900/60 px-2 py-1.5 text-[11px] text-ink-400">
              实际执行：<code className="text-ink-200">{preset?.command.join(' ') ?? '（未选择预设）'}</code>
              {preset?.notes ? <span className="ml-1 text-ink-500">— {preset.notes}</span> : null}
            </p>
            <label className="flex items-start gap-2 text-xs text-ink-300">
              <input
                type="checkbox"
                className="mt-0.5"
                checked={approved}
                onChange={(event) => {
                  if (!config.agent.presetId) return
                  const list = new Set(config.approvedPresets)
                  if (event.target.checked) list.add(config.agent.presetId)
                  else list.delete(config.agent.presetId)
                  void save({ config: { approvedPresets: [...list] } })
                }}
              />
              <span>
                我已了解风险：本地 agent 会以当前权限运行这个命令，并能读写项目文件。
                <span className="text-ink-500">（新增预设需要在 CMC/ai/agents 里放 JSON 或修改已有文件）</span>
              </span>
            </label>
            <button type="button" className="btn" disabled={busy === 'test'} onClick={() => void runTest('agent')}>
              检测命令
            </button>
          </div>
        ) : null}

        {status ? (
          <p
            className={`flex items-center gap-1.5 text-xs ${status.ok ? 'text-accent' : 'text-red-400'}`}
          >
            {status.ok ? <IconCheck className="h-3.5 w-3.5" /> : <IconCross className="h-3.5 w-3.5" />}
            {status.message}
          </p>
        ) : null}

        <div>
          <p className="mb-1.5 text-xs text-ink-400">随请求发送的内容</p>
          <div className="grid grid-cols-1 gap-1 sm:grid-cols-2">
            {INCLUDE_ITEMS.map((item) => (
              <label key={item.key} className="flex items-center gap-2 text-xs text-ink-300">
                <input
                  type="checkbox"
                  checked={config?.include[item.key] ?? true}
                  onChange={(event) =>
                    void save({
                      config: { include: { ...(config?.include ?? {}), [item.key]: event.target.checked } as AiConfig['include'] }
                    })
                  }
                />
                {item.label}
              </label>
            ))}
          </div>
          <Field label="上下文体积上限（KB）">
            <input
              className="input"
              type="number"
              min={8}
              max={1024}
              value={config?.maxTotalKB ?? 96}
              onChange={(event) => void save({ config: { maxTotalKB: Number(event.target.value) } })}
            />
          </Field>
        </div>

        <div className="flex flex-wrap gap-2">
          <button type="button" className="btn" disabled={busy === 'preview'} onClick={() => void openPreview()}>
            预览将要发送的内容
          </button>
          <button
            type="button"
            className="btn"
            onClick={() => {
              void cmc.ai.openReports().catch((error: unknown) =>
                onError(error instanceof Error ? error.message : String(error))
              )
            }}
          >
            打开报告文件夹
          </button>
          <button type="button" className="btn" onClick={() => setShowAdvanced((value) => !value)}>
            {showAdvanced ? '收起高级' : '高级'}
          </button>
        </div>

        {showAdvanced && config ? (
          <div className="space-y-2 rounded-md border border-ink-700 bg-ink-900/40 p-2">
            <Field label="超时（毫秒）">
              <input
                className="input"
                type="number"
                value={config.http.timeoutMs}
                onChange={(event) => void save({ config: { http: { ...config.http, timeoutMs: Number(event.target.value) } } })}
              />
            </Field>
            <Field label="max_tokens">
              <input
                className="input"
                type="number"
                value={config.http.maxOutputTokens}
                onChange={(event) =>
                  void save({ config: { http: { ...config.http, maxOutputTokens: Number(event.target.value) } } })
                }
              />
            </Field>
            <Field label="extraBody（JSON，合并进请求体，可留空）">
              <textarea
                className="input h-20 font-mono text-[11px]"
                value={config.http.extraBody}
                placeholder='{"thinking":{"type":"disabled"}}'
                onChange={(event) => void save({ config: { http: { ...config.http, extraBody: event.target.value } } })}
              />
            </Field>
          </div>
        ) : null}
      </div>

      {preview ? (
        <AiContextPreview
          json={preview.json}
          bytes={preview.bytes}
          notes={preview.notes}
          onClose={() => setPreview(null)}
        />
      ) : null}
    </div>
  )
}

function Field({ label, children }: { label: string; children: React.ReactNode }): React.JSX.Element {
  return (
    <label className="block space-y-1">
      <span className="text-xs text-ink-400">{label}</span>
      {children}
    </label>
  )
}
