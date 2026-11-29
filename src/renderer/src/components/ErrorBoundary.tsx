import { Component, type ErrorInfo, type ReactNode } from 'react'

interface Props {
  children: ReactNode
}

interface State {
  error: Error | null
}

/**
 * Last line of defence for the renderer.
 *
 * Without a boundary, one thrown error unmounts the whole React tree and the
 * window turns white — which reads to the user as "the launcher froze". This
 * keeps the shell alive, shows the message and offers a reload.
 */
export default class ErrorBoundary extends Component<Props, State> {
  state: State = { error: null }

  static getDerivedStateFromError(error: Error): State {
    return { error }
  }

  componentDidCatch(error: Error, info: ErrorInfo): void {
    console.error('renderer crashed', error, info.componentStack)
  }

  render(): ReactNode {
    const { error } = this.state
    if (!error) return this.props.children
    return (
      <div className="flex h-full items-center justify-center p-6">
        <div className="w-full max-w-lg rounded-xl border border-ink-700 bg-ink-900 p-5">
          <h2 className="text-sm font-semibold text-rose-300">界面出错了</h2>
          <p className="mt-2 text-[12.5px] leading-relaxed text-slate-400">
            这一页渲染时抛了异常，启动器本身没有退出。可以点下面重新加载；如果反复出现，把这段文字发给我。
          </p>
          <pre className="mt-3 max-h-40 overflow-auto rounded-lg bg-ink-950 p-3 text-[11px] leading-relaxed text-slate-300">
            {error.message}
            {error.stack ? `\n\n${error.stack.split('\n').slice(1, 5).join('\n')}` : ''}
          </pre>
          <button className="btn mt-4" onClick={() => window.location.reload()}>
            重新加载界面
          </button>
        </div>
      </div>
    )
  }
}
