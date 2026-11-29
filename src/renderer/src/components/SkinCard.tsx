import { useCallback, useEffect, useState } from 'react'
import * as cmc from '../lib/api'

/**
 * 「离线皮肤」卡片：预览 / 选择 / 应用 / 清除。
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
      } else {
        setDataUrl(null)
      }
    } catch (error) {
      onError(String(error))
    }
  }, [onError])

  useEffect(() => {
    void load()
  }, [load])

  const choose = async (): Promise<void> => {
    if (!accountId) return
    setBusy(true)
    try {
      const skin = await cmc.chooseSkin(accountId)
      if (skin) {
        setDataUrl(skin.dataUrl)
        setApplied(null)
        onError(null)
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
      setApplied(null)
      onError(null)
    } catch (error) {
      onError(String(error))
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <div className="mb-3 flex items-center justify-between">
        <h2 className="text-sm font-semibold text-slate-200">离线皮肤</h2>
        <span className="text-[11px] text-slate-500">{accountName || '未选择账户'}</span>
      </div>

      <div className="flex items-start gap-4">
        <div className="flex h-24 w-24 shrink-0 items-center justify-center rounded-lg border border-ink-700 bg-ink-850">
          {dataUrl ? (
            <img
              src={dataUrl}
              alt="皮肤预览"
              className="h-20 w-20 object-contain"
              style={{ imageRendering: 'pixelated' }}
            />
          ) : (
            <span className="px-2 text-center text-[11px] text-slate-600">还没有选皮肤</span>
          )}
        </div>

        <div className="min-w-0 flex-1">
          <div className="flex flex-wrap gap-2">
            <button
              className="rounded-lg border border-ink-600 px-3 py-1.5 text-[11px] text-slate-300 transition hover:border-accent-dim hover:text-accent disabled:opacity-50"
              disabled={busy || !accountId}
              onClick={() => void choose()}
            >
              选择图片…
            </button>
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
            需要 64×64（或旧版 64×32）PNG。离线账户只能改默认皮肤贴图：整合包自带 CustomSkinLoader
            时会额外写一份 LocalSkin，效果更稳。
          </p>
          {applied && <p className="mt-1 text-[11px] text-emerald-400">{applied}</p>}
        </div>
      </div>
    </div>
  )
}
