import { useCallback, useEffect, useMemo, useState } from 'react'
import type { ContentKind } from '@shared/types'
import * as cmc from '../lib/api'
import type {
  JavaCandidate,
  ModUpdateApplyResult,
  ModpackUpdateReport,
  ModUpdateReport,
  PickerIcon,
  VersionDetailView
} from '../lib/api'
import { IconBack, IconCube, IconMore } from './Icons'
import { VersionIcon } from './LoaderIcons'
import { builtinIconMap, fallbackIconUrl } from '../lib/builtinIcons'
import VersionFolderPanel from './VersionFolderPanel'
import ServerListCard from './ServerListCard'
import SkinCard from './SkinCard'
import ScreenshotPanel from './ScreenshotPanel'
import ExportPanel from './ExportPanel'
import { cn } from '../lib/cn'

/** Left-hand sections of this page; content shows on the right. */
const SECTIONS = [
  { id: 'overview', label: '概览' },
  { id: 'settings', label: '设置' },
  { id: 'mods', label: 'Mod 管理' },
  { id: 'resourcepacks', label: '资源包' },
  { id: 'shaderpacks', label: '光影' },
  { id: 'datapacks', label: '数据包' },
  { id: 'schematics', label: '投影' },
  { id: 'screenshots', label: '截图' },
  { id: 'export', label: '导出' },
  { id: 'shortcuts', label: '快捷方式' }
] as const

type SectionId = (typeof SECTIONS)[number]['id']

const LOADER_LABEL: Record<string, string> = {
  vanilla: '原版',
  fabric: 'Fabric',
  quilt: 'Quilt',
  forge: 'Forge',
  neoforge: 'NeoForge'
}

const WINDOW_LABEL: Record<string, string> = {
  fullscreen: '全屏',
  default: '默认 854×480',
  launcher: '与启动器一致',
  custom: '自定义',
  maximized: '最大化'
}

export interface VersionSettingsProps {
  versionId: string
  javaCandidates: JavaCandidate[]
  onBack: () => void
  /** Refresh the home screen list after a name / folder relevant change. */
  onChanged: () => void
  onError: (message: string | null) => void
  /** Jump to the resource center with this category preselected. */
  onOpenResource: (kind: ContentKind) => void
  /** 设置 → 社区资源 → Mod 管理样式. */
  modStyle?: 'name-first' | 'file-first'
  /** 导出页的「整合包制作指南」跳转到 更多 → 帮助. */
  onOpenHelp?: () => void
}

/**
 * Per-version settings page, opened from the home screen ("版本设置").
 *
 * Mirrors PCL's 版本设置 layout — 概览 / 设置 / Mod 管理 / 快捷方式 — while keeping
 * the launcher's own dark card style. Everything is persisted into
 * `versions/<id>/CMC/instance.json`, so a version folder carries its settings.
 */
