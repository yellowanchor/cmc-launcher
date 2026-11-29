import { useEffect, useMemo, useState } from 'react'
import type { ExportFormat, ExportRequest, ExportSelection } from '@shared/types'
import { DEFAULT_EXPORT_SELECTION } from '@shared/types'
import * as cmc from '../lib/api'
import type { ModFileInfo, VersionDetailView } from '../lib/api'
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
  const [format, setFormat] = useState<ExportFormat>('zip')
  const [selection, setSelection] = useState<ExportSelection>(DEFAULT_EXPORT_SELECTION)
  const [counts, setCounts] = useState<Record<string, number>>({})
  const [packs, setPacks] = useState<ModFileInfo[]>([])
  const [shaders, setShaders] = useState<ModFileInfo[]>([])
  const [openPicker, setOpenPicker] = useState<'resourcepacks' | 'shaderpacks' | null>(null)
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
      setPacks(packs)
      setShaders(shaders)
      setCounts({
        resourcepacks: packs.filter((item) => item.enabled).length,
        shaderpacks: shaders.filter((item) => item.enabled).length,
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

  const request: ExportRequest = {
    name: name.trim() || detail.name,
    packVersion: packVersion.trim() || '1.0.0',
    format,
    selection
  }
  const modrinthMode = format === 'mrpack'

  const patch = (key: keyof ExportSelection, value: boolean): void =>
    setSelection((current) => ({ ...current, [key]: value }))

  /**
   * Picks are stored sparsely: an empty array means "all entries". Clicking a
   * single pack materialises the full list first, so toggling one item never
   * quietly drops the rest.
   */
  const togglePick = (
    key: 'resourcepackPicks' | 'shaderpackPicks',
    file: string,
    all: string[]
  ): void =>
    setSelection((current) => {
      const chosen = current[key].length > 0 ? current[key] : all
      const next = chosen.includes(file) ? chosen.filter((item) => item !== file) : [...chosen, file]
      return { ...current, [key]: next.length === all.length ? [] : next }
    })

  const setAllPicks = (key: 'resourcepackPicks' | 'shaderpackPicks'): void =>
    setSelection((current) => ({ ...current, [key]: [] }))

  const loadConfig = async (): Promise<void> => {
    const saved = await cmc.readExportConfig(detail.id).catch(() => null)
    if (!saved) {
      onNotice('还没有保存过导出配置，先调好再点「保存配置」')
      return
    }
    setName(saved.name || detail.name)
    setPackVersion(saved.packVersion || '1.0.0')
    setFormat(saved.format ?? 'zip')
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

        <div className="mb-3 grid grid-cols-1 gap-2 sm:grid-cols-3">
          <label className="block sm:col-span-1">
            <span className="mb-1 block text-[11px] text-slate-400">整合包名称</span>
            <input
              value={name}
              onChange={(event) => setName(event.target.value)}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
            />
          </label>
          <label className="block">
            <span className="mb-1 block text-[11px] text-slate-400">导出格式</span>
            <select
              value={format}
              onChange={(event) => setFormat(event.target.value as ExportFormat)}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
            >
              <option value="zip">ZIP 整合包（解压即用，默认）</option>
              <option value="mrpack">Modrinth 整合包（.mrpack）</option>
            </select>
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
            checked={selection.mods}
            onChange={(value) => patch('mods', value)}
            label={`Mod 模组（${modCount}）`}
            hint="mods/*.jar"
          />
          <div className={cn('space-y-1.5 pl-6', !selection.mods && 'opacity-50')}>
            <Row
              checked={selection.modData}
              onChange={(value) => patch('modData', value)}
              label="整合包重要数据"
              hint="脚本文件、内置资源包、数据包等"
            />
            <Row
              checked={selection.config}
              onChange={(value) => patch('config', value)}
              label="Mod 设置"
              hint="config/"
            />
            <Row checked={selection.tacz} onChange={(value) => patch('tacz', value)} label="TaCZ 枪包" hint="tacz/" />
            <Row
              checked={selection.maps}
              onChange={(value) => patch('maps', value)}
              label="已绘制的地图"
              hint="地图类 Mod 为现有的存档、服务器记录的地图、路标点等"
            />
            <Row
              checked={selection.jei}
              onChange={(value) => patch('jei', value)}
              label="JEI 个人信息"
              hint="物品收藏夹等"
            />
            <Row
              checked={selection.patchouli}
              onChange={(value) => patch('patchouli', value)}
              label="帕秋莉手册个人信息"
              hint="教程书的已读记录、书签、阅读历史记录等"
            />
          </div>

          <div className="flex items-baseline gap-2">
            <Row
              checked={selection.resourcepacks}
              onChange={(value) => patch('resourcepacks', value)}
              label={`资源包（${pickLabel(selection.resourcepackPicks, packs.length)}）`}
              hint="resourcepacks/"
            />
            <button
              className="ml-auto text-[11px] text-slate-400 transition hover:text-accent"
              onClick={(event) => {
                event.preventDefault()
                setOpenPicker(openPicker === 'resourcepacks' ? null : 'resourcepacks')
              }}
            >
              {openPicker === 'resourcepacks' ? '收起' : '自选'}
            </button>
          </div>
          {openPicker === 'resourcepacks' && (
            <PickerList
              files={packs}
              picks={selection.resourcepackPicks}
              onToggle={(file) => togglePick('resourcepackPicks', file, packs.map((item) => item.file))}
              onAll={() => setAllPicks('resourcepackPicks')}
            />
          )}

          <div className="flex items-baseline gap-2">
            <Row
              checked={selection.shaderpacks}
              onChange={(value) => patch('shaderpacks', value)}
              label={`光影（${pickLabel(selection.shaderpackPicks, shaders.length)}）`}
              hint="shaderpacks/"
            />
            <button
              className="ml-auto text-[11px] text-slate-400 transition hover:text-accent"
              onClick={(event) => {
                event.preventDefault()
                setOpenPicker(openPicker === 'shaderpacks' ? null : 'shaderpacks')
              }}
            >
              {openPicker === 'shaderpacks' ? '收起' : '自选'}
            </button>
          </div>
          {openPicker === 'shaderpacks' && (
            <PickerList
              files={shaders}
              picks={selection.shaderpackPicks}
              onToggle={(file) => togglePick('shaderpackPicks', file, shaders.map((item) => item.file))}
              onAll={() => setAllPicks('shaderpackPicks')}
            />
          )}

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

      <div className={cn('rounded-xl border border-ink-700 bg-ink-900 p-4', !modrinthMode && 'opacity-60')}>
        <h2 className="mb-2 text-sm font-semibold text-slate-200">
          高级选项
          {!modrinthMode && <span className="ml-2 text-[11px] font-normal text-slate-500">仅 .mrpack 使用</span>}
        </h2>
        <label className="flex items-start gap-2 text-[12px] text-slate-300">
          <input
            type="checkbox"
            className="mt-0.5 accent-emerald-400"
            checked={selection.bundleAll}
            disabled={!modrinthMode}
            onChange={(event) => patch('bundleAll', event.target.checked)}
          />
          <span>打包资源文件，以避免在导入时下载</span>
        </label>
        <label className="mt-2 flex items-start gap-2 text-[12px] text-slate-300">
          <input
            type="checkbox"
            className="mt-0.5 accent-emerald-400"
            checked={selection.onlyModrinth}
            disabled={!modrinthMode}
            onChange={(event) => patch('onlyModrinth', event.target.checked)}
          />
          <span>仅从 Modrinth 下载资源文件</span>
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

/** `全部` / `3/14` for a pack row label. */
function pickLabel(picks: string[], total: number): string {
  if (total === 0) return '0'
  return picks.length > 0 ? `${picks.length}/${total}` : `${total}`
}

function PickerList({
  files,
  picks,
  onToggle,
  onAll
}: {
  files: ModFileInfo[]
  picks: string[]
  onToggle: (file: string) => void
  onAll: () => void
}): React.JSX.Element {
  if (files.length === 0) {
    return <p className="pl-6 text-[11px] text-slate-500">这个文件夹还是空的。</p>
  }
  return (
    <div className="ml-6 rounded-lg border border-ink-700 bg-ink-850/60">
      <div className="flex items-center justify-between border-b border-ink-800 px-2.5 py-1.5 text-[11px] text-slate-500">
        <span>只导出勾选的条目</span>
        <button className="transition hover:text-accent" onClick={onAll}>
          全选
        </button>
      </div>
      <div className="max-h-40 space-y-0.5 overflow-y-auto p-1.5">
        {files.map((item) => (
          <label key={item.file} className="flex items-center gap-2 rounded px-1.5 py-1 text-[11px] text-slate-300 hover:bg-ink-800/60">
            <input
              type="checkbox"
              className="accent-emerald-400"
              checked={picks.length === 0 || picks.includes(item.file)}
              onChange={() => onToggle(item.file)}
            />
            <span className="truncate" title={item.file}>
              {item.name}
            </span>
          </label>
        ))}
      </div>
    </div>
  )
}
