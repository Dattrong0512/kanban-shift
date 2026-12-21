import type { HTMLAttributes, ReactNode } from 'react'
import type { LucideIcon } from 'lucide-react'

export type ChipTone = 'neutral' | 'success' | 'danger' | 'warning' | 'running' | 'primary'

export interface ChipProps extends HTMLAttributes<HTMLSpanElement> {
  tone?: ChipTone
  icon?: LucideIcon
  spin?: boolean
  children: ReactNode
}

const ICON_TONE: Record<ChipTone, string> = {
  neutral: 'text-muted-foreground',
  success: 'text-success',
  danger: 'text-danger',
  warning: 'text-warning',
  running: 'text-running',
  primary: 'text-primary',
}

/**
 * Shared Warm Paper status/metadata chip (UI guidelines, D3).
 * Status colour sits on the icon while the label stays ink-coloured for calm readability.
 */
export function Chip({ tone = 'neutral', icon: Icon, spin = false, className, children, ...rest }: ChipProps) {
  const classes = [
    'inline-flex items-center gap-1.5 rounded-pill border border-border/90 bg-muted/85 px-2.5 py-0.5 text-[12.5px] font-medium leading-snug text-foreground',
    className,
  ]
    .filter(Boolean)
    .join(' ')

  return (
    <span {...rest} className={classes}>
      {Icon && <Icon aria-hidden="true" className={`size-3.5 shrink-0 ${ICON_TONE[tone]} ${spin ? 'animate-spin motion-reduce:animate-none' : ''}`} />}
      <span>{children}</span>
    </span>
  )
}
