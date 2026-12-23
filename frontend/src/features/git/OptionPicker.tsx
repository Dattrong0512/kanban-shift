import { useEffect, useRef, useState, type KeyboardEvent } from 'react'
import { flushSync } from 'react-dom'
import { Check, ChevronDown, type LucideIcon } from 'lucide-react'

/** The quiet bordered look of every picker in Git Changes. */
export const PICKER_BUTTON_CLASS =
  'cursor-pointer rounded-control border border-input bg-card px-1.5 py-1 text-meta text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:text-muted-foreground'

export interface PickerOption {
  id: string
  label: string
  /** Small muted facts below the label. */
  details?: readonly string[]
  title?: string
}

interface Props {
  /** Id of the button. It stays the same when a choice draws the panel again, so focus can return to it. */
  id: string
  /** What is chosen here, for example "Checkout". */
  name: string
  icon: LucideIcon
  options: readonly PickerOption[]
  value: string
  onChoose: (id: string) => void
}

/** Shows one name; the other options are in a small list. The nearest positioned ancestor sets the width of the list. */
export function OptionPicker({ id, name, icon: Icon, options, value, onChoose }: Props) {
  const [open, setOpen] = useState(false)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const listRef = useRef<HTMLDivElement>(null)
  const current = options.find((o) => o.id === value)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const list = listRef.current
    const start = list?.querySelector<HTMLElement>('[aria-selected="true"]') ?? list?.querySelector<HTMLElement>('[role="option"]')
    start?.focus()

    const onMouseDown = (event: MouseEvent) => {
      const target = event.target as Node

      if (!list?.contains(target) && !triggerRef.current?.contains(target)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [open])

  const choose = (next: string) => {
    flushSync(() => {
      setOpen(false)

      if (next !== value) {
        onChoose(next)
      }
    })
    document.getElementById(id)?.focus()
  }

  const onListKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      setOpen(false)
      triggerRef.current?.focus()
      return
    }

    if (event.key === 'Tab') {
      setOpen(false)
      triggerRef.current?.focus()
      return
    }

    const rows = [...(listRef.current?.querySelectorAll<HTMLElement>('[role="option"]') ?? [])]
    const index = rows.indexOf(document.activeElement as HTMLElement)

    if (event.key === 'Enter' || event.key === ' ') {
      event.preventDefault()

      if (options[index]) {
        choose(options[index].id)
      }

      return
    }

    const next: Record<string, number> = {
      ArrowDown: Math.min(index + 1, rows.length - 1),
      ArrowUp: Math.max(index - 1, 0),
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
        id={id}
        type="button"
        aria-label={`${name}: ${current?.label ?? 'none'}`}
        aria-haspopup="listbox"
        aria-expanded={open}
        title={current?.title}
        onClick={() => setOpen(!open)}
        onKeyDown={(event) => {
          if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
            event.preventDefault()
            setOpen(true)
          }
        }}
        className={`${PICKER_BUTTON_CLASS} flex min-w-0 flex-1 items-center gap-1.5`}
      >
        <Icon aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="min-w-0 flex-1 text-left wrap-anywhere">{current?.label}</span>
        <ChevronDown aria-hidden="true" className="size-4 shrink-0" />
      </button>

      {open && (
        <div
          ref={listRef}
          role="listbox"
          aria-label={name}
          onKeyDown={onListKeyDown}
          className="absolute inset-x-0 top-full z-20 mt-1 max-h-72 overflow-y-auto rounded-control border border-border bg-card p-1 shadow-card-drag"
        >
          {options.map((option) => (
            <div
              key={option.id}
              role="option"
              tabIndex={-1}
              aria-selected={option.id === value}
              title={option.title}
              onClick={() => choose(option.id)}
              className="flex cursor-pointer items-start gap-1.5 rounded-control px-1.5 py-1 text-meta text-foreground hover:bg-muted focus-visible:bg-muted"
            >
              <Check aria-hidden="true" className={`mt-0.5 size-3.5 shrink-0 ${option.id === value ? '' : 'invisible'}`} />
              <span className="flex min-w-0 flex-1 flex-col">
                <span className="wrap-anywhere">{option.label}</span>
                {option.details && option.details.length > 0 && (
                  <span className="text-muted-foreground wrap-anywhere">{option.details.join(' · ')}</span>
                )}
              </span>
            </div>
          ))}
        </div>
      )}
    </>
  )
}
