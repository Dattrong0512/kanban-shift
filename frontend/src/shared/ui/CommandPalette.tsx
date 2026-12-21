import { useEffect, useId, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { Search, type LucideIcon } from 'lucide-react'

export interface Command {
  id: string
  label: string
  /** Shown dimmed after the label (e.g. "Ticket", "Settings", a shortcut). */
  hint?: string
  icon?: LucideIcon
  run: () => void
}

interface Props {
  open: boolean
  commands: Command[]
  onClose: () => void
}

const MAX = 50

/** UI guidelines: Ctrl+K palette. Unmounts when closed so query and selection reset cleanly on every reopen. */
export function CommandPalette({ open, commands, onClose }: Props) {
  if (!open) {
    return null
  }

  return <CommandPaletteDialog commands={commands} onClose={onClose} />
}

function CommandPaletteDialog({ commands, onClose }: Omit<Props, 'open'>) {
  const [query, setQuery] = useState('')
  const [active, setActive] = useState(0)
  const input = useRef<HTMLInputElement>(null)
  const listId = useId()

  const matches = useMemo(() => {
    const words = query.toLowerCase().split(/\s+/).filter(Boolean)
    return commands.filter((c) => words.every((w) => `${c.label} ${c.hint ?? ''}`.toLowerCase().includes(w))).slice(0, MAX)
  }, [commands, query])

  useEffect(() => {
    const previous = document.activeElement as HTMLElement | null
    input.current?.focus()
    return () => previous?.focus()
  }, [])

  const current = Math.min(active, Math.max(0, matches.length - 1))

  const run = (c: Command | undefined) => {
    if (!c) {
      return
    }

    onClose()
    c.run()
  }

  const onKeyDown = (e: KeyboardEvent) => {
    if (e.key === 'Escape') {
      e.preventDefault()
      onClose()
    } else if (e.key === 'ArrowDown') {
      e.preventDefault()
      setActive((current + 1) % Math.max(1, matches.length))
    } else if (e.key === 'ArrowUp') {
      e.preventDefault()
      setActive((current - 1 + matches.length) % Math.max(1, matches.length))
    } else if (e.key === 'Enter') {
      e.preventDefault()
      run(matches[current])
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-start justify-center bg-foreground/20 pt-[12vh] backdrop-blur-[1px]" onMouseDown={onClose}>
      <div
        role="dialog"
        aria-modal="true"
        aria-label="Command palette"
        onMouseDown={(e) => e.stopPropagation()}
        className="w-[min(560px,92vw)] overflow-hidden rounded-dialog border border-border bg-card shadow-card-drag"
      >
        <div className="flex items-center gap-2 border-b border-border px-3.5 transition-colors duration-150 ease-out focus-within:border-b-primary focus-within:ring-2 focus-within:ring-inset focus-within:ring-ring/40">
          <Search aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
          <input
            ref={input}
            role="combobox"
            aria-expanded="true"
            aria-controls={listId}
            aria-activedescendant={matches[current] ? `${listId}-${current}` : undefined}
            aria-label="Type a command or ticket key"
            value={query}
            onChange={(e) => {
              setQuery(e.target.value)
              setActive(0)
            }}
            onKeyDown={onKeyDown}
            placeholder="Type a command or ticket key…"
            className="h-11 flex-1 border-0 bg-transparent text-[14px] text-foreground outline-none placeholder:text-muted-foreground"
          />
          <kbd className="rounded-md border border-border bg-muted px-1.5 py-0.5 font-mono text-[12px] text-muted-foreground">Esc</kbd>
        </div>
        <ul id={listId} role="listbox" aria-label="Commands" className="max-h-80 overflow-y-auto p-1.5">
          {matches.length === 0 && <li className="px-3 py-4 text-center text-[13px] text-muted-foreground">No matching command</li>}
          {matches.map((c, i) => (
            <li
              key={c.id}
              id={`${listId}-${i}`}
              role="option"
              aria-selected={i === current}
              onMouseEnter={() => setActive(i)}
              onClick={() => run(c)}
              className={`flex cursor-pointer items-center gap-2.5 rounded-input px-2.5 py-2 text-[14px] transition-colors duration-150 ease-out ${
                i === current ? 'bg-muted text-foreground' : 'text-foreground'
              }`}
            >
              {c.icon && <c.icon aria-hidden="true" className={`size-4 shrink-0 ${i === current ? 'text-primary' : 'text-muted-foreground'}`} />}
              <span className="min-w-0 flex-1 truncate">{c.label}</span>
              {c.hint && <span className="shrink-0 text-[12px] text-muted-foreground">{c.hint}</span>}
            </li>
          ))}
        </ul>
      </div>
    </div>
  )
}