export default function VersionSettings({
  versionId,
  javaCandidates,
  onBack,
  onChanged,
  onError,
  onOpenResource,
  modStyle,
  onOpenHelp
}: VersionSettingsProps): React.JSX.Element {
  const [section, setSection] = useState<SectionId>('overview')
  const [detail, setDetail] = useState<VersionDetailView | null>(null)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [editingName, setEditingName] = useState(false)
  const [editingDescription, setEditingDescription] = useState(false)
  const [nameDraft, setNameDraft] = useState('')
  const [descriptionDraft, setDescriptionDraft] = useState('')
  const [jvmDraft, setJvmDraft] = useState('')
  const [gameArgsDraft, setGameArgsDraft] = useState('')
  const [preLaunchDraft, setPreLaunchDraft] = useState('')
  const [memoryDraft, setMemoryDraft] = useState(4096)
  const [windowDraft, setWindowDraft] = useState({ width: 854, height: 480 })
  const [iconUrl, setIconUrl] = useState<string | null>(null)
  /** One-shot result line under the overview buttons (export stats). */
  const [notice, setNotice] = useState<string | null>(null)
  const [iconPanelOpen, setIconPanelOpen] = useState(false)
  const [iconOptions, setIconOptions] = useState<PickerIcon[]>([])
  const [builtinIcons, setBuiltinIcons] = useState<Record<string, string>>({})
  const [updateReport, setUpdateReport] = useState<ModUpdateReport | null>(null)
  const [applyingUpdates, setApplyingUpdates] = useState(false)
  const [applyResult, setApplyResult] = useState<ModUpdateApplyResult | null>(null)
  const [packUpdate, setPackUpdate] = useState<ModpackUpdateReport | null>(null)
  const [checkingPack, setCheckingPack] = useState(false)
  const [checkingUpdates, setCheckingUpdates] = useState(false)
  const [modQuery, setModQuery] = useState('')
  const [modBusy, setModBusy] = useState(false)
  const [modNotice, setModNotice] = useState<string | null>(null)
  const [modIcons, setModIcons] = useState<Record<string, string | null>>({})
  const [openMod, setOpenMod] = useState<string | null>(null)
  const [modInfo, setModInfo] = useState<cmc.ModLookup | null>(null)
  const [modInfoLoading, setModInfoLoading] = useState(false)

  // Silent by design: the result stays inside this card, nothing pops up.
  const onCheckUpdates = useCallback(async () => {
    setCheckingUpdates(true)
    try {
      setUpdateReport(await cmc.checkModUpdates(versionId))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setCheckingUpdates(false)
    }
  }, [onError, versionId])

  const onCheckPackUpdate = useCallback(async () => {
    setCheckingPack(true)
    try {
      setPackUpdate(await cmc.checkModpackUpdate(versionId))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setCheckingPack(false)
    }
  }, [onError, versionId])

  useEffect(() => {
    let cancelled = false
    void builtinIconMap().then((map) => {
      if (!cancelled) setBuiltinIcons(map)
    })
    return () => {
      cancelled = true
    }
  }, [])

  const apply = useCallback((next: VersionDetailView) => {
    setDetail(next)
    setNameDraft(next.name)
    setDescriptionDraft(next.description)
    setJvmDraft(next.jvmArgs.join(' '))
    setMemoryDraft(next.memoryMB)
    setWindowDraft({ width: next.window.width, height: next.window.height })
  }, [])

  const onApplyUpdates = useCallback(async () => {
    const report = updateReport
    if (!report || report.updates.length === 0) return
    if (!window.confirm(`把 ${report.updates.length} 个 Mod 换成新版？旧文件会移到 mods/.cmc-backup 里。`)) return
    setApplyingUpdates(true)
    setApplyResult(null)
    try {
      const result = await cmc.applyModUpdates(versionId, report.updates)
      setApplyResult(result)
      apply(await cmc.versionDetail(versionId))
      setUpdateReport(await cmc.checkModUpdates(versionId))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setApplyingUpdates(false)
    }
  }, [apply, onError, updateReport, versionId])

  useEffect(() => {
    let cancelled = false
    setLoading(true)
    void cmc
      .versionDetail(versionId)
      .then((next) => {
        if (!cancelled) apply(next)
      })
      .catch((error: unknown) => {
        if (!cancelled) onError(error instanceof Error ? error.message : String(error))
      })
      .finally(() => {
        if (!cancelled) setLoading(false)
      })
    return () => {
      cancelled = true
    }
  }, [apply, onError, versionId])

  const save = useCallback(
    async (patch: Parameters<typeof cmc.updateVersion>[1]) => {
      setBusy(true)
      try {
        apply(await cmc.updateVersion(versionId, patch))
        onError(null)
        onChanged()
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      } finally {
        setBusy(false)
      }
    },
    [apply, onChanged, onError, versionId]
  )

  // Custom icon as a data URL; re-read whenever the saved path changes.
  useEffect(() => {
    let cancelled = false
    void cmc
      .versionIcon(versionId)
      .then((url) => {
        if (!cancelled) setIconUrl(url)
      })
      .catch(() => {
        if (!cancelled) setIconUrl(null)
      })
    return () => {
      cancelled = true
    }
  }, [versionId, detail?.icon])

  /** Backs up the whole instance (mods / configs / saves) as a re-importable zip. */
  const pickIcon = useCallback(async () => {
    setBusy(true)
    try {
      const next = await cmc.pickVersionIcon(versionId)
      apply(next)
      setIconUrl(await cmc.versionIcon(versionId))
      onError(null)
      onChanged()
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(false)
    }
  }, [apply, onChanged, onError, versionId])

  const resetIcon = useCallback(async () => {
    await save({ icon: null })
    setIconUrl(null)
  }, [save])

  const openIconGallery = useCallback(async () => {
    setIconPanelOpen(true)
    try {
      setIconOptions(await cmc.iconList())
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }, [onError])

  const chooseIcon = useCallback(
    async (iconId: string | null) => {
      setBusy(true)
      try {
        apply(await cmc.setVersionIcon(versionId, iconId))
        setIconUrl(await cmc.versionIcon(versionId))
        setIconPanelOpen(false)
        onError(null)
        onChanged()
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      } finally {
        setBusy(false)
      }
    },
    [apply, onChanged, onError, versionId]
  )

  const saveName = useCallback(async () => {    setEditingName(false)
    const name = nameDraft.trim()
    if (!name || !detail || name === detail.name) {
      if (detail) setNameDraft(detail.name)
      return
    }
    await save({ name })
  }, [detail, nameDraft, save])

  const saveDescription = useCallback(async () => {
    setEditingDescription(false)
    if (!detail || descriptionDraft.trim() === detail.description) return
    await save({ description: descriptionDraft.trim() })
  }, [descriptionDraft, detail, save])

  const saveGameArgs = useCallback(async () => {
    if (!detail) return
    if (gameArgsDraft.trim() === (detail.gameArgs ?? []).join(' ')) return
    await save({ gameArgs: splitArgs(gameArgsDraft) })
  }, [detail, gameArgsDraft, save])

  const savePreLaunch = useCallback(async () => {
    if (!detail) return
    if (preLaunchDraft === detail.preLaunchCommand) return
    await save({ preLaunchCommand: preLaunchDraft.trim() })
  }, [detail, preLaunchDraft, save])

  const saveJvm = useCallback(async () => {
    if (!detail) return
    const next = splitArgs(jvmDraft)
    if (next.join(' ') === detail.jvmArgs.join(' ')) return
    await save({ jvmArgs: next })
  }, [detail, jvmDraft, save])

  const saveMemory = useCallback(async () => {
    if (!detail || memoryDraft === detail.memoryMB) return
    await save({ memoryMB: memoryDraft })
  }, [detail, memoryDraft, save])

  const saveWindowSize = useCallback(async () => {
    if (!detail) return
    const width = Math.round(windowDraft.width)
    const height = Math.round(windowDraft.height)
    if (width === detail.window.width && height === detail.window.height) return
    await save({ window: { ...detail.window, width, height } })
  }, [detail, save, windowDraft])

  const setWindowMode = useCallback(
    async (mode: VersionDetailView['window']['mode']) => {
      if (!detail) return
      await save({ window: { ...detail.window, mode } })
    },
    [detail, save]
  )

  const modCount = detail?.mods.length ?? 0
  useEffect(() => {
    if (!versionId) return
    void cmc
      .versionFileIcons(versionId, 'mods')
      .then(setModIcons)
      .catch(() => undefined)
  }, [versionId, modCount])

  /** Click a row → resolve the jar against Modrinth (cached in the main process). */
  const openModDetail = useCallback(
    async (file: string) => {
      if (openMod === file) {
        setOpenMod(null)
        setModInfo(null)
        return
      }
      setOpenMod(file)
      setModInfo(null)
      setModInfoLoading(true)
      try {
        const info = await cmc.lookupMod(versionId, file)
        setModInfo(info)
        // Keep the Modrinth icon on the row after the panel is collapsed.
        if (info.found && info.iconUrl) {
          setModIcons((current) => ({ ...current, [file]: info.iconUrl }))
        }
      } catch {
        setModInfo(null)
      } finally {
        setModInfoLoading(false)
      }
    },
    [openMod, versionId]
  )

  /** Mod 搜索框过滤：名称或文件名包含关键字（不分大小写）。 */
  const visibleMods = useMemo(() => {
    const list = detail?.mods ?? []
    const q = modQuery.trim().toLowerCase()
    if (!q) return list
    return list.filter(
      (mod) => mod.name.toLowerCase().includes(q) || mod.file.toLowerCase().includes(q)
    )
  }, [detail, modQuery])

  const toggleMod = useCallback(
    async (file: string, enabled: boolean) => {
      try {
        apply(await cmc.toggleMod(versionId, file, enabled))
        onError(null)
      } catch (error) {
        onError(error instanceof Error ? error.message : String(error))
      }
    },
    [apply, onError, versionId]
  )

  const loaderLabel = useMemo(() => {
    if (!detail) return ''
    const type = detail.loader.type
    const label = LOADER_LABEL[type] ?? type
    return type === 'vanilla' ? '原版' : detail.loader.version ? `${label} ${detail.loader.version}` : label
  }, [detail])

  const subtitle = detail
    ? `${loaderLabel} · Minecraft ${detail.mcVersion}${detail.installed ? '' : ' · 文件未完整'}`
    : ''

  return (
    <div className="flex min-h-0 flex-col gap-3">
      <div className="flex items-center gap-3">
        <button
          onClick={onBack}
          className="flex h-7 w-7 items-center justify-center rounded-lg border border-ink-600 text-slate-400 transition hover:border-accent-dim hover:text-accent"
          title="返回启动页"
        >
          <IconBack className="h-4 w-4" />
        </button>
        <h1 className="text-sm font-semibold text-slate-200">
          版本设置 — <span className="text-accent">{detail?.name ?? versionId}</span>
        </h1>
        {busy && <span className="text-[11px] text-slate-500">保存中…</span>}
      </div>

      {loading && <p className="text-xs text-slate-500">读取版本信息…</p>}

      {detail && (
        <div className="flex min-h-0 flex-1 gap-3">
          {/* 左侧分区按钮，右侧只展示当前分区 */}
          <nav className="flex w-32 shrink-0 flex-col gap-1">
            {SECTIONS.map((item) => (
              <button
                key={item.id}
                className={cn(
                  'rounded-lg border px-3 py-1.5 text-left text-xs transition',
                  section === item.id
                    ? 'border-accent-dim bg-ink-800 text-accent'
                    : 'border-transparent text-slate-400 hover:border-ink-700 hover:text-slate-200'
                )}
                onClick={() => setSection(item.id)}
              >
                {item.label}
              </button>
            ))}
          </nav>

          <div className="min-h-0 flex-1 space-y-3 overflow-y-auto pr-1">
          {section === 'overview' && (
          <>
          {/* 概览 */}
          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <div className="flex items-start gap-3">
              <div className="flex h-14 w-14 shrink-0 items-center justify-center overflow-hidden rounded-lg border border-ink-700 bg-ink-850 text-accent">
                <VersionIcon
                  type={detail.loader.type}
                  iconUrl={iconUrl ?? fallbackIconUrl(detail.loader.type, builtinIcons)}
                  className="h-full w-full"
                />
              </div>
              <div className="min-w-0 flex-1">
                {editingName ? (
                  <input
                    autoFocus
                    value={nameDraft}
                    onChange={(e) => setNameDraft(e.target.value)}
                    onBlur={() => void saveName()}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter') void saveName()
                      if (e.key === 'Escape') {
                        setEditingName(false)
                        setNameDraft(detail.name)
                      }
                    }}
                    className="w-full rounded-lg border border-accent-dim bg-ink-850 px-2 py-1 text-base font-semibold text-slate-100 outline-none"
                  />
                ) : (
                  <p className="truncate text-base font-semibold text-slate-100">{detail.name}</p>
                )}
                <p className="mt-0.5 text-[11px] text-slate-500">{subtitle}</p>
                {editingDescription ? (
                  <input
                    autoFocus
                    value={descriptionDraft}
                    onChange={(e) => setDescriptionDraft(e.target.value)}
                    onBlur={() => void saveDescription()}
                    onKeyDown={(e) => {
                      if (e.key === 'Enter') void saveDescription()
                      if (e.key === 'Escape') setEditingDescription(false)
                    }}
                    placeholder="这个版本的一句话说明"
                    className="mt-2 w-full rounded-lg border border-accent-dim bg-ink-850 px-2 py-1 text-[12px] text-slate-200 outline-none"
                  />
                ) : (
                  <p className="mt-1 text-[11px] text-slate-500">
                    {detail.description || '未填写描述'}
                  </p>
                )}
              </div>
            </div>

            <div className="mt-3 flex flex-wrap gap-2">
              <GhostButton onClick={() => setEditingName(true)}>修改版本名</GhostButton>
              <GhostButton onClick={() => setEditingDescription(true)}>修改版本描述</GhostButton>
              <GhostButton onClick={() => void (iconPanelOpen ? setIconPanelOpen(false) : openIconGallery())}>
                选择版本图标
              </GhostButton>
              <GhostButton onClick={() => void pickIcon()}>从文件选择…</GhostButton>
              {detail.icon && <GhostButton onClick={() => void resetIcon()}>恢复默认图标</GhostButton>}
              <GhostButton onClick={() => void cmc.openInstanceFolder(versionId, 'version')}>
                打开版本文件夹
              </GhostButton>
              <GhostButton onClick={() => setSection('export')}>导出整合包</GhostButton>
              <GhostButton disabled={checkingPack} onClick={() => void onCheckPackUpdate()}>
                {checkingPack ? '检查中…' : '检查整合包更新'}
              </GhostButton>
            </div>
            {packUpdate && (
              <p className="mt-2 text-[11px] text-slate-500">
                {!packUpdate.hasSource ? (
                  '这个版本不是从 Modrinth 整合包导入的，没有来源可以对比。'
                ) : packUpdate.message ? (
                  <span className="text-red-400">检查失败：{packUpdate.message}</span>
                ) : packUpdate.hasUpdate && packUpdate.latest ? (
                  <span>
                    有新版 <span className="text-accent">{packUpdate.latest.versionNumber}</span>
                    （{packUpdate.latest.datePublished.slice(0, 10)}），
                    <a
                      className="text-accent hover:underline"
                      href={packUpdate.latest.pageUrl}
                      rel="noreferrer"
                      target="_blank"
                    >
                      去 Modrinth 看
                    </a>
                    。更新整合包要重新导入，不会覆盖你现在的存档。
                  </span>
                ) : (
                  <span className="text-emerald-400">当前是这个整合包的最新版。</span>
                )}
              </p>
            )}
            {notice && <p className="mt-2 text-[11px] text-emerald-400">{notice}</p>}

            {iconPanelOpen && (
              <div className="mt-3 rounded-lg border border-ink-700 bg-ink-850 p-3">
                <div className="mb-2 flex items-center justify-between">
                  <p className="text-[11px] text-slate-400">
                    内置图标来自游戏本体材质与各加载器官网；想加自己的图，把图片放到{' '}
                    <span className="text-slate-300">CMC/icons/</span> 再打开这个面板。
                  </p>
                  <button
                    className="text-[11px] text-slate-500 hover:text-slate-300"
                    onClick={() => setIconPanelOpen(false)}
                  >
                    关闭
                  </button>
                </div>
                <div className="grid grid-cols-[repeat(auto-fill,minmax(72px,1fr))] gap-2">
                  <IconChoice
                    label="自动"
                    active={!detail.icon}
                    onClick={() => void chooseIcon(null)}
                    preview={<IconCube className="h-6 w-6 text-accent" />}
                  />
                  {iconOptions.map((option) => (
                    <IconChoice
                      key={option.id}
                      label={option.label}
                      active={false}
                      onClick={() => void chooseIcon(option.id)}
                      preview={
                        <img
                          src={option.dataUrl}
                          alt=""
                          className="h-full w-full object-cover"
                          style={{ imageRendering: 'pixelated' }}
                        />
                      }
                    />
                  ))}
                </div>
              </div>
            )}

            {/* Path stays available as a tooltip on the folder button instead of
                a wall of grey text under the card. */}
            <p className="mt-3 truncate text-[10px] text-slate-600" title={detail.versionDir}>
              {detail.id}
            </p>
          </div>
          </>
          )}

          {section === 'settings' && (
          <>
          {/* 设置 */}
          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <h2 className="mb-3 text-sm font-semibold text-slate-200">设置</h2>

            <div className="mb-1 flex items-center justify-between">
              <label className="text-[11px] text-slate-400">内存（这个版本单独生效）</label>
              <label className="flex items-center gap-1.5 text-[11px] text-slate-400">
                <input
                  type="checkbox"
                  className="accent-emerald-400"
                  checked={detail.memoryFollowsGlobal}
                  onChange={(e) =>
                    void save({ memoryMB: e.target.checked ? null : detail.globalMemoryMB })
                  }
                />
                跟随全局（{detail.globalMemoryMB} MB）
              </label>
            </div>
            <div className="mb-3 flex items-center gap-3">
              <input
                type="range"
                min={512}
                max={65536}
                step={512}
                value={memoryDraft}
                disabled={detail.memoryFollowsGlobal}
                onChange={(e) => setMemoryDraft(Number(e.target.value))}
                onPointerUp={() => void saveMemory()}
                onKeyUp={() => void saveMemory()}
                className="flex-1 disabled:opacity-40"
              />
              <span className="w-24 text-right text-sm text-slate-200">{memoryDraft} MB</span>
            </div>

            <label className="mb-1 block text-[11px] text-slate-400">Java 运行时</label>
            <select
              value={detail.javaPath ?? ''}
              onChange={(e) => void save({ javaPath: e.target.value || null })}
              className="mb-3 w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
            >
              <option value="">自动选择</option>
              {javaCandidates.map((java) => (
                <option key={java.path} value={java.path}>
                  Java {java.major} · {java.version} · {java.source}
                </option>
              ))}
            </select>

            {/* Rarely touched, so it stays folded: PCL hides these under 高级 too. */}
            <details className="mb-3 rounded-lg border border-ink-700/70 bg-ink-850/40 px-3 py-2">
              <summary className="cursor-pointer select-none text-[11px] text-slate-400 hover:text-slate-300">
                高级设置
              </summary>
              <label className="mb-1 mt-2 block text-[11px] text-slate-400">Java 虚拟机参数（留空跟随全局）</label>
              <input
                value={jvmDraft}
                onChange={(e) => setJvmDraft(e.target.value)}
                onBlur={() => void saveJvm()}
                onKeyDown={(e) => {
                  if (e.key === 'Enter') void saveJvm()
                }}
                placeholder="-Dfile.encoding=UTF-8"
                className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 font-mono text-[12px] text-slate-100 outline-none focus:border-accent-dim"
              />

              <label className="mb-1 mt-3 block text-[11px] text-slate-400">游戏参数</label>
              <input
                value={gameArgsDraft}
                onChange={(e) => setGameArgsDraft(e.target.value)}
                onBlur={() => void saveGameArgs()}
                placeholder="--server 为「自动进入服务器」，这里留给 -XX 之外的游戏参数"
                className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 font-mono text-[12px] text-slate-100 outline-none focus:border-accent-dim"
              />

              <label className="mb-1 mt-3 block text-[11px] text-slate-400">启动前执行命令</label>
              <input
                value={preLaunchDraft}
                onChange={(e) => setPreLaunchDraft(e.target.value)}
                onBlur={() => void savePreLaunch()}
                placeholder="cmd 命令，在游戏目录里执行；失败会中断启动"
                className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 font-mono text-[12px] text-slate-100 outline-none focus:border-accent-dim"
              />

              <label className="mt-3 flex items-start gap-2 text-[11px] text-slate-400">
                <input
                  type="checkbox"
                  className="mt-0.5 accent-emerald-400"
                  checked={detail.noModUpdate}
                  onChange={(e) => void save({ noModUpdate: e.target.checked })}
                />
                <span>
                  禁止更新 Mod
                  <span className="block text-[10px] text-slate-500">
                    清单里不再检查 Mod 更新；导入他人整合包时常用。
                  </span>
                </span>
              </label>
            </details>

            <div className="mb-1 flex items-center justify-between">
              <label className="text-[11px] text-slate-400">窗口大小（这个版本单独生效）</label>
              <label className="flex items-center gap-1.5 text-[11px] text-slate-400">
                <input
                  type="checkbox"
                  className="accent-emerald-400"
                  checked={detail.windowFollowsGlobal}
                  onChange={(e) =>
                    void save({ window: e.target.checked ? null : detail.globalWindow })
                  }
                />
                跟随全局（{WINDOW_LABEL[detail.globalWindow.mode]}）
              </label>
            </div>
            <select
              value={detail.window.mode}
              disabled={detail.windowFollowsGlobal}
              onChange={(e) => void setWindowMode(e.target.value as VersionDetailView['window']['mode'])}
              className="mb-2 w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim disabled:opacity-40"
            >
              <option value="fullscreen">全屏</option>
              <option value="default">默认（854 × 480）</option>
              <option value="launcher">与启动器尺寸一致</option>
              <option value="custom">自定义尺寸</option>
              <option value="maximized">最大化</option>
            </select>
            {detail.window.mode === 'custom' && (
              <div className="mb-3 flex items-center gap-2">
                <input
                  type="number"
                  min={100}
                  max={99999}
                  value={windowDraft.width}
                  disabled={detail.windowFollowsGlobal}
                  onChange={(e) => setWindowDraft({ ...windowDraft, width: Number(e.target.value) })}
                  onBlur={() => void saveWindowSize()}
                  className="w-24 rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-sm text-slate-100 outline-none focus:border-accent-dim disabled:opacity-40"
                />
                <span className="text-[11px] text-slate-500">×</span>
                <input
                  type="number"
                  min={100}
                  max={99999}
                  value={windowDraft.height}
                  disabled={detail.windowFollowsGlobal}
                  onChange={(e) => setWindowDraft({ ...windowDraft, height: Number(e.target.value) })}
                  onBlur={() => void saveWindowSize()}
                  className="w-24 rounded-lg border border-ink-600 bg-ink-850 px-2 py-1.5 text-sm text-slate-100 outline-none focus:border-accent-dim disabled:opacity-40"
                />
                <span className="text-[11px] text-slate-500">宽 × 高</span>
              </div>
            )}

            <label className="flex items-start gap-2 text-[11px] text-slate-400">
              <input
                type="checkbox"
                checked={detail.isolation}
                onChange={(e) => void save({ isolation: e.target.checked })}
                className="mt-0.5"
              />
              <span>
                版本隔离：存档 / 模组 / 配置放在 <span className="text-slate-300">versions/{detail.id}/</span>{' '}
                内（整合包默认开启）
              </span>
            </label>
          </div>

          <SkinCard versionId={versionId} onError={onError} />
          <ServerListCard
            versionId={versionId}
            onError={onError}
            autoJoinServer={detail.autoJoinServer}
            onAutoJoinServer={(value) => void save({ autoJoinServer: value })}
          />
          </>
          )}

          {section === 'mods' && (
          <>
          {/* PCL2-style Mod 管理: search, action row, count pill, rich rows. */}
          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <div className="mb-3 flex items-start justify-between gap-3">
              <h2 className="shrink-0 text-sm font-semibold text-slate-200">Mod 管理</h2>
              <span className="min-w-0 truncate text-right text-[11px] text-slate-500" title={`${detail.gameDir}\mods`}>
                {detail.gameDir}\mods
              </span>
            </div>

            <label className="mb-3 flex items-center gap-2 rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 focus-within:border-accent-dim">
              <IconMore className="h-4 w-4 shrink-0 text-slate-500" />
              <input
                value={modQuery}
                onChange={(event) => setModQuery(event.target.value)}
                placeholder="搜索 Mod 名称 / 文件名"
                className="w-full bg-transparent text-[12.5px] text-slate-100 placeholder:text-slate-500 outline-none"
              />
              {modQuery && (
                <button
                  onClick={() => setModQuery('')}
                  className="shrink-0 text-[11px] text-slate-500 hover:text-slate-300"
                >
                  清除
                </button>
              )}
            </label>

            <div className="mb-3 flex flex-wrap gap-2">
              <GhostButton onClick={() => void cmc.openInstanceFolder(versionId, 'mods')}>
                打开文件夹
              </GhostButton>
              <GhostButton
                disabled={modBusy}
                onClick={() => {
                  void (async () => {
                    setModBusy(true)
                    try {
                      const result = await cmc.installModsFromFile(versionId)
                      apply(result.detail)
                      setModNotice(result.copied > 0 ? `已导入 ${result.copied} 个 Mod` : '没有新增文件（同名 jar 已跳过）')
                      onChanged()
                    } catch (error) {
                      onError(error instanceof Error ? error.message : String(error))
                    } finally {
                      setModBusy(false)
                    }
                  })()
                }}
              >
                从文件安装
              </GhostButton>
              <GhostButton onClick={() => onOpenResource('mod')}>下载新 Mod</GhostButton>
              <GhostButton
                disabled={modBusy || detail.mods.length === 0}
                onClick={() => {
                  void (async () => {
                    setModBusy(true)
                    try {
                      const allEnabled = detail.mods.every((mod) => mod.enabled)
                      apply(await cmc.setAllModsEnabled(versionId, !allEnabled))
                      onError(null)
                    } catch (error) {
                      onError(error instanceof Error ? error.message : String(error))
                    } finally {
                      setModBusy(false)
                    }
                  })()
                }}
              >
                {detail.mods.length > 0 && detail.mods.every((mod) => mod.enabled) ? '全选（禁用）' : '全选（启用）'}
              </GhostButton>
            </div>

            {modNotice && (
              <p className="mb-2 text-[11px] text-emerald-400/90">{modNotice}</p>
            )}

            <div className="mb-2 flex items-center justify-between">
              <div className="flex items-center gap-2">
                <span className="rounded-full bg-accent/15 px-2.5 py-0.5 text-[11px] font-medium text-accent">
                  全部 ({detail.mods.length})
                </span>
                {modQuery.trim() && (
                  <span className="text-[11px] text-slate-500">筛选 {visibleMods.length}</span>
                )}
              </div>
              <div className="flex items-center gap-2 text-[11px] text-slate-500">
                {checkingUpdates && <span>检查更新中…</span>}
                <button
                  className="text-slate-400 transition hover:text-accent disabled:opacity-50"
                  disabled={checkingUpdates || detail.mods.length === 0}
                  onClick={() => void onCheckUpdates()}
                >
                  检查更新
                </button>
              </div>
            </div>

            {updateReport && (
              <div className="mb-2 rounded-lg border border-ink-700 bg-ink-850 px-3 py-2 text-[11px]">
                {updateReport.error ? (
                  <span className="text-red-400">检查失败：{updateReport.error}</span>
                ) : updateReport.updates.length === 0 ? (
                  <span className="text-slate-500">
                    已检查 {updateReport.known}/{updateReport.total} 个模组，都是最新版本。
                  </span>
                ) : (
                  <>
                    <div className="mb-1 flex items-center gap-2">
                      <span className="text-accent">{updateReport.updates.length} 个模组有新版</span>
                      <button
                        className="rounded border border-ink-600 px-2 py-0.5 text-[11px] text-slate-300 transition hover:border-accent-dim hover:text-accent disabled:opacity-50"
                        disabled={applyingUpdates}
                        onClick={() => void onApplyUpdates()}
                      >
                        {applyingUpdates ? '正在更新…' : '全部更新'}
                      </button>
                      {applyResult && (
                        <span className="text-slate-500">
                          成功 {applyResult.updated} 个
                          {applyResult.failed.length > 0 && `，失败 ${applyResult.failed.length} 个`}
                          {applyResult.backupDir && '（旧文件已备份）'}
                        </span>
                      )}
                    </div>
                    <ul className="max-h-40 space-y-1 overflow-y-auto pr-1">
                      {updateReport.updates.map((update) => (
                        <li key={update.file} className="flex items-center gap-2">
                          <span className="min-w-0 flex-1 truncate text-slate-300" title={update.file}>
                            {update.name}
                          </span>
                          <span className="shrink-0 text-slate-500">
                            {update.currentVersion} → {update.latestVersion}
                          </span>
                          {update.releaseType !== 'release' && (
                            <span className="shrink-0 rounded bg-amber-950 px-1 text-[10px] text-amber-400">
                              {update.releaseType === 'beta' ? '测试版' : '内测版'}
                            </span>
                          )}
                          <a
                            className="shrink-0 text-accent hover:underline"
                            href={update.pageUrl}
                            rel="noreferrer"
                            target="_blank"
                          >
                            Modrinth
                          </a>
                        </li>
                      ))}
                    </ul>
                  </>
                )}
              </div>
            )}

            {detail.mods.length === 0 ? (
              <p className="text-[11px] text-slate-500">
                这个版本还没有模组。点「从文件安装」选一个 .jar，或去资源中心一键下载。
              </p>
            ) : visibleMods.length === 0 ? (
              <p className="text-[11px] text-slate-500">没有匹配「{modQuery}」的 Mod。</p>
            ) : (
              <ul className="max-h-[26rem] space-y-1 overflow-y-auto pr-2">
                {visibleMods.map((mod) => {
                  const expanded = openMod === mod.file
                  const icon = modIcons[mod.file] ?? (expanded ? modInfo?.iconUrl : null)
                  return (
                  <li key={mod.file} className="rounded-lg transition hover:bg-ink-850">
                    <div
                      className="flex cursor-pointer items-start gap-3 px-2 py-2"
                      onClick={() => void openModDetail(mod.file)}
                      title={expanded ? '收起详情' : '点开查看详情'}
                    >
                      {icon ? (
                        <img
                          src={icon}
                          alt=""
                          className="mt-0.5 h-8 w-8 shrink-0 rounded-md border border-ink-700 bg-ink-850 object-cover"
                        />
                      ) : (
                        <IconCube className="mt-0.5 h-8 w-8 shrink-0 rounded-md border border-ink-700 bg-ink-850 p-1.5 text-slate-500" />
                      )}
                      <div className="min-w-0 flex-1">
                        <div
                          className={`truncate text-[12.5px] ${mod.enabled ? 'text-slate-200' : 'text-slate-500 line-through'}`}
                          title={modStyle === 'file-first' ? mod.file : mod.name}
                        >
                          {modStyle === 'file-first' ? mod.file : mod.name}
                        </div>
                        <div className="truncate text-[11px] text-slate-500">{mod.file}</div>
                        <div className="mt-0.5 flex items-center gap-2 text-[10.5px] text-slate-600">
                          <span>{formatSize(mod.size)}</span>
                          <span>·</span>
                          <span className={mod.enabled ? 'text-emerald-400/80' : 'text-slate-500'}>
                            {mod.enabled ? '已启用' : '已禁用'}
                          </span>
                        </div>
                      </div>
                      <label
                        className="relative mt-1 inline-flex h-5 w-9 shrink-0 cursor-pointer items-center"
                        onClick={(event) => event.stopPropagation()}
                      >
                        <input
                          type="checkbox"
                          className="peer sr-only"
                          checked={mod.enabled}
                          onChange={(event) => void toggleMod(mod.file, event.target.checked)}
                        />
                        <span className="h-5 w-9 rounded-full bg-ink-700 transition peer-checked:bg-accent" />
                        <span className="absolute left-0.5 h-4 w-4 rounded-full bg-slate-100 shadow-sm transition peer-checked:translate-x-4" />
                      </label>
                    </div>
                    {expanded && (
                      <div className="mx-2 mb-2 rounded-lg border border-ink-700 bg-ink-850 px-3 py-2 text-[11px] leading-relaxed text-slate-400">
                        {modInfoLoading ? (
                          <span className="text-slate-500">正在从 Modrinth 读取详情…</span>
                        ) : modInfo?.found ? (
                          <>
                            <div className="flex items-center gap-2">
                              <span className="text-[12px] text-slate-200">{modInfo.title}</span>
                              <span className="text-slate-600">{modInfo.versionNumber}</span>
                            </div>
                            {modInfo.description && (
                              <p className="mt-1 text-slate-400">{modInfo.description}</p>
                            )}
                            {modInfo.categories.length > 0 && (
                              <div className="mt-1 flex flex-wrap gap-1">
                                {modInfo.categories.map((category) => (
                                  <span
                                    key={category}
                                    className="rounded bg-ink-800 px-1.5 py-0.5 text-[10px] text-slate-400"
                                  >
                                    {category}
                                  </span>
                                ))}
                              </div>
                            )}
                            <div className="mt-1 text-slate-500">
                              文件：{mod.file} · {formatSize(mod.size)}
                              {modInfo.loaders.length > 0 && ` · ${modInfo.loaders.join(' / ')}`}
                            </div>
                            {modInfo.pageUrl && (
                              <a
                                className="mt-1 inline-block text-accent hover:underline"
                                href={modInfo.pageUrl}
                                rel="noreferrer"
                                target="_blank"
                              >
                                在 Modrinth 查看
                              </a>
                            )}
                          </>
                        ) : (
                          <>
                            <div>文件：{mod.file}</div>
                            <div className="mt-0.5">大小：{formatSize(mod.size)}</div>
                            <div className="mt-0.5">
                              Modrinth 上没有这个 jar 的记录（可能是私改包或 CurseForge 独占）。
                            </div>
                          </>
                        )}
                      </div>
                    )}
                  </li>
                  )
                })}
              </ul>
            )}
          </div>
          </>
          )}

          {section === 'export' && (
            <ExportPanel
              detail={detail}
              onError={onError}
              onNotice={setNotice}
              onOpenHelp={() => onOpenHelp?.()}
            />
          )}

          {section === 'shortcuts' && (
          <>
          {/* 快捷方式 */}
          <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
            <h2 className="mb-3 text-sm font-semibold text-slate-200">快捷方式</h2>
            <div className="grid grid-cols-2 gap-2">
              <GhostButton onClick={() => void cmc.openInstanceFolder(versionId, 'version')}>
                版本文件夹
              </GhostButton>
              <GhostButton onClick={() => void cmc.openInstanceFolder(versionId, 'saves')}>
                存档文件夹
              </GhostButton>
              <GhostButton onClick={() => void cmc.openInstanceFolder(versionId, 'mods')}>
                Mod 文件夹
              </GhostButton>
              <GhostButton onClick={() => void cmc.openInstanceFolder(versionId, 'logs')}>
                日志文件夹
              </GhostButton>
            </div>
            <p className="mt-3 break-all text-[10px] text-slate-600">游戏目录：{detail.gameDir}</p>
          </div>
          </>
          )}

          {section === 'resourcepacks' && (
            <VersionFolderPanel
              versionId={versionId}
              folder="resourcepacks"
              title="资源包"
              kind="resourcepack"
              onOpenResource={onOpenResource}
              onError={onError}
              onChanged={onChanged}
            />
          )}

          {section === 'shaderpacks' && (
            <VersionFolderPanel
              versionId={versionId}
              folder="shaderpacks"
              title="光影"
              kind="shader"
              onOpenResource={onOpenResource}
              onError={onError}
              onChanged={onChanged}
            />
          )}

          {section === 'datapacks' && (
            <VersionFolderPanel
              versionId={versionId}
              folder="datapacks"
              title="数据包"
              kind="datapack"
              onOpenResource={onOpenResource}
              onError={onError}
              onChanged={onChanged}
            />
          )}

          {section === 'schematics' && (
            <VersionFolderPanel
              versionId={versionId}
              folder="schematics"
              title="投影"
              kind={null}
              onOpenResource={onOpenResource}
              onError={onError}
              onChanged={onChanged}
            />
          )}

          {section === 'screenshots' && <ScreenshotPanel versionId={versionId} onError={onError} />}
          </div>
        </div>
      )}
    </div>
  )
}

