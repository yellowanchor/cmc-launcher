import type { LoaderType, LoaderVersionInfo, VersionSummary } from '@shared/types'
import { defaultVersionName } from '@shared/loaders'
import { useEffect, useMemo, useRef, useState } from 'react'
import { builtinIconMap, fallbackIconUrl } from '../lib/builtinIcons'
import { IconCube } from './Icons'

/**
 * 原版游戏下载页 — the layout PCL uses: a "latest versions" card on top, then
 * collapsible buckets (正式版 / 预览版 / 远古版 / 愚人节…). Picking a version
 * expands the install options right below the list, which keeps the whole
 * flow on one screen instead of jumping between panels.
 */

interface Props {
  versions: VersionSummary[]
  target: string
  loaderType: string
  loaderLabels: Record<string, string>
  loaderList: LoaderVersionInfo[]
  selectedLoader: string
  versionName: string
  busy: boolean
  onPick: (id: string) => void
  onLoaderType: (value: string) => void
  onLoaderVersion: (value: string) => void
  onVersionName: (value: string) => void
  onInstall: () => void
}

interface Bucket {
  key: string
  label: string
  versions: VersionSummary[]
}

/** Mojang's standard snapshot ids look like `24w14a`; anything else that is not a
 * release or an old alpha/beta is an April-Fools / combat-test style build. */
const STANDARD_SNAPSHOT = /^\d{2}w\d{2}[a-z]$/

function bucketOf(version: VersionSummary): string {
  if (version.type === 'release') return 'release'
  if (version.type === 'old_beta' || version.type === 'old_alpha') return 'legacy'
  return STANDARD_SNAPSHOT.test(version.id) ? 'snapshot' : 'special'
}

const BUCKET_ORDER: Array<{ key: string; label: string }> = [
  { key: 'release', label: '正式版' },
  { key: 'snapshot', label: '预览版' },
  { key: 'legacy', label: '远古版' },
  { key: 'special', label: '愚人节 / 特殊版本' }
]

export function formatReleaseDate(iso: string): string {
  const date = new Date(iso)
  if (Number.isNaN(date.getTime())) return ''
  const pad = (value: number): string => String(value).padStart(2, '0')
  return `${date.getFullYear()}/${pad(date.getMonth() + 1)}/${pad(date.getDate())} ${pad(date.getHours())}:${pad(
    date.getMinutes()
  )}`
}

