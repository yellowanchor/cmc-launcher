import { useEffect, useRef, useState } from 'react'
import type { LocalVersionInfo } from '@shared/types'
import { IconTrash } from './Icons'
import { VersionIcon } from './LoaderIcons'

interface Props {
  versions: LocalVersionInfo[]
  current: LocalVersionInfo | undefined
  /** One icon URL per version id (custom art first, loader art second). */
  icons: Record<string, string | null>
  label: (version: LocalVersionInfo) => string
  onSelect: (id: string) => void
  onDelete: (version: LocalVersionInfo) => void
}

/**
 * Version dropdown with a delete button per row. A native `<select>` cannot host
 * buttons, so this is a small popup list — same information, but each row can
 * carry its own actions (PCL's version switcher works the same way).
 */
export function VersionPicker({ versions, current, icons, label, onSelect, onDelete }: Props): React.JSX.Element {
  const [open, setOpen] = useState(false)
  const rootRef = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    if (!open) return
    const onDown = (event: MouseEvent): void => {
      if (rootRef.current && !rootRef.current.contains(event.target as Node)) setOpen(false)
    }
    const onKey = (event: KeyboardEvent): void => {
      if (event.key === 'Escape') setOpen(false)
    }
    window.addEventListener('mousedown', onDown)
    window.addEventListener('keydown', onKey)
    return () => {
      window.removeEventListener('mousedown', onDown)
      window.removeEventListener('keydown', onKey)
    }
  }, [open])

  return (
    <div ref={rootRef} className="relative min-w-0 flex-1">
      <button
        type="button"
        onClick={() => setOpen((value) => !value)}
        className="flex w-full items-center gap-2 rounded-lg border border-ink-600 bg-ink-850 px-3 py-2 text-left text-sm text-slate-100 transition hover:border-ink-500"
      >
        <VersionIcon
          type={current?.loader?.type ?? 'vanilla'}
          iconUrl={current ? icons[current.id] ?? null : null}
          className="h-7 w-7 shrink-0"
        />
        <span className="min-w-0 flex-1 truncate">
          {current ? label(current) : '还没有安装版本'}
        </span>
        {current && !current.installed && (
          <span className="shrink-0 text-[10px] text-amber-500">未完整</span>
        )}
        <span className={`text-[10px] text-slate-500 transition ${open ? 'rotate-180' : ''}`}>▾</span>
      </button>

      {open && (
        <div className="absolute left-0 right-0 z-30 mt-1 max-h-72 overflow-y-auto rounded-lg border border-ink-600 bg-ink-900 p-1 shadow-xl shadow-black/40">
          {versions.map((version) => {
            const active = version.id === current?.id
            return (
              <div
                key={version.id}
                className={`group flex items-center gap-2 rounded px-1.5 py-1 ${
                  active ? 'bg-ink-800' : 'hover:bg-ink-850'
                }`}
              >
                <button
                  type="button"
                  onClick={() => {
                    onSelect(version.id)
                    setOpen(false)
                  }}
                  className={`flex min-w-0 flex-1 items-center gap-2 rounded px-1 py-1 text-left text-[12.5px] ${
                    active ? 'text-accent' : 'text-slate-300'
                  }`}
                >
                  <VersionIcon
                    type={version.loader?.type ?? 'vanilla'}
                    iconUrl={icons[version.id] ?? null}
                    className="h-6 w-6 shrink-0"
                  />
                  <span className="min-w-0 flex-1 truncate">{label(version)}</span>
                  {!version.installed && (
                    <span className="shrink-0 text-[10px] text-amber-500">未完整</span>
                  )}
                </button>
                <button
                  type="button"
                  title={`删除 ${version.name || version.id}`}
                  onClick={(event) => {
                    event.stopPropagation()
                    onDelete(version)
                  }}
                  className="shrink-0 rounded p-1 text-slate-600 transition hover:bg-red-950 hover:text-red-400"
                >
                  <IconTrash className="h-3.5 w-3.5" />
                </button>
              </div>
            )
          })}
        </div>
      )}
    </div>
  )
}
