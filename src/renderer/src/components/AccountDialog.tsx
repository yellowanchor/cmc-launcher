import { useCallback, useEffect, useState } from 'react'
import * as cmc from '../lib/api'
import type { AccountsView } from '../lib/api'
import SkinAvatar from './SkinAvatar'
import SkinPreview from './SkinPreview'

export type AccountDialogMode = 'skin' | 'rename' | 'switch' | null

type SkinChoice = 'random' | 'steve' | 'alex' | 'custom'

const SKIN_CHOICES: Array<{ id: SkinChoice; label: string }> = [
  { id: 'random', label: '随机' },
  { id: 'steve', label: 'Steve' },
  { id: 'alex', label: 'Alex' },
  { id: 'custom', label: '自定义' }
]

const TYPE_LABEL: Record<string, string> = { offline: '离线账户', msa: '正版账户', authlib: '皮肤站账户' }

/**
 * Home-page account popups: skin & cape, edit profile, switch account.
 *
 * Skins are account-level (`CMC/skins/<id>.png`); applying them to the game still
 * writes a resource pack into a version, so the skin tab offers both steps and
 * explains the difference instead of silently touching every instance.
 */
export default function AccountDialog({
  mode,
  accountId,
  accountName,
  skins = {},
  versionId,
  accounts,
  current,
  onClose,
  onChanged,
  onError
}: {
  mode: AccountDialogMode
  accountId: string | null
  accountName: string
  /** Cached skin data URL per account id (offline only). */
  skins?: Record<string, string | null>
  versionId: string | null
  accounts: Array<{ id: string; name: string; type: string }>
  current: string | null
  onClose: () => void
  onChanged: (view: AccountsView) => void
  onError: (message: string | null) => void
}): React.JSX.Element | null {
  const [skin, setSkin] = useState<{ dataUrl: string | null; preset: string | null } | null>(null)
  const [busy, setBusy] = useState<SkinChoice | 'apply' | 'rename' | 'custom' | null>(null)
  const [name, setName] = useState(accountName)
  const [status, setStatus] = useState<string | null>(null)
  const [back, setBack] = useState(false)

  const reloadSkin = useCallback(async () => {
    if (!accountId) {
      setSkin(null)
      return
    }
    try {
      const view = await cmc.getSkin(accountId)
      setSkin(view ? { dataUrl: view.dataUrl, preset: view.preset } : null)
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }, [accountId, onError])

  // Clear the hint only when the popup changes; renaming updates accountName and
  // must keep the "名字已更新" line visible.
  useEffect(() => {
    setStatus(null)
  }, [mode])

  useEffect(() => {
    if (mode === 'rename') setName(accountName)
  }, [mode, accountName])

  useEffect(() => {
    if (mode === 'skin') void reloadSkin()
  }, [mode, reloadSkin])

  if (!mode) return null

  const pickSkin = async (choice: SkinChoice) => {
    if (!accountId) return
    setBusy(choice)
    setStatus(null)
    try {
      if (choice === 'custom') {
        const view = await cmc.chooseSkin(accountId)
        if (!view) return
        setSkin({ dataUrl: view.dataUrl, preset: view.preset })
        setStatus('已保存自定义皮肤')
      } else {
        const view = await cmc.presetSkin(accountId, choice)
        if (view) setSkin({ dataUrl: view.dataUrl, preset: view.preset })
        setStatus(choice === 'random' ? '已随机挑了一张内置皮肤' : `已换成 ${choice === 'steve' ? 'Steve' : 'Alex'}`)
      }
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(null)
    }
  }

  const applyToVersion = async () => {
    if (!accountId || !versionId) return
    setBusy('apply')
    try {
      await cmc.applySkin(versionId, accountId)
      setStatus('已装成资源包，进游戏后重新加载即可看到')
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(null)
    }
  }

  const submitRename = async () => {
    if (!accountId) return
    setBusy('rename')
    try {
      onChanged(await cmc.accounts.rename(accountId, name))
      setStatus('名字已更新')
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    } finally {
      setBusy(null)
    }
  }

  const switchTo = async (id: string) => {
    try {
      onChanged(await cmc.accounts.select(id))
      onClose()
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }

  const remove = async (id: string) => {
    try {
      onChanged(await cmc.accounts.remove(id))
    } catch (error) {
      onError(error instanceof Error ? error.message : String(error))
    }
  }

  return (
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-black/60 p-6"
      onMouseDown={(event) => {
        if (event.target === event.currentTarget) onClose()
      }}
    >
      <div className="w-[500px] max-w-full rounded-xl border border-ink-700 bg-ink-900 p-4 shadow-float">
        <div className="mb-3 flex items-center justify-between">
          <h3 className="text-sm font-semibold text-slate-200">
            {mode === 'skin' ? '皮肤与披风' : mode === 'rename' ? '修改信息' : '切换账户'}
          </h3>
          <button className="text-slate-500 hover:text-slate-200" onClick={onClose}>
            ✕
          </button>
        </div>

        {mode === 'skin' && (
          <div className="space-y-3">
            <div className="flex items-start gap-3">
              <div className="flex shrink-0 flex-col items-center gap-1.5">
                <div className="flex h-[248px] w-[172px] items-center justify-center rounded-lg border border-ink-700 bg-ink-850">
                  {skin?.dataUrl ? (
                    <SkinPreview
                      key={back ? 'back' : 'front'}
                      dataUrl={skin.dataUrl}
                      slim={skin.preset === 'alex'}
                      back={back}
                      className="skin-flip h-[240px] w-[163px]"
                    />
                  ) : (
                    <span className="px-2 text-center text-[11px] text-slate-600">还没有皮肤</span>
                  )}
                </div>
                <button
                  className="w-full rounded-lg border border-ink-600 px-2 py-1 text-[11px] text-slate-400 transition hover:border-accent-dim hover:text-accent disabled:opacity-40"
                  disabled={!skin?.dataUrl}
                  onClick={() => setBack((value) => !value)}
                  title="正面 / 背面切换"
                >
                  {back ? '看正面' : '旋转看背面'}
                </button>
              </div>
              <div className="min-w-0 flex-1">
                <div className="truncate text-sm text-slate-100">{accountName}</div>
                <div className="mt-0.5 text-[11px] text-slate-500">
                  {skin?.preset === 'steve' ? '内置 Steve' : skin?.preset === 'alex' ? '内置 Alex' : skin?.dataUrl ? '自定义皮肤' : '未设置'}
                </div>
                <div className="mt-2 flex flex-wrap gap-1.5">
                  {SKIN_CHOICES.map((choice) => (
                    <button
                      key={choice.id}
                      disabled={busy !== null}
                      onClick={() => void pickSkin(choice.id)}
                      className={`rounded-lg border px-2.5 py-1.5 text-[11px] transition disabled:opacity-40 ${
                        skin?.preset === choice.id
                          ? 'border-accent-dim bg-accent/10 text-accent'
                          : 'border-ink-600 text-slate-300 hover:border-accent-dim hover:text-accent'
                      }`}
                    >
                      {busy === choice.id ? '处理中…' : choice.label}
                    </button>
                  ))}
                </div>
                <button
                  disabled={!versionId || !skin?.dataUrl || busy !== null}
                  onClick={() => void applyToVersion()}
                  className="mt-2 rounded-lg border border-accent-dim px-2.5 py-1.5 text-[11px] text-accent transition hover:bg-accent/10 disabled:opacity-40"
                >
                  {busy === 'apply' ? '写入中…' : '应用到当前版本'}
                </button>
                <p className="mt-2 text-[10px] leading-relaxed text-slate-500">
                  皮肤保存在账户上；「应用到当前版本」会写进该版本资源包（装 CustomSkinLoader 时另写 LocalSkin）。
                </p>
              </div>
            </div>
            {status && <p className="text-[11px] text-accent">{status}</p>}
          </div>
        )}

        {mode === 'rename' && (
          <div className="space-y-3">
            <label className="block text-[11px] text-slate-400">玩家名（3–16 位字母 / 数字 / 下划线）</label>
            <input
              value={name}
              autoFocus
              onChange={(event) => setName(event.target.value)}
              onKeyDown={(event) => {
                if (event.key === 'Enter') void submitRename()
              }}
              className="w-full rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-sm text-slate-100 outline-none focus:border-accent-dim"
            />
            <p className="text-[10px] leading-relaxed text-slate-500">
              离线账户的 UUID 由名字推导，改名等于换了一个角色；存档里的旧角色不会跟着改。
            </p>
            <div className="flex justify-end gap-2">
              <button className="rounded-lg border border-ink-600 px-3 py-1.5 text-[11px] text-slate-300" onClick={onClose}>
                取消
              </button>
              <button
                disabled={busy === 'rename'}
                onClick={() => void submitRename()}
                className="rounded-lg bg-accent px-3 py-1.5 text-[11px] font-semibold text-ink-950 disabled:opacity-40"
              >
                {busy === 'rename' ? '保存中…' : '保存'}
              </button>
            </div>
            {status && <p className="text-[11px] text-accent">{status}</p>}
          </div>
        )}

        {mode === 'switch' && (
          <div className="space-y-2">
            {accounts.map((account) => (
              <div
                key={account.id}
                className={`flex items-center gap-2 rounded-lg border p-2 ${
                  account.id === current ? 'border-accent-dim bg-accent/5' : 'border-ink-700'
                }`}
              >
                <SkinAvatar
                  dataUrl={skins[account.id] ?? null}
                  seed={account.name}
                  size={32}
                  className="h-8 w-8 rounded border border-ink-600 bg-ink-850"
                />
                <div className="min-w-0 flex-1">
                  <div className="truncate text-[12.5px] text-slate-100">{account.name}</div>
                  <div className="text-[10px] text-slate-500">{TYPE_LABEL[account.type] ?? account.type}</div>
                </div>
                {account.id === current ? (
                  <span className="text-[10px] text-accent">当前</span>
                ) : (
                  <button
                    className="rounded-lg border border-accent-dim px-2.5 py-1 text-[11px] text-accent hover:bg-accent/10"
                    onClick={() => void switchTo(account.id)}
                  >
                    使用
                  </button>
                )}
                <button
                  title="删除账户"
                  className="text-[11px] text-slate-600 hover:text-rose-300"
                  onClick={() => void remove(account.id)}
                >
                  删除
                </button>
              </div>
            ))}
            {accounts.length === 0 && <p className="text-[11px] text-slate-500">还没有账户。</p>}
          </div>
        )}
      </div>
    </div>
  )
}
