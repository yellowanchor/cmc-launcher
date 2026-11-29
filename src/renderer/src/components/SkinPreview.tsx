import { useEffect, useRef } from 'react'

/**
 * Front-facing paper-doll render of a 64×64 skin.
 *
 * The skin file is a flat atlas; drawing the six visible faces of the player
 * model side by side reads as a character. Slim (Alex-style) skins use 3px arms
 * instead of 4px, otherwise the doll looks like the wrong model.
 */
const PARTS: Array<[number, number, number, number, number, number]> = [
  [8, 8, 8, 8, 40, 4], // head
  [20, 20, 8, 12, 40, 52], // torso
  [44, 20, 4, 12, 16, 52], // right arm (classic)
  [36, 52, 4, 12, 88, 52], // left arm (classic)
  [4, 20, 4, 12, 34, 124], // right leg (moved out so the gap is visible)
  [20, 52, 4, 12, 70, 124] // left leg
]

/** Slim arms are one pixel narrower and sit one pixel closer to the body. */
const SLIM_PARTS: Array<[number, number, number, number, number, number]> = [
  [8, 8, 8, 8, 40, 4],
  [20, 20, 8, 12, 40, 52],
  [44, 20, 3, 12, 22, 52],
  [36, 52, 3, 12, 88, 52],
  [4, 20, 4, 12, 34, 124],
  [20, 52, 4, 12, 70, 124]
]

export default function SkinPreview({
  dataUrl,
  slim = false,
  className = 'h-40 w-28'
}: {
  dataUrl: string | null
  /** Alex-style 3px arms. */
  slim?: boolean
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
      const scale = 6
      context.imageSmoothingEnabled = false
      for (const [sx, sy, sw, sh, dx, dy] of slim ? SLIM_PARTS : PARTS) {
        context.drawImage(image, sx, sy, sw, sh, dx, dy, sw * scale, sh * scale)
      }
      // Hat / outer head layer. Classic skins leave it transparent, so drawing
      // it unconditionally is safe and gives hoods/hats somewhere to show.
      context.drawImage(image, 40, 8, 8, 8, 40, 4, 8 * scale, 8 * scale)
    }
    image.src = dataUrl
  }, [dataUrl, slim])

  return (
    <canvas
      ref={canvasRef}
      width={128}
      height={208}
      className={className}
      style={{ imageRendering: 'pixelated' }}
    />
  )
}
