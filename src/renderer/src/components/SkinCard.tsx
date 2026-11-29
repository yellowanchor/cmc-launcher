import { useCallback, useEffect, useRef, useState } from 'react'
import * as cmc from '../lib/api'

type PresetChoice = 'random' | 'steve' | 'alex' | 'custom'

const PRESETS: Array<{ id: PresetChoice; label: string }> = [
  { id: 'random', label: '随机' },
  { id: 'steve', label: 'Steve' },
  { id: 'alex', label: 'Alex' },
  { id: 'custom', label: '自定义' }
]


/** Front-facing paper-doll render of a 64×64 skin: head, body, arms, legs. */
function SkinPreview({ dataUrl }: { dataUrl: string | null }): React.JSX.Element {
  const canvasRef = useRef<HTMLCanvasElement | null>(null)

  useEffect(() => {
    const canvas = canvasRef.current
    if (!canvas) return
    const context = canvas.getContext('2d')
    if (!context) return
    context.clearRect(0, 0, canvas.width, canvas.height)
    if (!dataUrl) return
    const image = new Image()
    image.onload = () => {
      const scale = 6
      // [sx, sy, sw, sh, dx, dy] — front faces of each body part in the 64×64 sheet.
      const parts: Array<[number, number, number, number, number, number]> = [
        [8, 8, 8, 8, 40, 4], // head
        [20, 20, 8, 12, 40, 52], // torso
        [44, 20, 4, 12, 16, 52], // right arm
        [36, 52, 4, 12, 88, 52], // left arm
        [4, 20, 4, 12, 40, 124], // right leg
        [20, 52, 4, 12, 64, 124] // left leg
      ]
      context.imageSmoothingEnabled = false
      for (const [sx, sy, sw, sh, dx, dy] of parts) {
        context.drawImage(image, sx, sy, sw, sh, dx, dy, sw * scale, sh * scale)
      }
    }
    image.src = dataUrl
  }, [dataUrl])

  return (
    <canvas
      ref={canvasRef}
      width={128}
      height={196}
      className="h-24 w-20"
      style={{ imageRendering: 'pixelated' }}
    />
  )
}

/**
 * 「离线皮肤」卡片：内置 Steve / Alex 贴图 + 自定义 PNG。
 *
 * 离线账户没有皮肤服务器，只能改写默认皮肤贴图：这里把 PNG 装成资源包并写进
 * options.txt；如果版本里装有 CustomSkinLoader，再补一份 LocalSkin 副本。
 */
