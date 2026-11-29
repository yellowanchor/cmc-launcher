/**
 * Inline SVG icons for the top navigation.
 *
 * They are hand-written 16px stroke icons so the launcher needs no icon package:
 * each one is a path that inherits `currentColor`, which keeps the active tab
 * tint (accent) and the hover state working without extra CSS.
 */
export interface IconProps {
  className?: string
}

function svg(children: React.ReactNode, className?: string): React.JSX.Element {
  return (
    <svg
      aria-hidden
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.8}
      strokeLinecap="round"
      strokeLinejoin="round"
      className={className ?? 'h-4 w-4'}
    >
      {children}
    </svg>
  )
}

/** 启动：a play triangle inside a rounded square. */
export function IconPlay({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <rect x="3" y="3" width="18" height="18" rx="4" />
      <path d="M10 8.5l6 3.5-6 3.5z" />
    </>,
    className
  )
}

/** 下载：arrow into a tray. */
export function IconDownload({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M12 3v11" />
      <path d="M7.5 10.5L12 15l4.5-4.5" />
      <path d="M4 17.5V20h16v-2.5" />
    </>,
    className
  )
}

/** 设置：gear. */
export function IconSettings({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <circle cx="12" cy="12" r="3.2" />
      <path d="M12 3v2.2M12 18.8V21M3 12h2.2M18.8 12H21M5.6 5.6l1.6 1.6M16.8 16.8l1.6 1.6M18.4 5.6l-1.6 1.6M7.2 16.8l-1.6 1.6" />
    </>,
    className
  )
}

/** 更多：four squares, like an app grid. */
export function IconMore({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <rect x="3.5" y="3.5" width="7" height="7" rx="1.6" />
      <rect x="13.5" y="3.5" width="7" height="7" rx="1.6" />
      <rect x="3.5" y="13.5" width="7" height="7" rx="1.6" />
      <rect x="13.5" y="13.5" width="7" height="7" rx="1.6" />
    </>,
    className
  )
}

/** Back arrow for the version settings page. */
export function IconBack({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M10 6l-6 6 6 6" />
      <path d="M4 12h16" />
    </>,
    className
  )
}

/** Isometric cube, used as the version icon placeholder (PCL shows a block here). */
export function IconCube({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M12 3l8 4.5v9L12 21l-8-4.5v-9z" />
      <path d="M4 7.5l8 4.5 8-4.5" />
      <path d="M12 12v9" />
    </>,
    className
  )
}

/** Trash can, used for the per-version delete button. */
export function IconTrash({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M4 7h16" />
      <path d="M9 7V5h6v2" />
      <path d="M6.5 7l.8 12.1a1.5 1.5 0 001.5 1.4h6.4a1.5 1.5 0 001.5-1.4L17.5 7" />
      <path d="M10 11v6M14 11v6" />
    </>,
    className
  )
}

/** Warning triangle, used by destructive confirmations. */
export function IconWarning({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M12 4.5L3 19.5h18z" />
      <path d="M12 10v4.5" />
      <path d="M12 17.2v.1" />
    </>,
    className
  )
}

/** Cloud with an upload arrow, used for the cloud-save tab. */
export function IconCloud({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M7 18h9.5a3.5 3.5 0 000-7 5 5 0 00-9.6-1.3A3.8 3.8 0 007 18z" />
      <path d="M12 15.5V9.5" />
      <path d="M9.5 12L12 9.5l2.5 2.5" />
    </>,
    className
  )
}

/** Sparkle, used for the AI analysis tab. */
export function IconSparkle({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M12 3.5l1.9 4.6 4.6 1.9-4.6 1.9L12 16.5l-1.9-4.6L5.5 10l4.6-1.9z" />
      <path d="M18.5 15.5l.8 2 2 .8-2 .8-.8 2-.8-2-2-.8 2-.8z" />
    </>,
    className
  )
}

/** Chevron used by every dropdown so the arrow matches the nav glyphs. */
export function IconChevronDown({ className }: IconProps): React.JSX.Element {
  return (
    <svg
      aria-hidden
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2}
      strokeLinecap="round"
      strokeLinejoin="round"
      className={className ?? 'h-3.5 w-3.5'}
    >
      <path d="M6 9.5l6 6 6-6" />
    </svg>
  )
}

/** Small tick for "ok" states. */
export function IconCheck({ className }: IconProps): React.JSX.Element {
  return (
    <svg
      aria-hidden
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2.2}
      strokeLinecap="round"
      strokeLinejoin="round"
      className={className ?? 'h-3.5 w-3.5'}
    >
      <path d="M5 12.5l4.5 4.5L19 7" />
    </svg>
  )
}

/** Small cross for "failed" states. */
export function IconCross({ className }: IconProps): React.JSX.Element {
  return (
    <svg
      aria-hidden
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={2.2}
      strokeLinecap="round"
      className={className ?? 'h-3.5 w-3.5'}
    >
      <path d="M6 6l12 12M18 6L6 18" />
    </svg>
  )
}

/** Stacked layers, used for the supported-loader badges. */
export function IconLayers({ className }: IconProps): React.JSX.Element {
  return (
    <svg
      aria-hidden
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.8}
      strokeLinecap="round"
      strokeLinejoin="round"
      className={className ?? 'h-3.5 w-3.5'}
    >
      <path d="M12 3.5l8 4-8 4-8-4z" />
      <path d="M4 12l8 4 8-4" />
      <path d="M4 16.5l8 4 8-4" />
    </svg>
  )
}

/** Clock, used for "last updated" timestamps. */
export function IconClock({ className }: IconProps): React.JSX.Element {
  return (
    <svg
      aria-hidden
      viewBox="0 0 24 24"
      fill="none"
      stroke="currentColor"
      strokeWidth={1.8}
      strokeLinecap="round"
      strokeLinejoin="round"
      className={className ?? 'h-3.5 w-3.5'}
    >
      <circle cx="12" cy="12" r="8.2" />
      <path d="M12 7.5V12l3 2" />
    </svg>
  )
}

/** 正版 (official) account: a shield, matches "verified". */
export function IconShield({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M12 3.5 19 6.3v5.2c0 4.1-2.7 7.6-7 8.9-4.3-1.3-7-4.8-7-8.9V6.3Z" />
      <path d="m9.2 12.1 1.9 1.9 3.7-3.8" />
    </>,
    className
  )
}

/** 离线 account: a plug with a slash through it. */
export function IconPlug({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <path d="M9 4v4M15 4v4" />
      <path d="M7.5 8h9v2.2c0 2.6-2 4.8-4.5 4.8s-4.5-2.2-4.5-4.8Z" />
      <path d="M12 15v5" />
    </>,
    className
  )
}

/** 皮肤站 account: a framed portrait. */
export function IconPortrait({ className }: IconProps): React.JSX.Element {
  return svg(
    <>
      <rect x="3.5" y="4.5" width="17" height="15" rx="2.5" />
      <circle cx="12" cy="10.5" r="2.6" />
      <path d="M7.5 17c.9-2 2.5-3 4.5-3s3.6 1 4.5 3" />
    </>,
    className
  )
}
