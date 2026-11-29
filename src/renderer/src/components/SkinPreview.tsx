import { useEffect, useRef } from 'react'

const PARTS: Array<[number, number, number, number, number, number]> = [
  [8, 8, 8, 8, 40, 4], // head
  [20, 20, 8, 12, 40, 52], // torso
  [44, 20, 4, 12, 16, 52], // right arm
  [36, 52, 4, 12, 88, 52], // left arm
  [4, 20, 4, 12, 40, 124], // right leg
  [20, 52, 4, 12, 64, 124] // left leg
]

/**
 * Front-facing paper-doll render of a 64×64 skin (head, body, arms, legs).
 *
 * The skin file is a flat atlas; drawing six cropped faces side by side reads as
 * a character at 96px where the raw sheet would just look like a texture dump.
 */
export default function SkinPreview({
  dataUrl,
  className = 'h-24 w-20'
}: {
  dataUrl: string | null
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
      for (const [sx, sy, sw, sh, dx, dy] of PARTS) {
        context.drawImage(image, sx, sy, sw, sh, dx, dy, sw * scale, sh * scale)
      }
    }
    image.src = dataUrl
  }, [dataUrl])

  return (
    <canvas
      ref={canvasRef}
      width={128}
      height={196}
      className={className}
      style={{ imageRendering: 'pixelated' }}
    />
  )
}
