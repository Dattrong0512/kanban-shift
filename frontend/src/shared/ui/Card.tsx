import type { HTMLAttributes, ReactNode } from 'react'

export type CardPadding = 'none' | 'sm' | 'md'

export interface CardProps extends HTMLAttributes<HTMLElement> {
  as?: 'div' | 'section' | 'article'
  padding?: CardPadding
  selected?: boolean
  dragging?: boolean
  children: ReactNode
}

const PADDING_CLASS: Record<CardPadding, string> = {
  none: '',
  sm: 'p-3',
  md: 'p-4',
}

/**
 * Shared Warm Paper surface card (UI guidelines): 12px radius, 1px border, subtle warm shadow.
 * Primary indigo highlight applies only when `selected` is true (D3-b).
 */
export function Card({ as = 'div', padding = 'md', selected = false, dragging = false, className, children, ...rest }: CardProps) {
  const Tag = as
  const classes = [
    'rounded-card border bg-card transition-[border-color,box-shadow] duration-150 ease-out',
    selected ? 'border-primary inset-shadow-[2px_0_0_var(--primary)]' : 'border-border',
    dragging ? 'shadow-card-drag' : 'shadow-card',
    PADDING_CLASS[padding],
    className,
  ]
    .filter(Boolean)
    .join(' ')

  return (
    <Tag {...rest} className={classes}>
      {children}
    </Tag>
  )
}

export interface CardHeaderProps extends HTMLAttributes<HTMLDivElement> {
  children: ReactNode
}

export function CardHeader({ className, children, ...rest }: CardHeaderProps) {
  const classes = ['flex items-center justify-between gap-3 border-b border-border/80 px-4 py-3', className].filter(Boolean).join(' ')
  return (
    <div {...rest} className={classes}>
      {children}
    </div>
  )
}

export interface CardTitleProps extends HTMLAttributes<HTMLHeadingElement> {
  as?: 'h2' | 'h3'
  serif?: boolean
  children: ReactNode
}

/** Card heading; uses Inter clean display tracking (preserves `serif` prop for compatibility). */
export function CardTitle({ as = 'h2', serif = false, className, children, ...rest }: CardTitleProps) {
  const Tag = as
  const typography = serif
    ? 'font-serif text-[18px] font-medium leading-snug tracking-[-0.015em] text-foreground'
    : 'text-[15px] font-semibold tracking-[-0.01em] text-foreground'
  const classes = [typography, className].filter(Boolean).join(' ')
  return (
    <Tag {...rest} className={classes}>
      {children}
    </Tag>
  )
}
