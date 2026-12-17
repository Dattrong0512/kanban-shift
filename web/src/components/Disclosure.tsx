import { useId, useState, type ReactNode } from 'react'
import { ChevronRight } from 'lucide-react'

export interface DisclosureProps {
  title: string
  summary?: string
  defaultOpen?: boolean
  open?: boolean
  onOpenChange?: (open: boolean) => void
  className?: string
  children: ReactNode
}

/**
 * Shared Warm Paper expandable / Advanced block (UI guidelines).
 * Keyboard-accessible button with `aria-expanded` and `aria-controls`; smooth 150ms ease-out chevron rotation.
 */
export function Disclosure({ title, summary, defaultOpen = false, open, onOpenChange, className, children }: DisclosureProps) {
  const [uncontrolledOpen, setUncontrolledOpen] = useState(defaultOpen)
  const buttonId = useId()
  const panelId = useId()

  const isControlled = open !== undefined
  const isOpen = isControlled ? open : uncontrolledOpen

  const toggle = () => {
    const next = !isOpen

    if (!isControlled) {
      setUncontrolledOpen(next)
    }

    onOpenChange?.(next)
  }

  const containerClass = ['rounded-card border border-border bg-surface', className].filter(Boolean).join(' ')

  return (
    <div className={containerClass}>
      <button
        id={buttonId}
        type="button"
        aria-expanded={isOpen}
        aria-controls={panelId}
        onClick={toggle}
        className="flex w-full cursor-pointer items-center gap-2 rounded-card px-4 py-3 text-left transition-colors duration-150 ease-out hover:bg-muted/60"
      >
        <ChevronRight
          aria-hidden="true"
          className={`size-4 shrink-0 text-muted-foreground transition-transform duration-150 ease-out ${isOpen ? 'rotate-90' : ''}`}
        />
        <span className="text-[13px] font-semibold text-muted-foreground">{title}</span>
        {summary && <span className="ml-auto text-[13px] text-muted-foreground">{summary}</span>}
      </button>
      {isOpen && (
        <div id={panelId} role="region" aria-labelledby={buttonId} className="border-t border-border px-4 py-3">
          {children}
        </div>
      )}
    </div>
  )
}
