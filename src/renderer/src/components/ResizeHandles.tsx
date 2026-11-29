import { useRef } from 'react'
import { resizeWindowEnd, resizeWindowStart } from '../lib/api'

/**
 * Edge / corner resizing for the borderless window.
 *
 * The window is created with `frame: false` AND `thickFrame: false`. Dropping
 * WS_THICKFRAME is what removes the 1px accent border Windows paints around
 * framed windows — that border flashes on launch and comes back whenever DWM
 * recreates the frame (e.g. after a second instance takes focus), which is why
 * painting it away with DWMWA_BORDER_COLOR never held. Without the style the OS
 * also stops resizing the window for us, so these eight invisible strips do it.
 *
 * The strips only say "start" / "end": the main process follows
 * `screen.getCursorScreenPoint()` itself, because the renderer's `screenX` can
 * flip between DIP and physical pixels after a DPI change, while Electron's own
 * APIs stay in DIP.
 */

type Edge = 'n' | 's' | 'e' | 'w' | 'ne' | 'nw' | 'se' | 'sw'

const BAND = 8 // thickness of an edge strip, px
const CORNER = 13 // size of a corner square, px

const EDGE_STYLES: Record<Edge, { className: string; cursor: string }> = {
  n: { className: 'left-[13px] right-[13px] top-0', cursor: 'ns-resize' },
  s: { className: 'left-[13px] right-[13px] bottom-0', cursor: 'ns-resize' },
  w: { className: 'left-0 top-[13px] bottom-[13px]', cursor: 'ew-resize' },
  e: { className: 'right-0 top-[13px] bottom-[13px]', cursor: 'ew-resize' },
  nw: { className: 'left-0 top-0', cursor: 'nwse-resize' },
  ne: { className: 'right-0 top-0', cursor: 'nesw-resize' },
  sw: { className: 'left-0 bottom-0', cursor: 'nesw-resize' },
  se: { className: 'right-0 bottom-0', cursor: 'nwse-resize' }
}

export function ResizeHandles(): React.ReactElement {
  const dragging = useRef(false)

  const begin = (name: Edge) => (event: React.PointerEvent<HTMLDivElement>) => {
    if (event.button !== 0) return
    event.preventDefault()
    event.stopPropagation()
    event.currentTarget.setPointerCapture(event.pointerId)
    dragging.current = true
    void resizeWindowStart(name)
  }

  // Only end on an explicit release: losing pointer capture is normal here
  // because the window itself is being moved under the cursor.
  const finish = (): void => {
    if (!dragging.current) return
    dragging.current = false
    void resizeWindowEnd()
  }

  return (
    <div className="pointer-events-none absolute inset-0 z-[60]">
      {(Object.keys(EDGE_STYLES) as Edge[]).map((name) => {
        const corner = name.length === 2
        const size = corner ? CORNER : BAND
        return (
          <div
            key={name}
            className={`pointer-events-auto absolute ${EDGE_STYLES[name].className}`}
            style={{
              width: name.includes('e') || name.includes('w') ? size : undefined,
              height: name.includes('n') || name.includes('s') ? size : undefined,
              cursor: EDGE_STYLES[name].cursor
            }}
            onPointerDown={begin(name)}
            onPointerUp={finish}
            onPointerCancel={finish}
          />
        )
      })}
    </div>
  )
}
