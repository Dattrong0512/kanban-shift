import type { MouseEvent as ReactMouseEvent, PointerEvent as ReactPointerEvent } from 'react'
import { ExternalLink } from 'lucide-react'

/** Allows only http(s) Jira URLs without embedded credentials. */
export function sanitizeJiraUrl(raw: string | null | undefined): string | null {
  if (!raw) {
    return null
  }

  try {
    const parsed = new URL(raw.trim())

    if ((parsed.protocol !== 'https:' && parsed.protocol !== 'http:') || parsed.username || parsed.password) {
      return null
    }

    return parsed.toString()
  } catch {
    return null
  }
}

export interface OpenInJiraLinkProps {
  url: string | null | undefined
  /** `header`: icon + "Open in Jira" text (collapses to icon-only on narrow containers). `card`: icon-only button for board cards. */
  variant?: 'header' | 'card'
  issueKey?: string
  /** Container/responsive breakpoint class controlling when the text label is shown in `header` variant. */
  labelClassName?: string
  className?: string
}

/**
 * Visible "Open in Jira" link for ticket headers and board cards.
 * Renders nothing when the URL is missing or unsafe.
 */
export function OpenInJiraLink({
  url,
  variant = 'header',
  issueKey,
  labelClassName = 'hidden @[420px]:inline',
  className,
}: OpenInJiraLinkProps) {
  const safeUrl = sanitizeJiraUrl(url)

  if (!safeUrl) {
    return null
  }

  const stop = (event: ReactMouseEvent<HTMLAnchorElement> | ReactPointerEvent<HTMLAnchorElement>) => {
    event.stopPropagation()
  }

  if (variant === 'card') {
    const label = issueKey ? `Open ${issueKey} in Jira` : 'Open in Jira'
    return (
      <a
        href={safeUrl}
        target="_blank"
        rel="noreferrer noopener"
        aria-label={label}
        title="Open in Jira"
        onPointerDown={stop}
        onMouseDown={stop}
        onClick={stop}
        className={[
          'inline-flex size-6 items-center justify-center rounded-pill text-muted-foreground opacity-0 transition-[opacity,background-color,color] duration-150 ease-out hover:bg-muted hover:text-foreground group-hover:opacity-100 group-focus-within:opacity-100 focus-visible:opacity-100',
          className,
        ]
          .filter(Boolean)
          .join(' ')}
      >
        <ExternalLink aria-hidden="true" className="size-3.5" />
      </a>
    )
  }

  return (
    <a
      href={safeUrl}
      target="_blank"
      rel="noreferrer noopener"
      aria-label="Open in Jira"
      title="Open in Jira"
      className={[
        'inline-flex h-7 shrink-0 items-center gap-1 rounded-control px-2 text-meta font-medium text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground',
        className,
      ]
        .filter(Boolean)
        .join(' ')}
    >
      <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
      <span className={labelClassName}>Open in Jira</span>
    </a>
  )
}