function GhostButton({
  children,
  onClick,
  disabled
}: {
  children: React.ReactNode
  onClick: () => void
  disabled?: boolean
}): React.JSX.Element {
  return (
    <button
      disabled={disabled}
      onClick={onClick}
      className="rounded-lg border border-ink-600 px-3 py-1.5 text-xs text-slate-200 transition hover:border-accent-dim hover:text-accent disabled:cursor-not-allowed disabled:opacity-50"
    >
      {children}
    </button>
  )
}

/** One tile of the icon gallery: 40px preview plus its label. */
function IconChoice({
  label,
  preview,
  active,
  onClick
}: {
  label: string
  preview: React.ReactNode
  active: boolean
  onClick: () => void
}): React.JSX.Element {
  return (
    <button
      onClick={onClick}
      className={`flex flex-col items-center gap-1 rounded-lg border p-2 text-[10px] transition ${
        active
          ? 'border-accent-dim bg-ink-800 text-accent'
          : 'border-ink-700 bg-ink-900 text-slate-400 hover:border-accent-dim hover:text-slate-200'
      }`}
    >
      <span className="flex h-10 w-10 items-center justify-center overflow-hidden rounded-md bg-ink-950">
        {preview}
      </span>
      <span className="truncate">{label}</span>
    </button>
  )
}

function formatSize(bytes: number): string {  if (bytes >= 1024 * 1024) return `${(bytes / 1024 / 1024).toFixed(1)} MB`
  if (bytes >= 1024) return `${Math.round(bytes / 1024)} KB`
  return `${bytes} B`
}

/** Same whitespace split the main process applies before saving JVM args. */
function splitArgs(text: string): string[] {
  return text
    .split(/\s+/)
    .map((part) => part.trim())
    .filter(Boolean)
}
