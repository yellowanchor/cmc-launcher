import { useEffect, useRef } from 'react'
import { faceAvatarDataUrl } from '../lib/avatar'

/**
 * Account avatar taken from the account's own skin texture.
 *
 * An offline account has no server-side head, so the face has to come from the
 * 8×8 head region (plus the hat layer when present) of `CMC/skins/<id>.png`.
 * Without a skin we fall back to the procedural face so the row is never empty.
 */
export default function SkinAvatar({
  dataUrl,
  seed,
  size = 48,
  className = ''
}: {
  dataUrl: string | null
  seed: string
  size?: number
  className?: string
}): React.JSX.Element {
  const canvasRef = useRef<HTMLCanvasElement | null>(null)

  useEffect(() => {
    const canvas = canvasRef.current
    if (!canvas || !dataUrl) return
    const context = canvas.getContext('2d')
    if (!context) return
    context.clearRect(0, 0, size, size)
    const image = new Image()
    image.onload = () => {
      context.imageSmoothingEnabled = false
      context.drawImage(image, 8, 8, 8, 8, 0, 0, size, size)
      context.drawImage(image, 40, 8, 8, 8, 0, 0, size, size)
    }
    image.src = dataUrl
  }, [dataUrl, size])

  if (!dataUrl) {
    return (
      <img
        src={faceAvatarDataUrl(seed, size)}
        width={size}
        height={size}
        alt=""
        className={className}
        style={{ imageRendering: 'pixelated' }}
      />
    )
  }

  return (
    <canvas
      ref={canvasRef}
      width={size}
      height={size}
      className={className}
      style={{ imageRendering: 'pixelated' }}
    />
  )
}
