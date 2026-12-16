import { useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import { Check, ChevronDown } from 'lucide-react'
import { APPROVAL_MODES, type ApprovalMode } from '../../lib/approvals'

interface Props {
  value: ApprovalMode
  pendingValue?: ApprovalMode | null
  options: readonly ApprovalMode[]
  disabled?: boolean
  note?: string | null
  onSelect: (next: ApprovalMode) => void
}

/**
 * Compact keyboard-accessible approval level pill menu for the chat composer (D15).
 * Displays only the approval levels supported by the active provider, with 1-line help text per level.
 */
export function ApprovalMenu({ value, pendingValue = null, options, disabled = false, note = null, onSelect }: Props) {
  const [open, setOpen] = useState(false)
  const [alignRight, setAlignRight] = useState(true)
  const rootRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const menuRef = useRef<HTMLDivElement>(null)

  const toggleMenu = () => {
    const next = !open

    if (next && triggerRef.current) {
      const rect = triggerRef.current.getBoundingClientRect()
      const menuWidth = 288
      const fitsLeft = rect.left + menuWidth <= window.innerWidth - 16
      setAlignRight(!fitsLeft)
    }

    setOpen(next)
  }

  const displayMode = pendingValue ?? value
  const activeMeta = APPROVAL_MODES[displayMode] ?? APPROVAL_MODES.ask
  const ActiveIcon = activeMeta.icon

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const focusSelected = () => {
      const items = menuRef.current ? Array.from(menuRef.current.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]')) : []
      const selectedIndex = Math.max(0, options.indexOf(displayMode))
      items[selectedIndex]?.focus()
    }

    const frame = requestAnimationFrame(focusSelected)
    const onPointerDown = (e: MouseEvent) => {
      if (rootRef.current && !rootRef.current.contains(e.target as Node)) {
        setOpen(false)
      }
    }

    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onPointerDown)
    document.addEventListener('keydown', onKey)
    return () => {
      cancelAnimationFrame(frame)
      document.removeEventListener('mousedown', onPointerDown)
      document.removeEventListener('keydown', onKey)
    }
  }, [open, options, displayMode])

  const onTriggerKeyDown = (e: ReactKeyboardEvent<HTMLButtonElement>) => {
    if (disabled) {
      return
    }

    if (e.key === 'ArrowDown' || e.key === 'ArrowUp' || e.key === 'Enter' || e.key === ' ') {
      e.preventDefault()
      toggleMenu()
    }
  }

  const onMenuKeyDown = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    const items = Array.from(e.currentTarget.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]'))

    if (items.length === 0) {
      return
    }

    const index = items.indexOf(document.activeElement as HTMLButtonElement)

    if (e.key === 'ArrowDown') {
      e.preventDefault()
      items[(index + 1) % items.length]?.focus()
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      items[(index - 1 + items.length) % items.length]?.focus()
    } else if (e.key === 'Home') {
      e.preventDefault()
      items[0]?.focus()
    } else if (e.key === 'End') {
      e.preventDefault()
      items[items.length - 1]?.focus()
    } else if (e.key === 'Tab') {
      setOpen(false)
    }
  }

  const toneClass =
    displayMode === 'fullAccess'
      ? 'border-warning/60 text-foreground'
      : displayMode === 'autoEdits'
        ? 'border-running/50 text-foreground'
        : 'border-border text-foreground'

  const iconClass =
    displayMode === 'fullAccess'
      ? 'text-warning'
      : displayMode === 'autoEdits'
        ? 'text-running'
        : 'text-muted-foreground'

  return (
    <div ref={rootRef} className="relative">
      <button
        ref={triggerRef}
        type="button"
        disabled={disabled}
        aria-label="Approval level"
        aria-haspopup="menu"
        aria-expanded={open}
        title={pendingValue ? `Applies from next turn: ${activeMeta.label}` : activeMeta.help}
        onClick={toggleMenu}
        onKeyDown={onTriggerKeyDown}
        className={`inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border bg-surface px-2.5 text-[12px] font-medium transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50 ${toneClass}`}
      >
        <ActiveIcon aria-hidden="true" className={`size-3.5 shrink-0 ${iconClass}`} />
        <span>{activeMeta.label}</span>
        {pendingValue && pendingValue !== value && <span className="text-[12px] text-muted-foreground">(next turn)</span>}
        <ChevronDown aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />
      </button>

      {open && (
        <div
          ref={menuRef}
          role="menu"
          aria-label="Approval level options"
          onKeyDown={onMenuKeyDown}
          className={`absolute bottom-10 ${alignRight ? 'right-0' : 'left-0'} z-30 flex w-72 max-w-[calc(100vw-2rem)] flex-col gap-0.5 rounded-card border border-border bg-card p-1.5 shadow-card-drag`}
        >
          {options.map((option) => {
            const meta = APPROVAL_MODES[option]
            const Icon = meta.icon
            const selected = displayMode === option
            const optIconClass =
              option === 'fullAccess'
                ? 'text-warning'
                : option === 'autoEdits'
                  ? 'text-running'
                  : 'text-muted-foreground'

            return (
              <button
                key={option}
                type="button"
                role="menuitemradio"
                aria-checked={selected}
                onClick={() => {
                  setOpen(false)
                  triggerRef.current?.focus()

                  if (option !== displayMode) {
                    onSelect(option)
                  }
                }}
                className={`flex w-full cursor-pointer items-start gap-2 rounded-input px-2.5 py-2 text-left transition-colors duration-150 ease-out hover:bg-muted focus-visible:bg-muted ${
                  selected ? 'bg-muted/80' : ''
                }`}
              >
                <Icon aria-hidden="true" className={`mt-0.5 size-4 shrink-0 ${optIconClass}`} />
                <span className="flex min-w-0 flex-1 flex-col gap-0.5">
                  <span className="flex items-center gap-1.5 text-[13px] font-medium text-foreground">
                    <span>{meta.label}</span>
                    {selected && <Check aria-hidden="true" className="ml-auto size-3.5 shrink-0 text-primary" />}
                  </span>
                  <span className="text-[12px] leading-snug text-muted-foreground">{meta.help}</span>
                </span>
              </button>
            )
          })}
          {note && <p className="border-t border-border/60 px-2.5 pt-1.5 pb-1 text-[12px] text-muted-foreground">{note}</p>}
        </div>
      )}
    </div>
  )
}