export default function SkinCard({
  versionId,
  onError
}: {
  versionId: string
  onError: (message: string | null) => void
}): React.JSX.Element {
  const [accountId, setAccountId] = useState<string | null>(null)
  const [accountName, setAccountName] = useState('')
  const [dataUrl, setDataUrl] = useState<string | null>(null)
  const [preset, setPreset] = useState<'steve' | 'alex' | null>(null)
  const [busy, setBusy] = useState(false)
  const [applied, setApplied] = useState<string | null>(null)

  const load = useCallback(async () => {
    try {
      const view = await cmc.accounts.list()
      const current = view.accounts.find((item) => item.id === view.current) ?? view.accounts[0] ?? null
      setAccountId(current?.id ?? null)
      setAccountName(current?.name ?? '')
      if (current) {
        const skin = await cmc.getSkin(current.id)
        setDataUrl(skin?.dataUrl ?? null)
        setPreset(skin?.preset ?? null)
      } else {
        setDataUrl(null)
        setPreset(null)
      }
    } catch (error) {
      onError(String(error))
    }
  }, [onError])

  useEffect(() => {
    void load()
  }, [load])

  const pick = async (choice: PresetChoice): Promise<void> => {
    if (!accountId) return
    setBusy(true)
    try {
      if (choice === 'custom') {
        const skin = await cmc.chooseSkin(accountId)
        if (skin) {
          setDataUrl(skin.dataUrl)
          setPreset(null)
          setApplied(null)
          onError(null)
        }
      } else {
        const skin = await cmc.presetSkin(accountId, choice)
        if (skin) {
          setDataUrl(skin.dataUrl)
          setPreset(skin.preset)
          setApplied(null)
          onError(null)
        }
      }
    } catch (error) {
      onError(String(error))
    } finally {
      setBusy(false)
    }
  }

  const apply = async (): Promise<void> => {
    if (!accountId) return
    setBusy(true)
    try {
      const result = await cmc.applySkin(versionId, accountId)
      setApplied(
        result.csl
          ? '已装成资源包，并写了一份 CustomSkinLoader 本地皮肤。进游戏后重新加载资源包即可看到。'
          : '已装成资源包并加入 options.txt。进游戏后按 F3+T 重载资源包即可看到。'
      )
      onError(null)
    } catch (error) {
      onError(String(error))
    } finally {
      setBusy(false)
    }
  }

  const clear = async (): Promise<void> => {
    if (!accountId) return
    setBusy(true)
    try {
      await cmc.clearSkin(accountId)
      setDataUrl(null)
      setPreset(null)
      setApplied(null)
      onError(null)
    } catch (error) {
      onError(String(error))
    } finally {
      setBusy(false)
    }
  }

  const active: PresetChoice | null = preset ?? (dataUrl ? 'custom' : null)

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex items-center justify-between">
        <h2 className="text-sm font-semibold text-slate-200">离线皮肤</h2>
        <span className="text-[11px] text-slate-500">{accountName || '未选择账户'}</span>
      </div>

      <div className="flex items-start gap-4">
        <div className="flex h-28 w-24 shrink-0 items-center justify-center rounded-lg border border-ink-700 bg-ink-850">
          {dataUrl ? (
            <SkinPreview dataUrl={dataUrl} />
          ) : (
            <span className="px-2 text-center text-[11px] text-slate-600">还没有选皮肤</span>
          )}
        </div>

        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap gap-2">
            {PRESETS.map((item) => (
              <button
                key={item.id}
                className={`rounded-lg border px-3 py-1.5 text-[11px] transition disabled:opacity-50 ${
                  active === item.id
                    ? 'border-accent-dim bg-accent/15 text-accent'
                    : 'border-ink-600 text-slate-300 hover:border-accent-dim hover:text-accent'
                }`}
                disabled={busy || !accountId}
                onClick={() => void pick(item.id)}
                title={
                  item.id === 'steve' || item.id === 'alex'
                    ? '内置的官方默认皮肤，选中后立即写入本地皮肤文件'
                    : undefined
                }
              >
                {item.label}
              </button>
            ))}
          </div>

          <div className="mt-3 flex flex-wrap gap-2">
            <button
              className="rounded-lg bg-accent px-3 py-1.5 text-[11px] font-medium text-ink-950 transition hover:bg-accent/90 disabled:opacity-50"
              disabled={busy || !accountId || !dataUrl}
              onClick={() => void apply()}
            >
              应用到此版本
            </button>
            <button
              className="rounded-lg border border-ink-600 px-3 py-1.5 text-[11px] text-slate-400 transition hover:border-red-500/60 hover:text-red-300 disabled:opacity-50"
              disabled={busy || !dataUrl}
              onClick={() => void clear()}
            >
              清除
            </button>
          </div>

          <p className="mt-2 text-[11px] leading-relaxed text-slate-500">
            Steve / Alex 是内置的 64×64 官方贴图，不用自己找文件；自定义需要 64×64（或旧版 64×32）PNG。
            离线账户只能改默认皮肤贴图：整合包自带 CustomSkinLoader 时会额外写一份 LocalSkin，效果更稳。
          </p>
          {applied && <p className="mt-1 text-[11px] text-emerald-400">{applied}</p>}
        </div>
      </div>
    </div>
  )
}
