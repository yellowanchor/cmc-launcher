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
