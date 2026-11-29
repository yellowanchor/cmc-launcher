import { useEffect, useRef } from 'react'

/**
 * Paper-doll render of a 64×64 skin, front or back.
 *
 * The skin file is a flat atlas; drawing the six visible faces of the player
 * model side by side reads as a character. Slim (Alex-style) skins use 3px arms
 * instead of 4px, otherwise the doll looks like the wrong model.
 *
 * Part tuple: [source x, source y, source w, source h, dest x, dest y].
 * The canvas is 160×248 so the doll can be shown at a comfortably tall size.
 */
type Part = [number, number, number, number, number, number]

const FRONT: Part[] = [
  [8, 8, 8, 8, 40, 10], // head
  [20, 20, 8, 12, 40, 58], // torso
  [44, 20, 4, 12, 16, 58], // right arm (classic)
  [36, 52, 4, 12, 88, 58], // left arm (classic)
  [4, 20, 4, 12, 40, 130], // right leg
  [20, 52, 4, 12, 64, 130] // left leg
]

/** Slim arms are one pixel narrower and sit one pixel closer to the body. */
const SLIM_FRONT: Part[] = [
  [8, 8, 8, 8, 40, 10],
  [20, 20, 8, 12, 40, 58],
  [44, 20, 3, 12, 22, 58],
  [36, 52, 3, 12, 88, 58],
  [4, 20, 4, 12, 40, 130],
  [20, 52, 4, 12, 64, 130]
]

const BACK: Part[] = [
  [24, 8, 8, 8, 40, 10], // head
  [32, 20, 8, 12, 40, 58], // torso
  [52, 20, 4, 12, 16, 58], // right arm
  [44, 52, 4, 12, 88, 58], // left arm
  [12, 20, 4, 12, 40, 130], // right leg
  [28, 52, 4, 12, 64, 130] // left leg
]

const SLIM_BACK: Part[] = [
  [24, 8, 8, 8, 40, 10],
  [32, 20, 8, 12, 40, 58],
  // Slim arms are 3px wide: the right back face is (51,20); Alex's left-arm
  // back column (45,52) carries a stray hair pixel, so sample the clean 3px
  // strip at (38,52) instead (same sleeve/skin material).
  [51, 20, 3, 12, 22, 58],
  [38, 52, 3, 12, 88, 58],
  [12, 20, 4, 12, 40, 130],
  [28, 52, 4, 12, 64, 130]
]

/** Hat / jacket layer source position (front only, see the draw code). */
const HAT = [40, 8] as const

const SCALE = 6

export default function SkinPreview({
  dataUrl,
  slim = false,
  back = false,
  className = 'h-48 w-32'
}: {
  dataUrl: string | null
  /** Alex-style 3px arms. */
  slim?: boolean
  /** Show the back of the character. */
  back?: boolean
  className?: string
}): React.JSX.Element {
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
      context.imageSmoothingEnabled = false
      const parts = back
        ? slim
          ? SLIM_BACK
          : BACK
        : slim
          ? SLIM_FRONT
          : FRONT
      // Arms first, tucked 1px under the torso: neighbouring faces then never
      // leave a hairline gap and stray texture pixels stay hidden.
      const arms = parts.filter(([, , , , , dy]) => dy === 58)
      const body = parts.filter(([, , , , , dy]) => dy !== 58)
      for (const [sx, sy, sw, sh, dx, dy] of arms) {
        const tucked = dx < 40 ? dx + 1 : dx - 1
        context.drawImage(image, sx, sy, sw, sh, tucked, dy, sw * SCALE, sh * SCALE)
      }
      for (const [sx, sy, sw, sh, dx, dy] of body) {
        context.drawImage(image, sx, sy, sw, sh, dx, dy, sw * SCALE, sh * SCALE)
      }
      // Legs touch (like in game); a soft seam keeps them from reading as a skirt.
      context.fillStyle = 'rgba(0,0,0,0.28)'
      context.fillRect(63, 130, 2, 12 * SCALE)
      // Outer head layer: transparent for plain skins, but hoods and hats live
      // here. The back face already carries the hair, and its hat strip holds a
      // few stray hair pixels that would float over the torso, so skip it.
      if (!back) {
        const [hatX, hatY] = HAT
        context.drawImage(image, hatX, hatY, 8, 8, 40, 10, 8 * SCALE, 8 * SCALE)
      }
    }
    image.src = dataUrl
  }, [dataUrl, slim, back])

  return (
    <canvas
      ref={canvasRef}
      width={128}
      height={188}
      className={className}
      style={{ imageRendering: 'pixelated' }}
    />
  )
}
