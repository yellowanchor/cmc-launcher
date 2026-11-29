import { useCallback, useEffect, useState } from 'react'
import type { ServerEntry } from '@shared/types'
import * as cmc from '../lib/api'

/** Latency pill: green / amber / red like PCL's multiplayer list. */
function latencyClass(ms: number | null): string {
  if (ms === null) return 'text-slate-500'
  if (ms < 80) return 'text-emerald-400'
  if (ms < 200) return 'text-amber-400'
  return 'text-orange-400'
}

function latencyText(ms: number | null | undefined): string {
  if (ms === undefined) return '未测'
  if (ms === null) return '无响应'
  return `${ms} ms`
}

/**
 * PCL-style server list editor for one version.
 *
 * Reads and writes `servers.dat` (NBT) in the version's game folder, so entries
 * added here show up in Minecraft's 多人游戏 screen and vice versa. The latency
 * badge is a plain TCP probe of the same address.
 */
export default function ServerListCard({
  versionId,
  onError,
  autoJoinServer = '',
  onAutoJoinServer
}: {
  versionId: string
  onError: (message: string | null) => void
  /** 启动时直接进入的服务器（`host` 或 `host:port`），空串表示不自动进入。 */
  autoJoinServer?: string
  onAutoJoinServer?: (value: string) => void
}): React.JSX.Element {
  const [servers, setServers] = useState<ServerEntry[]>([])
  const [pings, setPings] = useState<Record<string, number | null>>({})
  const [name, setName] = useState('')
  const [ip, setIp] = useState('')
  const [busy, setBusy] = useState(false)

  const ping = useCallback(async (list: ServerEntry[]) => {
    const result: Record<string, number | null> = {}
    await Promise.all(
      list.map(async (server) => {
        try {
          const value = await cmc.pingServer(server.ip)
          result[server.ip] = value.ms
        } catch {
          result[server.ip] = null
        }
      })
    )
    setPings(result)
  }, [])

  const reload = useCallback(async () => {
    try {
      const list = await cmc.readServers(versionId)
      setServers(list)
      // Probing every server on entry would mostly show timeouts for offline
      // hosts, so the first paint stays neutral and the user asks for a test.
      setPings({})
    } catch (error) {
      onError(String(error))
    }
  }, [versionId, onError])

  useEffect(() => {
    void reload()
  }, [reload])

  const persist = useCallback(
    async (next: ServerEntry[]) => {
      setBusy(true)
      try {
        const saved = await cmc.writeServers(versionId, next)
        setServers(saved)
        onError(null)
        void ping(saved)
      } catch (error) {
        onError(String(error))
      } finally {
        setBusy(false)
      }
    },
    [versionId, onError, ping]
  )

  const add = (): void => {
    const trimmedIp = ip.trim()
    if (!trimmedIp) {
      onError('先填服务器地址，例如 play.example.com 或 127.0.0.1:25565')
      return
    }
    const entry: ServerEntry = { name: name.trim() || trimmedIp, ip: trimmedIp }
    if (servers.some((server) => server.ip.toLowerCase() === trimmedIp.toLowerCase())) {
      onError('这个地址已经在列表里了')
      return
    }
    void persist([...servers, entry]).then(() => {
      setName('')
      setIp('')
    })
  }

  const remove = (target: ServerEntry): void => {
    void persist(servers.filter((server) => server !== target))
  }

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex items-center justify-between">
        <h2 className="text-sm font-semibold text-slate-200">
          服务器 <span className="text-[11px] text-slate-500">({servers.length})</span>
        </h2>
        <button
          className="rounded-lg border border-ink-600 px-3 py-1 text-[11px] text-slate-300 transition hover:border-accent-dim hover:text-accent disabled:opacity-50"
          disabled={busy || servers.length === 0}
          onClick={() => void ping(servers)}
        >
          测速
        </button>
      </div>

      <div className="mb-3 grid grid-cols-1 gap-2 sm:grid-cols-2">
        <label className="block">
          <span className="mb-1 block text-[11px] text-slate-400">登录方式</span>
          <select
            disabled
            value="offline"
            className="w-full rounded-lg border border-ink-600 bg-ink-850 px-2.5 py-1.5 text-[12px] text-slate-300 outline-none disabled:opacity-70"
          >
            <option value="offline">离线登录</option>
          </select>
        </label>
        <label className="block">
          <span className="mb-1 block text-[11px] text-slate-400">自动进入服务器</span>
          <input
            defaultValue={autoJoinServer}
            onBlur={(event) => onAutoJoinServer?.(event.target.value.trim())}
            placeholder="play.example.com"
            className="w-full rounded-lg border border-ink-600 bg-ink-850 px-2.5 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
          />
        </label>
      </div>

      {servers.length === 0 ? (
        <p className="mb-3 text-[11px] text-slate-500">
          还没有服务器。填好名称和地址后点「添加」，进游戏打开「多人游戏」就能看到这一条。
        </p>
      ) : (
        <ul className="mb-3 max-h-56 space-y-1 overflow-y-auto pr-1">
          {servers.map((server) => (
            <li
              key={`${server.ip}-${server.name}`}
              className="flex items-center gap-2 rounded-lg border border-ink-800 bg-ink-850/60 px-2.5 py-1.5"
            >
              <span className="min-w-0 flex-1 truncate text-[12px] text-slate-200" title={server.name}>
                {server.name}
              </span>
              <span className="min-w-0 flex-1 truncate text-[11px] text-slate-500" title={server.ip}>
                {server.ip}
              </span>
              <span className={`w-16 shrink-0 text-right text-[11px] ${latencyClass(pings[server.ip] ?? null)}`}>
                {latencyText(pings[server.ip])}
              </span>
              <button
                className="shrink-0 text-[11px] text-slate-500 transition hover:text-red-400"
                onClick={() => remove(server)}
                title="从 servers.dat 中删除"
              >
                删除
              </button>
            </li>
          ))}
        </ul>
      )}

      <div className="flex flex-wrap items-center gap-2">
        <input
          value={name}
          onChange={(event) => setName(event.target.value)}
          placeholder="名称（可留空）"
          className="w-36 rounded-lg border border-ink-600 bg-ink-850 px-2.5 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
        />
        <input
          value={ip}
          onChange={(event) => setIp(event.target.value)}
          onKeyDown={(event) => {
            if (event.key === 'Enter') add()
          }}
          placeholder="地址，如 play.example.com:25565"
          className="min-w-0 flex-1 rounded-lg border border-ink-600 bg-ink-850 px-2.5 py-1.5 text-[12px] text-slate-100 outline-none focus:border-accent-dim"
        />
        <button
          className="rounded-lg bg-accent px-3 py-1.5 text-[11px] font-medium text-ink-950 transition hover:bg-accent/90 disabled:opacity-50"
          disabled={busy}
          onClick={add}
        >
          添加
        </button>
      </div>
      <p className="mt-2 text-[10px] text-slate-600">
        写入版本游戏目录的 servers.dat（首次修改会留一份 servers.dat.bak），与 PCL / 游戏内列表互通。
      </p>
    </div>
  )
}
