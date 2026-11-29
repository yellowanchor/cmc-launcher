/**
 * Search/task waiting indicator: a pixel-art Minecraft zombie jogging around a
 * dotted ring. Pure CSS transforms so it costs nothing while the IPC search is
 * in flight; the sprite is drawn with SVG rects (no ripped game textures).
 */
import type { ReactElement } from 'react'

export function ZombieLoader({
  label = '正在搜索…',
  hint
}: {
  label?: string
  hint?: string
}): ReactElement {
  return (
    <div className="flex flex-col items-center gap-3">
      <div className="relative h-[104px] w-[104px]">
        {/* track */}
        <svg viewBox="0 0 104 104" className="absolute inset-0 h-full w-full opacity-60">
          <circle
            cx="52"
            cy="52"
            r="30"
            fill="none"
            stroke="rgb(71 85 105)"
            strokeWidth="1"
            strokeDasharray="2 4"
          />
          <circle cx="52" cy="52" r="30" fill="none" stroke="rgb(16 185 129 / 0.35)" strokeWidth="1" />
        </svg>
        {/* offset-path keeps the zombie on the ring without nested rotations;
            the inner flip only mirrors the sprite on the left-hand half. */}
        <div className="zombie-runner">
          <div className="zombie-flip">
            <div className="zombie-body">
              <svg
                viewBox="0 0 16 24"
                className="h-full w-full [image-rendering:pixelated]"
                shapeRendering="crispEdges"
                aria-hidden
              >
                {/* hair / scalp */}
                <g fill="rgb(46 74 24)">
                  <rect x="3" y="0" width="10" height="2" />
                  <rect x="3" y="1" width="2" height="2" />
                  <rect x="11" y="1" width="2" height="2" />
                </g>
                {/* head */}
                <g fill="rgb(106 142 57)">
                  <rect x="4" y="2" width="8" height="6" />
                </g>
                {/* face: sunken eyes + jaw line */}
                <g fill="rgb(28 42 18)">
                  <rect x="4" y="4" width="2" height="2" />
                  <rect x="10" y="4" width="2" height="2" />
                  <rect x="6" y="7" width="4" height="1" />
                </g>
                {/* torso (torn cyan shirt) */}
                <g fill="rgb(41 122 114)">
                  <rect x="4" y="8" width="8" height="7" />
                </g>
                <g fill="rgb(24 84 78)">
                  <rect x="4" y="13" width="2" height="2" />
                  <rect x="9" y="14" width="3" height="1" />
                </g>
                {/* arms swing opposite the legs */}
                <g className="zombie-arm-back" fill="rgb(94 128 50)">
                  <rect x="2" y="8" width="2" height="7" />
                  <rect x="1" y="14" width="2" height="2" />
                </g>
                <g className="zombie-arm-front" fill="rgb(106 142 57)">
                  <rect x="12" y="8" width="2" height="7" />
                  <rect x="13" y="14" width="2" height="2" />
                </g>
                {/* legs */}
                <g className="zombie-leg-back" fill="rgb(38 58 110)">
                  <rect x="4" y="15" width="3" height="7" />
                  <rect x="3" y="21" width="4" height="2" />
                </g>
                <g className="zombie-leg-front" fill="rgb(46 68 126)">
                  <rect x="9" y="15" width="3" height="7" />
                  <rect x="9" y="21" width="4" height="2" />
                </g>
              </svg>
            </div>
          </div>
        </div>
      </div>
      <div className="text-center">
        <p className="text-xs text-slate-300">{label}</p>
        {hint && <p className="mt-1 text-[11px] text-slate-500">{hint}</p>}
      </div>
    </div>
  )
}
