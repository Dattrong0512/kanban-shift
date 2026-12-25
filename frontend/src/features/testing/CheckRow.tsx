import { useId, type ReactNode } from 'react'
import { ChevronRight, type LucideIcon } from 'lucide-react'
import { Chip, type ChipTone } from '../../shared/ui'
import type { LaneResult } from './testLanes'

export interface CheckBadge {
  label: string
  tone: ChipTone
  icon: LucideIcon
  className?: string
}

interface Props {
  id?: string
  icon: LucideIcon
  title: string
  subtitle: string
  status: LaneResult
  statusClassName?: string
  badge?: CheckBadge | null
  open: boolean
  onToggle: () => void
  footer?: ReactNode
  children: ReactNode
}

/** Expandable verification check row with keyboard support, aria-expanded and a clear status badge. */
export function CheckRow({
  id,
  icon: Icon,
  title,
  subtitle,
  status,
  statusClassName,
  badge = null,
  open,
  onToggle,
  footer,
  children,
}: Props) {
  const buttonId = useId()
  const panelId = useId()

  return (
    <section
      id={id}
      aria-label={title}
      className={`rounded-card border bg-card shadow-card transition-[border-color,box-shadow] duration-150 ease-out ${
        open ? 'border-primary' : 'border-border'
      }`}
    >
      <button
        id={buttonId}
        type="button"
        aria-expanded={open}
        aria-controls={panelId}
        onClick={onToggle}
        className="flex w-full cursor-pointer flex-wrap items-center gap-x-3 gap-y-2 rounded-card px-4 py-3 text-left transition-colors duration-150 ease-out hover:bg-muted/40"
      >
        <Icon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
        <span className="flex min-w-0 flex-1 basis-48 flex-col">
          <span className="text-ui font-semibold text-foreground">{title}</span>{' '}
          <span className="text-meta text-muted-foreground">{subtitle}</span>
        </span>{' '}
        <span className="ml-auto flex shrink-0 flex-wrap items-center justify-end gap-2">
          {badge && (
            <>
              <Chip tone={badge.tone} icon={badge.icon} className={badge.className}>
                {badge.label}
              </Chip>{' '}
            </>
          )}
          <Chip tone={status.tone} icon={status.icon} spin={status.tone === 'running'} className={statusClassName}>
            {status.label}
          </Chip>
          <ChevronRight
            aria-hidden="true"
            className={`size-4 shrink-0 text-muted-foreground transition-transform duration-150 ease-out ${open ? 'rotate-90' : ''}`}
          />
        </span>
      </button>

      {open && (
        <div id={panelId} role="region" aria-labelledby={buttonId} className="border-t border-border px-4 py-3.5">
          <div className="flex flex-col gap-3">{children}</div>
          {footer && (
            <div className="mt-3 flex flex-wrap items-center justify-between gap-2 border-t border-border pt-3">
              {footer}
            </div>
          )}
        </div>
      )}
    </section>
  )
}
