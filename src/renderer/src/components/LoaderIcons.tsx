/**
 * Built-in version icons for the loaders the launcher can install.
 *
 * They are hand-drawn, brand-coloured tiles so an install is recognisable at a
 * glance in the version dropdown (PCL does the same with its per-loader icons).
 * Everything is inline SVG — no image files, no network, and it scales with the
 * container size, so the same component works as a 24px chip or a 64px tile.
 */

interface Props {
  /** `vanilla` / `fabric` / `quilt` / `forge` / `neoforge` / `optifine`. */
  type: string
  className?: string
}

function Tile({
  children,
  className
}: {
  children: React.ReactNode
  className?: string
}): React.JSX.Element {
  return (
    <svg viewBox="0 0 64 64" className={className ?? 'h-6 w-6'} aria-hidden>
      {children}
    </svg>
  )
}

/** 原版：grass block — green top face over dirt. */
function VanillaIcon(): React.JSX.Element {
  return (
    <Tile className="h-full w-full">
      <rect x="4" y="4" width="56" height="56" rx="12" fill="#5f8c3f" />
      <path d="M4 22h56v10H4z" fill="#7ab648" />
      <path d="M4 32h56v16l-8 12H12L4 48z" fill="#8a5a35" />
      <path d="M4 44h56" stroke="#6f472a" strokeWidth="3" />
      <circle cx="22" cy="40" r="3" fill="#a97a4d" />
      <circle cx="40" cy="50" r="3" fill="#a97a4d" />
    </Tile>
  )
}

/** Fabric：编织纹样的针脚方块（米色 + 交叉缝线）。 */
function FabricIcon(): React.JSX.Element {
  return (
    <Tile className="h-full w-full">
      <rect x="4" y="4" width="56" height="56" rx="12" fill="#d9c3a5" />
      <path d="M4 32h56" stroke="#8d6f52" strokeWidth="5" strokeDasharray="8 6" />
      <path d="M32 4v56" stroke="#8d6f52" strokeWidth="5" strokeDasharray="8 6" />
      <path d="M14 14l36 36" stroke="#b99a78" strokeWidth="4" strokeLinecap="round" />
      <path d="M50 14L14 50" stroke="#b99a78" strokeWidth="4" strokeLinecap="round" />
    </Tile>
  )
}

/** Quilt：拼布——两层错位的布片 + 缝线。 */
function QuiltIcon(): React.JSX.Element {
  return (
    <Tile className="h-full w-full">
      <rect x="4" y="4" width="56" height="56" rx="12" fill="#b06fb0" />
      <path d="M4 36h30V4" fill="#c98ec9" opacity="0.85" />
      <path d="M34 60V36h26" fill="#d9a8d9" opacity="0.75" />
      <path d="M34 4v32h26" stroke="#7a3e7a" strokeWidth="4" strokeDasharray="6 5" />
      <path d="M4 36h30v24" stroke="#7a3e7a" strokeWidth="4" strokeDasharray="6 5" />
    </Tile>
  )
}

/** Forge：铁砧。 */
function ForgeIcon(): React.JSX.Element {
  return (
    <Tile className="h-full w-full">
      <rect x="4" y="4" width="56" height="56" rx="12" fill="#31597a" />
      <path d="M16 26h26l6 6H22l-6-6z" fill="#cfd8e3" />
      <path d="M22 32h14v6H22z" fill="#aebccd" />
      <path d="M16 38h26v6H16z" fill="#cfd8e3" />
      <path d="M24 44h10v10H24z" fill="#aebccd" />
      <path d="M20 54h18" stroke="#cfd8e3" strokeWidth="4" strokeLinecap="round" />
      <circle cx="46" cy="22" r="4" fill="#f0b866" />
    </Tile>
  )
}

/** NeoForge：橙色的铁砧 + 火花。 */
function NeoForgeIcon(): React.JSX.Element {
  return (
    <Tile className="h-full w-full">
      <rect x="4" y="4" width="56" height="56" rx="12" fill="#a8431a" />
      <path d="M16 26h26l6 6H22l-6-6z" fill="#ffd7b0" />
      <path d="M22 32h14v6H22z" fill="#ffb87a" />
      <path d="M16 38h26v6H16z" fill="#ffd7b0" />
      <path d="M24 44h10v10H24z" fill="#ffb87a" />
      <path d="M20 54h18" stroke="#ffd7b0" strokeWidth="4" strokeLinecap="round" />
      <path d="M47 16l3 6 6 3-6 3-3 6-3-6-6-3 6-3z" fill="#ffd166" />
    </Tile>
  )
}

/** OptiFine：绿色放大镜 + 叶片，代表「优化」。 */
function OptiFineIcon(): React.JSX.Element {
  return (
    <Tile className="h-full w-full">
      <rect x="4" y="4" width="56" height="56" rx="12" fill="#2f6b45" />
      <circle cx="29" cy="28" r="14" fill="none" stroke="#d9f2c8" strokeWidth="6" />
      <path d="M39 39l12 12" stroke="#d9f2c8" strokeWidth="7" strokeLinecap="round" />
      <path d="M24 30c4-8 10-8 12-10-1 8-5 12-12 10z" fill="#7ad46a" />
    </Tile>
  )
}

/**
 * Version tile: shows the user's own image when one was picked, otherwise the
 * built-in loader icon for that version.
 */
export function VersionIcon({
  type,
  iconUrl,
  className
}: {
  type: string
  iconUrl: string | null
  className?: string
}): React.JSX.Element {
  const tile = className ?? 'h-6 w-6'
  if (iconUrl) {
    return (
      <span className={`${tile} overflow-hidden rounded-lg`} title="版本图标">
        <img
          src={iconUrl}
          alt=""
          className="h-full w-full object-cover"
          style={{ imageRendering: 'pixelated' }}
        />
      </span>
    )
  }
  return <LoaderIcon type={type} className={tile} />
}

export function LoaderIcon({ type, className }: Props): React.JSX.Element {
  const tile = className ?? 'h-6 w-6'
  switch (type) {
    case 'fabric':
      return (
        <span className={tile} title="Fabric">
          <FabricIcon />
        </span>
      )
    case 'quilt':
      return (
        <span className={tile} title="Quilt">
          <QuiltIcon />
        </span>
      )
    case 'forge':
      return (
        <span className={tile} title="Forge">
          <ForgeIcon />
        </span>
      )
    case 'neoforge':
      return (
        <span className={tile} title="NeoForge">
          <NeoForgeIcon />
        </span>
      )
    case 'optifine':
      return (
        <span className={tile} title="OptiFine">
          <OptiFineIcon />
        </span>
      )
    default:
      return (
        <span className={tile} title="原版">
          <VanillaIcon />
        </span>
      )
  }
}
