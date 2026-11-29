import { useEffect, useMemo, useState } from 'react'
import type { ExportRequest, ExportSelection } from '@shared/types'
import { DEFAULT_EXPORT_SELECTION } from '@shared/types'
import * as cmc from '../lib/api'
import type { VersionDetailView } from '../lib/api'
import { cn } from '../lib/cn'

/**
 * PCL-style 「导出」 section of the version settings page.
 *
 * The checklist decides what travels in the `.mrpack` (game settings, config,
 * resource packs, worlds…) and the two advanced switches control how mods are
 * referenced (bundled vs Modrinth download links). Each item maps 1:1 to a flag
 * in `ExportSelection`, so 「读取配置 / 保存配置」 can round-trip the whole form.
 */
export default function ExportPanel({
  detail,
  onError,
  onNotice,
  onOpenHelp
}: {
  detail: VersionDetailView
  onError: (message: string | null) => void
  onNotice: (message: string | null) => void
  onOpenHelp: () => void
}): React.JSX.Element {
  const [name, setName] = useState(detail.name)
  const [packVersion, setPackVersion] = useState('1.0.0')
  const [selection, setSelection] = useState<ExportSelection>(DEFAULT_EXPORT_SELECTION)
  const [counts, setCounts] = useState<Record<string, number>>({})
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    setName(detail.name)
  }, [detail.name])

  // Counts only feed the checklist labels; missing folders simply show 0.
  useEffect(() => {
    let alive = true
    void (async () => {
      const [packs, shaders, schematics, screenshots] = await Promise.all([
        cmc.versionFiles(detail.id, 'resourcepacks').catch(() => []),
        cmc.versionFiles(detail.id, 'shaderpacks').catch(() => []),
        cmc.versionFiles(detail.id, 'schematics').catch(() => []),
        cmc.versionScreenshots(detail.id).catch(() => [])
      ])
      if (!alive) return
      setCounts({
        resourcepacks: packs.filter((item: { enabled: boolean }) => item.enabled).length,
        shaderpacks: shaders.filter((item: { enabled: boolean }) => item.enabled).length,
        schematics: schematics.length,
        screenshots: screenshots.length
      })
    })()
    return () => {
      alive = false
    }
  }, [detail.id])

  const modCount = detail.mods.filter((mod) => mod.enabled).length
  const loaderLabel = useMemo(() => {
    const type = detail.loader.type === 'vanilla' ? '正式版' : detail.loader.type
    return `${type} ${detail.loader.version ?? ''}`.trim()
  }, [detail.loader])

  const request: ExportRequest = { name: name.trim() || detail.name, packVersion: packVersion.trim() || '1.0.0', selection }

  const patch = (key: keyof ExportSelection, value: boolean): void =>
    setSelection((current) => ({ ...current, [key]: value }))

  const loadConfig = async (): Promise<void> => {
    const saved = await cmc.readExportConfig(detail.id).catch(() => null)
    if (!saved) {
      onNotice('还没有保存过导出配置，先调好再点「保存配置」')
      return
    }
    setName(saved.name || detail.name)
    setPackVersion(saved.packVersion || '1.0.0')
    setSelection({ ...DEFAULT_EXPORT_SELECTION, ...saved.selection })
    onNotice('已读取上次保存的导出配置')
  }

  const saveConfig = async (): Promise<void> => {
    await cmc.saveExportConfig(detail.id, request)
    onNotice('导出配置已保存到 versions/<id>/CMC/export.json')
  }

  const startExport = async (): Promise<void> => {
    if (busy) return
    setBusy(true)
    onError(null)
    onNotice(null)
    try {
      const result = await cmc.exportVersion(detail.id, request)
      if (!result) return
      onNotice(`已导出 ${result.path}（Modrinth ${result.resolved} · 打包 ${result.bundled} · 跳过 ${result.skipped}）`)
    } catch (error) {
      onError(String(error))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="space-y-3">
      {detail.javaPath && (
        <div className="rounded-lg border border-amber-400/40 bg-amber-400/10 px-3 py-2 text-[11px] text-amber-200">
          该版本设置了「使用指定的 Java」，导出到别的电脑后很可能失效。建议改成「自动选择」，让导入方自己挑 Java。
        </div>
      )}

      <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
        <h2 className="mb-3 text-sm font-semibold text-slate-200">导出内容列表</h2>

        <div className="mb-3 grid grid-cols-1 gap-2 sm:grid-cols-2">
          <label className="block">
            <span className="mb-1 block text-[11px] text-slate-400">整合包名称</span>
            <input
              value={name}
              onChange={(event) => setName(event.target.value)}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
            />
          </label>
          <label className="block">
            <span className="mb-1 block text-[11px] text-slate-400">整合包版本</span>
            <input
              value={packVersion}
              onChange={(event) => setPackVersion(event.target.value)}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
            />
          </label>
        </div>

        <div className="space-y-1.5">
          <Row disabled checked label="游戏本体" hint={`${loaderLabel} · Minecraft ${detail.mcVersion}`} />
          <Row
            checked={selection.options}
            onChange={(value) => patch('options', value)}
            label="游戏本体设置"
            hint="键位、音量、视频设置（options.txt）"
          />
          <Row
            checked={selection.config}
            onChange={(value) => patch('config', value)}
            label={`Mod 模组（${modCount}）`}
            hint="含 config：Mod 设置、脚本、内置资源包、数据包配置"
          />
          <Row
            checked={selection.resourcepacks}
            onChange={(value) => patch('resourcepacks', value)}
            label={`资源包（${counts.resourcepacks ?? 0}）`}
            hint="resourcepacks/ 整个目录"
          />
          <Row
            checked={selection.shaderpacks}
            onChange={(value) => patch('shaderpacks', value)}
            label={`光影（${counts.shaderpacks ?? 0}）`}
            hint="shaderpacks/ 整个目录"
          />
          <Row
            checked={selection.screenshots}
            onChange={(value) => patch('screenshots', value)}
            label={`截图（${counts.screenshots ?? 0}）`}
            hint="screenshots/ 整个目录"
          />
          <Row
            checked={selection.structures}
            onChange={(value) => patch('structures', value)}
            label={`导出的结构（${counts.schematics ?? 0}）`}
            hint="schematics/ 投影文件夹"
          />
          <Row
            checked={selection.saves}
            onChange={(value) => patch('saves', value)}
            label="单人游戏存档"
            hint="saves/ 世界与地图"
          />
          <Row
            checked={selection.servers}
            onChange={(value) => patch('servers', value)}
            label="多人游戏列表"
            hint="servers.dat"
          />
          <Row
            checked={selection.icon}
            onChange={(value) => patch('icon', value)}
            label="版本图标"
            hint="icon.png"
          />
        </div>
      </div>

      <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
        <h2 className="mb-2 text-sm font-semibold text-slate-200">高级选项</h2>
        <label className="flex items-start gap-2 text-[12px] text-slate-300">
          <input
            type="checkbox"
            className="mt-0.5 accent-emerald-400"
            checked={selection.bundleAll}
            onChange={(event) => patch('bundleAll', event.target.checked)}
          />
          <span>
            打包资源文件，以避免在导入时下载
            <span className="block text-[11px] text-slate-500">所有 Mod 直接塞进 overrides，包会大很多，但离线也能装。</span>
          </span>
        </label>
        <label className="mt-2 flex items-start gap-2 text-[12px] text-slate-300">
          <input
            type="checkbox"
            className="mt-0.5 accent-emerald-400"
            checked={selection.onlyModrinth}
            onChange={(event) => patch('onlyModrinth', event.target.checked)}
          />
          <span>
            仅从 Modrinth 下载资源文件
            <span className="block text-[11px] text-slate-500">查不到哈希的 Mod 直接跳过，不封进包里。</span>
          </span>
        </label>
      </div>

      <div className="flex flex-wrap gap-2">
        <GhostButton onClick={() => void loadConfig()}>读取配置</GhostButton>
        <GhostButton onClick={() => void saveConfig()}>保存配置</GhostButton>
        <GhostButton onClick={onOpenHelp}>整合包制作指南</GhostButton>
        <button
          disabled={busy}
          onClick={() => void startExport()}
          className={cn(
            'rounded-lg bg-emerald-500 px-4 py-1.5 text-xs font-medium text-ink-950 transition hover:bg-emerald-400',
            busy && 'opacity-60'
          )}
        >
          {busy ? '导出中…' : '开始导出'}
        </button>
      </div>
    </div>
  )
}

function Row({
  checked,
  onChange,
  label,
  hint,
  disabled
}: {
  checked: boolean
  onChange?: (value: boolean) => void
  label: string
  hint?: string
  disabled?: boolean
}): React.JSX.Element {
  return (
    <label className={cn('flex items-start gap-2 text-[12px]', disabled ? 'text-slate-500' : 'text-slate-300')}>
      <input
        type="checkbox"
        className="mt-0.5 accent-emerald-400"
        checked={checked}
        disabled={disabled}
        onChange={(event) => onChange?.(event.target.checked)}
      />
      <span>
        {label}
        {hint && <span className="ml-2 text-[11px] text-slate-500">{hint}</span>}
      </span>
    </label>
  )
}

function GhostButton({ children, onClick }: { children: React.ReactNode; onClick: () => void }): React.JSX.Element {
  return (
    <button
      onClick={onClick}
      className="rounded-lg border border-ink-600 px-3 py-1.5 text-xs text-slate-200 transition hover:border-accent-dim hover:text-accent"
    >
      {children}
    </button>
  )
}
