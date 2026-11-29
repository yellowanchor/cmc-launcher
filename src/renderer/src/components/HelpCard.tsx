import { useState } from 'react'
import gettingStarted from '../help/getting-started.md?raw'
import modpack from '../help/modpack.md?raw'
import javaHelp from '../help/java.md?raw'
import troubleshooting from '../help/troubleshooting.md?raw'

const TOPICS = [
  { id: 'start', label: '第一次启动', body: gettingStarted },
  { id: 'modpack', label: '装整合包', body: modpack },
  { id: 'java', label: 'Java 与内存', body: javaHelp },
  { id: 'issues', label: '出问题了', body: troubleshooting }
] as const

/** Tiny inline formatter: **bold**, `code`, [text](url). Keeps the docs plain. */
function inline(text: string): React.ReactNode[] {
  const out: React.ReactNode[] = []
  const pattern = /(\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\([^)]+\))/g
  let last = 0
  let match: RegExpExecArray | null
  while ((match = pattern.exec(text))) {
    if (match.index > last) out.push(text.slice(last, match.index))
    const token = match[0]
    if (token.startsWith('**')) out.push(<strong key={match.index}>{token.slice(2, -2)}</strong>)
    else if (token.startsWith('`')) out.push(<code key={match.index} className="rounded bg-ink-850 px-1 text-[11px] text-slate-300">{token.slice(1, -1)}</code>)
    else {
      const m = /\[([^\]]+)\]\(([^)]+)\)/.exec(token)
      out.push(
        <a key={match.index} href={m?.[2]} target="_blank" rel="noreferrer" className="text-accent hover:underline">
          {m?.[1]}
        </a>
      )
    }
    last = match.index + token.length
  }
  if (last < text.length) out.push(text.slice(last))
  return out
}

/** Renders the subset of Markdown the help docs actually use. */
function Markdown({ source }: { source: string }) {
  const blocks: React.ReactNode[] = []
  const lines = source.split('\n')
  let list: string[] = []
  const flush = (): void => {
    if (list.length === 0) return
    blocks.push(
      <ul key={`ul-${blocks.length}`} className="my-2 flex list-disc flex-col gap-1 pl-5">
        {list.map((item, index) => (
          <li key={index}>{inline(item)}</li>
        ))}
      </ul>
    )
    list = []
  }
  lines.forEach((raw, index) => {
    const line = raw.trimEnd()
    if (!line.trim()) {
      flush()
      return
    }
    if (line.startsWith('- ')) {
      list.push(line.slice(2))
      return
    }
    flush()
    if (line.startsWith('### ')) blocks.push(<h4 key={index} className="mt-3 text-[12.5px] font-semibold text-slate-200">{inline(line.slice(4))}</h4>)
    else if (line.startsWith('## ')) blocks.push(<h3 key={index} className="mt-3 text-[13px] font-semibold text-slate-200">{inline(line.slice(3))}</h3>)
    else if (line.startsWith('# ')) blocks.push(<h2 key={index} className="mb-1 text-sm font-semibold text-slate-100">{inline(line.slice(2))}</h2>)
    else if (line.startsWith('> ')) blocks.push(<p key={index} className="my-2 border-l-2 border-ink-600 pl-3 text-[11.5px] text-slate-400">{inline(line.slice(2))}</p>)
    else blocks.push(<p key={index} className="my-1.5 text-[11.5px] leading-relaxed text-slate-400">{inline(line)}</p>)
  })
  flush()
  return <div>{blocks}</div>
}

/** 更多 → 帮助: topic list on the left, rendered Markdown on the right. */
export function HelpCard(): React.JSX.Element {
  const [topic, setTopic] = useState<(typeof TOPICS)[number]['id']>('start')
  const active = TOPICS.find((item) => item.id === topic) ?? TOPICS[0]
  return (
    <div className="rounded-xl border border-ink-700 bg-ink-900 p-4">
      <h2 className="mb-2 text-sm font-semibold text-slate-200">帮助</h2>
      <div className="flex flex-wrap gap-1.5">
        {TOPICS.map((item) => (
          <button
            key={item.id}
            onClick={() => setTopic(item.id)}
            className={`rounded-lg border px-2.5 py-1 text-[11px] transition ${
              item.id === topic
                ? 'border-accent-dim bg-ink-800 text-accent'
                : 'border-ink-600 text-slate-300 hover:border-accent-dim hover:text-accent'
            }`}
          >
            {item.label}
          </button>
        ))}
      </div>
      <div className="mt-3 max-h-72 overflow-y-auto rounded-lg border border-ink-700 bg-ink-850 px-3 py-2">
        <Markdown source={active.body} />
      </div>
    </div>
  )
}
