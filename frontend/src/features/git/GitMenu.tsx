import { useEffect, useId, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import type { LucideIcon } from 'lucide-react'

export interface GitMenuItem {
  id: string
  label: string
  icon: LucideIcon
  /** Why the action cannot run now. The item stays reachable, so the reason can be read. */
  reason?: string | null
  onSelect: () => void
}

interface Props {
  label: string
  items: readonly GitMenuItem[]
  /** `up` for a trigger at the bottom of the panel. The nearest positioned ancestor sets the width of the menu. */
  direction?: 'up' | 'down'
  className: string
  children: ReactNode
}

/** A menu button for the Git panel. The menu is as wide as its row, so it also fits the narrowest sidebar. */
export function GitMenu({ label, items, direction = 'down', className, children }: Props) {
  const [open, setOpen] = useState(false)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const menuRef = useRef<HTMLDivElement>(null)
  const reasonId = useId()

  useEffect(() => {
    if (!open) {
      return undefined
    }

    menuRef.current?.querySelector<HTMLElement>('[role="menuitem"]')?.focus()

    const onMouseDown = (event: MouseEvent) => {
      const target = event.target as Node

      if (!menuRef.current?.contains(target) && !triggerRef.current?.contains(target)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [open])

  const close = () => {
    setOpen(false)
    triggerRef.current?.focus()
  }

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      close()
      return
    }

    if (event.key === 'Tab') {
      setOpen(false)
      return
    }

    const rows = [...(menuRef.current?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])]
    const current = rows.indexOf(document.activeElement as HTMLElement)
    const next: Record<string, number> = {
      ArrowDown: (current + 1) % rows.length,
      ArrowUp: (current - 1 + rows.length) % rows.length,
      Home: 0,
      End: rows.length - 1,
    }
    const target = next[event.key]

    if (target !== undefined) {
      event.preventDefault()
      rows[target]?.focus()
    }
  }

  return (
    <>
      <button
        ref={triggerRef}
        type="button"
        aria-label={label}
        title={label}
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={() => setOpen((prev) => !prev)}
        className={className}
      >
        {children}
      </button>

      {open && (
        <div
          ref={menuRef}
          role="menu"
          aria-label={label}
          onKeyDown={onKeyDown}
          className={`absolute inset-x-0 z-20 rounded-card border border-border bg-card p-1 shadow-card-drag ${
            direction === 'up' ? 'bottom-full mb-1' : 'top-full mt-1'
          }`}
        >
          {items.map((item) => (
            <button
              key={item.id}
              type="button"
              role="menuitem"
              aria-label={item.label}
              aria-disabled={item.reason ? true : undefined}
              aria-describedby={item.reason ? `${reasonId}-${item.id}` : undefined}
              onClick={() => {
                close()
                item.onSelect()
              }}
              className="flex w-full cursor-pointer items-start gap-2 rounded-control px-2 py-1.5 text-left text-ui text-foreground transition-colors duration-150 hover:bg-muted focus-visible:bg-muted"
            >
              <item.icon aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-muted-foreground" />
              <span className="flex min-w-0 flex-col">
                <span className={item.reason ? 'text-muted-foreground' : undefined}>{item.label}</span>
                {item.reason && (
                  <span id={`${reasonId}-${item.id}`} className="text-meta text-muted-foreground">
                    {item.reason}
                  </span>
                )}
              </span>
            </button>
          ))}
        </div>
      )}
    </>
  )
}
