import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import * as cmc from './lib/api'
import type { Instance, JavaCandidate, LaunchStateView, LogLine, Progress, VersionSummary } from './lib/api'

const LS_USER = 'cmc.username'

export default function App(): React.JSX.Element {
  const [versions, setVersions] = useState<VersionSummary[]>([])
  const [instances, setInstances] = useState<Instance[]>([])
  const [selected, setSelected] = useState('')
  const [username, setUsername] = useState(() => localStorage.getItem(LS_USER) ?? 'Steve')
  const [progress, setProgress] = useState<Progress | null>(null)
  const [logs, setLogs] = useState<LogLine[]>([])
  const [launch, setLaunch] = useState<LaunchStateView>({ status: 'idle' })
  const [busy, setBusy] = useState<null | 'install' | 'launch'>(null)
  const [error, setError] = useState<string | null>(null)
  const [dataRoot, setDataRoot] = useState('')
  const [javas, setJavas] = useState<JavaCandidate[]>([])
  const [snapshots, setSnapshots] = useState(false)
  const logRef = useRef<HTMLDivElement>(null)

  const refreshInstances = useCallback(async () => {
    try {
      setInstances(await cmc.instances.list())
    } catch {
      /* listed instances are optional at boot */
    }
  }, [])

  // Java runtimes change while the launcher is open (scan on demand, auto-download).
  const refreshJavas = useCallback(async (force = false) => {
    try {
      setJavas(await cmc.javaList(force))
    } catch {
      /* java scan is best effort */
    }
  }, [])

  useEffect(() => {
    void (async () => {
      try {
        setDataRoot((await cmc.appInfo()).dataRoot)
      } catch {
        /* ignore */
      }
      try {
        setVersions(await cmc.versions(false))
      } catch (e) {
        setError(errText(e))
      }
      await refreshInstances()
      await refreshJavas()
    })()
  }, [refreshInstances, refreshJavas])

  useEffect(() => {
    const offProgress = cmc.on.progress((p) => setProgress(p))
    const offLog = cmc.on.log((line) => setLogs((prev) => [...prev.slice(-900), line]))
    const offLaunch = cmc.on.launch((state) => {
      setLaunch(state)
      // "preparing" is emitted right before Java is ensured, so re-scan afterwards.
      if (state.status === 'preparing' || state.status === 'running') void refreshJavas(true)
    })
    return () => {
      offProgress()
      offLog()
      offLaunch()
    }
  }, [refreshJavas])

  useEffect(() => {
    logRef.current?.scrollTo({ top: logRef.current.scrollHeight })
  }, [logs])

  const latestRelease = useMemo(() => versions.find((v) => v.type === 'release')?.id ?? '', [versions])
  useEffect(() => {
    if (!selected && latestRelease) setSelected(latestRelease)
  }, [latestRelease, selected])

  const existing = useMemo(() => instances.find((i) => i.mcVersion === selected), [instances, selected])
  const bestJavaMajor = javas.reduce((max, j) => Math.max(max, j.major), 0)
  const running = launch.status === 'running'
  const percent = progress && progress.total > 0 ? Math.min(100, (progress.done / progress.total) * 100) : 0

  const onInstall = useCallback(async () => {
    if (!selected) return
    setError(null)
    setBusy('install')
    try {
      await cmc.installVanilla(selected)
      await refreshInstances()
    } catch (e) {
      setError(errText(e))
    } finally {
      setBusy(null)
    }
  }, [refreshInstances, selected])
  const onPlay = useCallback(async () => {
    if (!selected) return
    setError(null)
    localStorage.setItem(LS_USER, username)
    setBusy('launch')
    try {
      let target = instances.find((i) => i.mcVersion === selected)
      if (!target) {
        target = await cmc.instances.create(selected, selected)
        await refreshInstances()
      }
      await cmc.launch.start({ instanceId: target.id, versionId: selected, username })
    } catch (e) {
      setError(errText(e))
    } finally {
      setBusy(null)
    }
  }, [instances, refreshInstances, selected, username])

  const toggleSnapshots = useCallback(async () => {
    const next = !snapshots
    setSnapshots(next)
    try {
      setVersions(await cmc.versions(next))
    } catch (e) {
      setError(errText(e))
    }
  }, [snapshots])

  return (
    <div className="flex h-full flex-col">
      <header className="flex items-center justify-between border-b border-ink-700 px-5 py-3">
        <div className="flex items-baseline gap-3">
          <span className="text-xl font-bold tracking-wide text-accent">CMC</span>
          <span className="text-xs text-slate-400">Cloud Minecraft Launcher</span>
        </div>
        <button
          className="max-w-[560px] truncate text-[11px] text-slate-500 hover:text-slate-300"
          title={dataRoot}
          onClick={() => void cmc.openFolder('root')}
        >
          数据目录：{dataRoot || '…'}
        </button>
      </header>

      <main className="grid flex-1 grid-cols-[minmax(0,1fr)_minmax(0,1.2fr)] gap-4 overflow-hidden p-4">
        <section className="flex flex-col gap-3 overflow-y-auto pr-1">
          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <div className="mb-3 flex items-center justify-between">
              <h2 className="text-sm font-semibold text-slate-200">游戏版本</h2>
              <label className="flex items-center gap-1 text-[11px] text-slate-400">
                <input type="checkbox" checked={snapshots} onChange={() => void toggleSnapshots()} />
                含快照
              </label>
            </div>
            <select
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
              value={selected}
              onChange={(e) => setSelected(e.target.value)}
            >
              {versions.length === 0 && <option value="">正在获取版本列表…</option>}
              {versions.map((v) => (
                <option key={v.id} value={v.id}>
                  {v.id}
                  {v.type !== 'release' ? ` (${v.type})` : ''}
                </option>
              ))}
            </select>
            <div className="mt-4 flex items-center gap-3">
              <button
                disabled={!selected || busy === 'install'}
                onClick={() => void onInstall()}
                className="rounded-lg border border-ink-600 px-3 py-1.5 text-xs text-slate-200 transition hover:border-accent-dim hover:text-accent disabled:cursor-not-allowed disabled:opacity-40"
              >
                {busy === 'install' ? '下载中…' : '下载 / 校验文件'}
              </button>
              <span className="text-[11px] text-slate-500">
                {existing ? '实例已创建' : '首次启动会自动创建实例'}
              </span>
            </div>
          </div>

          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <h2 className="mb-3 text-sm font-semibold text-slate-200">离线登录</h2>
            <label className="mb-1 block text-[11px] text-slate-400">玩家名（3–16 位字母 / 数字 / 下划线）</label>
            <input
              value={username}
              onChange={(e) => setUsername(e.target.value)}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
              placeholder="Steve"
            />
            <div className="mt-4 flex items-center gap-3">
              {running ? (
                <button
                  onClick={() => void cmc.launch.stop()}
                  className="rounded-lg bg-rose-500/90 px-4 py-2 text-sm font-semibold text-white hover:bg-rose-500"
                >
                  结束游戏
                </button>
              ) : (
                <button
                  disabled={!selected || busy === 'launch'}
                  onClick={() => void onPlay()}
                  className="rounded-lg bg-accent px-4 py-2 text-sm font-semibold text-ink-950 transition hover:brightness-110 disabled:cursor-not-allowed disabled:opacity-40"
                >
                  {busy === 'launch' ? '启动中…' : '启动游戏'}
                </button>
              )}
              <span className="text-[11px] text-slate-500">
                {running
                  ? `运行中 (pid ${launch.pid ?? '?'})`
                  : launch.status === 'crashed'
                    ? (launch.exitMessage ?? '上次启动异常退出')
                    : bestJavaMajor > 0
                      ? `已检测到 Java ${bestJavaMajor}，版本不匹配时会自动下载`
                      : '未检测到 Java，将自动从国内镜像下载'}
              </span>
            </div>
          </div>

          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <h2 className="mb-2 text-sm font-semibold text-slate-200">进度</h2>
            <div className="h-2 w-full overflow-hidden rounded-full bg-ink-800">
              <div className="h-full rounded-full bg-accent transition-all" style={{ width: `${percent}%` }} />
            </div>
            <div className="mt-2 flex justify-between text-[11px] text-slate-400">
              <span className="truncate">{progress?.current ?? '空闲'}</span>
              <span>{progress ? `${progress.done}/${progress.total}` : ''}</span>
            </div>
          </div>

          {error && (
            <div className="rounded-lg border border-rose-500/40 bg-rose-500/10 px-3 py-2 text-xs text-rose-300">
              {error}
            </div>
          )}
        </section>

        <section className="flex min-h-0 flex-col rounded-xl border border-ink-700 bg-ink-900">
          <div className="flex items-center justify-between border-b border-ink-700 px-4 py-2">
            <h2 className="text-sm font-semibold text-slate-200">运行日志</h2>
            <button className="text-[11px] text-slate-500 hover:text-slate-300" onClick={() => setLogs([])}>
              清空
            </button>
          </div>
          <div ref={logRef} className="flex-1 overflow-y-auto px-4 py-2 font-mono text-[11.5px] leading-relaxed">
            {logs.length === 0 && <p className="text-slate-600">等待操作…</p>}
            {logs.map((line, i) => (
              <div key={i} className={line.stream === 'stderr' ? 'text-amber-300' : 'text-slate-300'}>
                <span className="mr-2 text-slate-600">{line.time?.slice(11, 19)}</span>
                {line.text}
              </div>
            ))}
          </div>
        </section>
      </main>
    </div>
  )
}

function errText(error: unknown): string {
  return error instanceof Error ? error.message : String(error)
}
