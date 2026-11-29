import type { CSSProperties, ReactElement } from 'react'

/**
 * Waiting indicator: a 2.5D blocky zombie jogging around a dotted ring.
 *
 * The mob is six CSS-3D cuboids (head, torso, two arms, two legs), each built
 * from six flat faces. That keeps Minecraft's block silhouette but gives the
 * body real depth, so the camera angle shows shaded side faces instead of a
 * flat sprite.
 *
 * The walk cycle deliberately uses `steps(1)` keyframes with four poses: MC
 * animates mobs on a low tick, so limbs snap instead of easing — at 0.8s per
 * cycle that is ~5 poses per second.
 */

interface BoxProps {
  w: number
  h: number
  d: number
  /** Front colour; sides and bottom are darkened, the top is lightened. */
  color: string
  className?: string
  style?: CSSProperties
  children?: React.ReactNode
}

/** One cuboid: six absolutely positioned faces sharing a centre. */
function Box({ w, h, d, color, className, style, children }: BoxProps): ReactElement {
  const face = (width: number, height: number, transform: string, shade?: string): CSSProperties => ({
    position: 'absolute',
    left: (w - width) / 2,
    top: (h - height) / 2,
    width,
    height,
    background: color,
    boxShadow: shade ? `inset 0 0 0 100px ${shade}` : undefined,
    transform,
    backfaceVisibility: 'hidden'
  })
  return (
    <div
      className={className}
      style={{
        position: 'absolute',
        width: w,
        height: h,
        transformStyle: 'preserve-3d',
        ...style
      }}
    >
      <div style={face(w, h, `translateZ(${d / 2}px)`)}>{children}</div>
      <div style={face(w, h, `translateZ(${-d / 2}px) rotateY(180deg)`, 'rgba(0, 0, 0, 0.3)')} />
      <div style={face(d, h, `rotateY(90deg) translateZ(${w / 2}px)`, 'rgba(0, 0, 0, 0.32)')} />
      <div style={face(d, h, `rotateY(-90deg) translateZ(${w / 2}px)`, 'rgba(0, 0, 0, 0.24)')} />
      <div style={face(w, d, `rotateX(90deg) translateZ(${h / 2}px)`, 'rgba(255, 255, 255, 0.18)')} />
      <div style={face(w, d, `rotateX(-90deg) translateZ(${h / 2}px)`, 'rgba(0, 0, 0, 0.42)')} />
    </div>
  )
}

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

        {/* offset-path keeps the mob on the ring; the inner flip mirrors it on
            the left-hand half so it always walks the way it faces. */}
        <div className="zombie-runner">
          <div className="zombie-flip">
            <div className="z3d-shadow" />
            <div className="z3d-scene">
              <div className="z3d-root">
                {/* legs — pivot at the hip, swing back and forth in X */}
                <Box
                  w={7}
                  h={20}
                  d={7}
                  color="#3f5a8f"
                  className="z3d-leg z3d-leg-back"
                  style={{ left: '50%', top: '50%', marginLeft: -10, marginTop: -8 }}
                />
                <Box
                  w={7}
                  h={20}
                  d={7}
                  color="#5470a8"
                  className="z3d-leg z3d-leg-front"
                  style={{ left: '50%', top: '50%', marginLeft: 3, marginTop: -8 }}
                />

                {/* torso: torn cyan shirt, patched and dirty at the hem */}
                <Box
                  w={16}
                  h={18}
                  d={12}
                  color="#2f8a80"
                  style={{ left: '50%', top: '50%', marginLeft: -8, marginTop: -26 }}
                >
                  <div style={{ position: 'absolute', left: 2, bottom: 2, width: 5, height: 4, background: '#22655d' }} />
                  <div style={{ position: 'absolute', right: 2, bottom: 5, width: 4, height: 3, background: '#22655d' }} />
                </Box>

                {/* arms — pivot at the shoulder, opposite phase to the legs */}
                <Box
                  w={6}
                  h={16}
                  d={6}
                  color="#4e6b2a"
                  className="z3d-arm z3d-arm-back"
                  style={{ left: '50%', top: '50%', marginLeft: -15, marginTop: -25 }}
                />
                <Box
                  w={6}
                  h={16}
                  d={6}
                  color="#618233"
                  className="z3d-arm z3d-arm-front"
                  style={{ left: '50%', top: '50%', marginLeft: 9, marginTop: -25 }}
                />

                {/* head: hair cap on top, sunken eyes, open mouth */}
                <Box
                  w={16}
                  h={16}
                  d={16}
                  color="#6f9440"
                  style={{ left: '50%', top: '50%', marginLeft: -8, marginTop: -42 }}
                >
                  <div style={{ position: 'absolute', inset: 0, boxShadow: 'inset 0 5px 0 rgba(46, 74, 24, 0.95)' }} />
                  <div style={{ position: 'absolute', left: 3, top: 7, width: 3, height: 3, background: '#1c2a12' }} />
                  <div style={{ position: 'absolute', left: 10, top: 7, width: 3, height: 3, background: '#1c2a12' }} />
                  <div style={{ position: 'absolute', left: 6, top: 12, width: 5, height: 2, background: '#1c2a12' }} />
                </Box>
              </div>
            </div>
          </div>
        </div>

        {/* Lower half of the track redrawn over the mob: when it is in front of
            the ring this arc cuts across its feet, which sells the depth. */}
        <svg viewBox="0 0 104 104" className="pointer-events-none absolute inset-0 h-full w-full">
          <path
            d="M22 52 A30 30 0 0 0 82 52"
            fill="none"
            stroke="rgb(71 85 105 / 0.9)"
            strokeWidth="1"
            strokeDasharray="2 4"
          />
        </svg>
      </div>
      <div className="text-center">
        <p className="text-xs text-slate-300">{label}</p>
        {hint && <p className="mt-1 text-[11px] text-slate-500">{hint}</p>}
      </div>
    </div>
  )
}