export function VanillaDownload({
  versions,
  target,
  loaderType,
  loaderLabels,
  loaderList,
  selectedLoader,
  versionName,
  busy,
  onPick,
  onLoaderType,
  onLoaderVersion,
  onVersionName,
  onInstall
}: Props): React.JSX.Element {
  const buckets = useMemo<Bucket[]>(() => {
    const grouped = new Map<string, VersionSummary[]>()
    for (const version of versions) {
      const key = bucketOf(version)
      const list = grouped.get(key)
      if (list) list.push(version)
      else grouped.set(key, [version])
    }
    return BUCKET_ORDER.filter((bucket) => (grouped.get(bucket.key)?.length ?? 0) > 0).map((bucket) => ({
      key: bucket.key,
      label: bucket.label,
      versions: grouped.get(bucket.key) ?? []
    }))
  }, [versions])

  const latestRelease = useMemo(() => versions.find((v) => v.type === 'release'), [versions])
  const latestSnapshot = useMemo(
    () => versions.find((v) => v.type !== 'release' && v.type !== 'old_beta' && v.type !== 'old_alpha'),
    [versions]
  )
  const picked = useMemo(() => versions.find((v) => v.id === target), [target, versions])

  // Picking a version should hand the user straight to the install card instead
  // of leaving it below the (possibly long) version list.
  const installRef = useRef<HTMLDivElement | null>(null)
  const wantsScroll = useRef(false)
  const pick = (id: string): void => {
    wantsScroll.current = true
    onPick(id)
  }
  useEffect(() => {
    if (!wantsScroll.current || !target) return
    wantsScroll.current = false
    installRef.current?.scrollIntoView({ behavior: 'smooth', block: 'end' })
  }, [target])

  // Preview the icon this install will get (vanilla = grass block, fabric = cloth …).
  const [iconMap, setIconMap] = useState<Record<string, string>>({})
  useEffect(() => {
    let alive = true
    void builtinIconMap().then((map) => {
      if (alive) setIconMap(map)
    })
    return () => {
      alive = false
    }
  }, [])
  const loaderIcon = fallbackIconUrl(loaderType, iconMap)

  // PCL-style default name shown before the user types anything (`26.3-Fabric 0.20.1`).
  const resolvedName = versionName.trim()
    ? versionName.trim()
    : defaultVersionName(target, loaderType as LoaderType, selectedLoader)

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto pr-1">
      {(latestRelease || latestSnapshot) && (
        <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
          <h2 className="mb-3 text-sm font-semibold text-slate-200">最新版本</h2>
          <div className="flex flex-col gap-2">
            {latestRelease && (
              <button
                onClick={() => pick(latestRelease.id)}
                className={`flex items-center gap-3 rounded-lg border px-3 py-2 text-left transition ${
                  target === latestRelease.id
                    ? 'border-accent-dim bg-ink-800'
                    : 'border-transparent hover:border-ink-600 hover:bg-ink-850'
                }`}
              >
                <IconCube className="h-7 w-7 text-emerald-400" />
                <span className="min-w-0">
                  <span className="block truncate text-sm text-slate-100">{latestRelease.id}</span>
                  <span className="block text-[11px] text-slate-500">
                    最新正式版，发布于 {formatReleaseDate(latestRelease.releaseTime)}
                  </span>
                </span>
              </button>
            )}
            {latestSnapshot && (
              <button
                onClick={() => pick(latestSnapshot.id)}
                className={`flex items-center gap-3 rounded-lg border px-3 py-2 text-left transition ${
                  target === latestSnapshot.id
                    ? 'border-accent-dim bg-ink-800'
                    : 'border-transparent hover:border-ink-600 hover:bg-ink-850'
                }`}
              >
                <IconCube className="h-7 w-7 text-amber-400" />
                <span className="min-w-0">
                  <span className="block truncate text-sm text-slate-100">{latestSnapshot.id}</span>
                  <span className="block text-[11px] text-slate-500">
                    最新预览版，发布于 {formatReleaseDate(latestSnapshot.releaseTime)}
                  </span>
                </span>
              </button>
            )}
          </div>
        </div>
      )}

      {versions.length === 0 && (
        <div className="rounded-xl border border-ink-700 bg-ink-900 p-4 text-xs text-slate-500">
          正在获取版本列表…
        </div>
      )}

      {buckets.map((bucket) => (
        <details
          key={bucket.key}
          open={bucket.key === 'release'}
          className="group rounded-xl border border-ink-700 bg-ink-900"
        >
          <summary className="flex cursor-pointer list-none items-center justify-between px-4 py-3 text-sm text-slate-200">
            <span className="flex items-center gap-2">
              <span className="text-[11px] text-slate-500 transition group-open:rotate-90">›</span>
              {bucket.label}
            </span>
            <span className="text-[11px] text-slate-500">{bucket.versions.length} 个版本</span>
          </summary>
          <div className="grid max-h-72 grid-cols-1 gap-1 overflow-y-auto border-t border-ink-800 px-2 py-2 sm:grid-cols-2">
            {bucket.versions.map((version) => (
              <button
                key={version.id}
                onClick={() => pick(version.id)}
                className={`flex items-center justify-between gap-2 rounded-lg px-2.5 py-1.5 text-left text-[12.5px] transition ${
                  target === version.id
                    ? 'bg-ink-800 text-accent'
                    : 'text-slate-300 hover:bg-ink-850 hover:text-slate-100'
                }`}
              >
                <span className="truncate">{version.id}</span>
                <span className="shrink-0 text-[10.5px] text-slate-600">
                  {formatReleaseDate(version.releaseTime).slice(0, 10)}
                </span>
              </button>
            ))}
          </div>
        </details>
      ))}

      {target && (
        <div ref={installRef} className="rounded-xl border border-accent-dim bg-ink-900 p-4">
          <div className="mb-3 flex items-center justify-between">
            <h2 className="flex items-center gap-2 text-sm font-semibold text-slate-200">
              <span className="flex h-7 w-7 shrink-0 items-center justify-center overflow-hidden rounded-md border border-ink-600 bg-ink-850">
                {loaderIcon ? (
                  <img
                    src={loaderIcon}
                    alt=""
                    className="h-6 w-6 object-contain"
                    style={{ imageRendering: 'pixelated' }}
                  />
                ) : (
                  <IconCube className="h-4 w-4 text-slate-400" />
                )}
              </span>
              安装 Minecraft {target}
              {picked && picked.type !== 'release' && (
                <span className="ml-2 rounded border border-amber-700 px-1.5 py-0.5 text-[10px] text-amber-400">
                  {picked.type}
                </span>
              )}
            </h2>
            <span className="text-[11px] text-slate-500">先选版本，再选加载器</span>
          </div>

          <div className="grid grid-cols-2 gap-2">
            <select
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
              value={loaderType}
              onChange={(e) => onLoaderType(e.target.value)}
            >
              {Object.entries(loaderLabels).map(([value, label]) => (
                <option key={value} value={value}>
                  {label}
                </option>
              ))}
            </select>
            <select
              disabled={loaderType === 'vanilla'}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim disabled:opacity-40"
              value={selectedLoader}
              onChange={(e) => onLoaderVersion(e.target.value)}
            >
              {loaderType === 'vanilla' && <option value="">不需要加载器</option>}
              {loaderType !== 'vanilla' && loaderList.length === 0 && (
                <option value="">正在获取加载器版本…</option>
              )}
              {loaderList.map((l) => (
                <option key={l.version} value={l.version}>
                  {l.version}
                  {l.stable ? '' : ' (beta)'}
                </option>
              ))}
            </select>
          </div>

          <label className="mt-3 block text-[12px] text-slate-500">
            版本名称（可选）
            <input
              className="mt-1 w-full rounded-lg border border-ink-700 bg-ink-900 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
              placeholder={`留空则用 ${resolvedName}`}
              value={versionName}
              maxLength={64}
              onChange={(e) => onVersionName(e.target.value)}
            />
          </label>

          <div className="mt-3 rounded-lg border border-ink-700 bg-ink-850 px-3 py-2 text-[12px]">
            <span className="text-slate-500">将安装：</span>
            <span className="text-slate-100">
              {loaderType === 'vanilla'
                ? `Minecraft ${target}`
                : `${loaderLabels[loaderType] ?? loaderType} ${target} ${selectedLoader || '…'}`}
            </span>
            {versionName.trim() && <span className="ml-2 text-accent">→ 版本名「{resolvedName}」</span>}
          </div>

          <div className="mt-4 flex items-center gap-3">
            <button
              disabled={busy}
              onClick={onInstall}
              className="rounded-lg bg-accent px-4 py-2 text-sm font-semibold text-ink-950 transition hover:brightness-110 disabled:cursor-not-allowed disabled:opacity-40"
            >
              {busy ? '下载中…' : '下载 / 校验文件'}
            </button>
            <span className="text-[11px] text-slate-500">原版优先官网、镜像兜底；Java 优先清华镜像</span>
          </div>
        </div>
      )}
    </div>
  )
}
