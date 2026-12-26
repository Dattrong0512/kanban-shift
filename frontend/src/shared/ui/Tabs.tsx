import { useRef, type KeyboardEvent, type ReactNode } from 'react'
import type { LucideIcon } from 'lucide-react'

export interface TabItem<T extends string = string> {
  id: T
  label: string
  icon?: LucideIcon
  badge?: string | number
  disabled?: boolean
}

export type MaxFiveTabs<T extends string = string> =
  | readonly [TabItem<T>]
  | readonly [TabItem<T>, TabItem<T>]
  | readonly [TabItem<T>, TabItem<T>, TabItem<T>]
  | readonly [TabItem<T>, TabItem<T>, TabItem<T>, TabItem<T>]
  | readonly [TabItem<T>, TabItem<T>, TabItem<T>, TabItem<T>, TabItem<T>]

export interface TabsProps<T extends string = string> {
  label: string
  items: MaxFiveTabs<T>
  value: T
  onChange: (value: T) => void
  idPrefix?: string
  className?: string
}

/**
 * Shared horizontal tabs primitive (UI guidelines).
 * Supports up to 5 tabs with a 2px `--primary` active underline and roving keyboard navigation.
 */
export function Tabs<T extends string>({ label, items, value, onChange, idPrefix, className }: TabsProps<T>) {
  const refs = useRef<(HTMLButtonElement | null)[]>([])

  if (items.length > 5) {
    throw new Error('Tabs supports at most 5 tabs.')
  }

  const moveFocus = (startIndex: number, step: 1 | -1) => {
    for (let offset = 1; offset <= items.length; offset++) {
      const nextIndex = (startIndex + offset * step + items.length) % items.length
      const candidate = items[nextIndex]

      if (candidate && !candidate.disabled) {
        onChange(candidate.id)
        refs.current[nextIndex]?.focus()
        return
      }
    }
  }

  const focusEdge = (fromEnd: boolean) => {
    const order = items.map((item, index) => ({ item, index }))

    if (fromEnd) {
      order.reverse()
    }

    const found = order.find((entry) => !entry.item.disabled)

    if (found) {
      onChange(found.item.id)
      refs.current[found.index]?.focus()
    }
  }

  const onKeyDown = (event: KeyboardEvent<HTMLButtonElement>, index: number) => {
    if (event.key === 'ArrowRight') {
      event.preventDefault()
      moveFocus(index, 1)
    } else if (event.key === 'ArrowLeft') {
      event.preventDefault()
      moveFocus(index, -1)
    } else if (event.key === 'Home') {
      event.preventDefault()
      focusEdge(false)
    } else if (event.key === 'End') {
      event.preventDefault()
      focusEdge(true)
    }
  }

  const listClass = ['flex items-end gap-4 border-b border-border', className].filter(Boolean).join(' ')

  return (
    <div role="tablist" aria-label={label} className={listClass}>
      {items.map((item, index) => {
        const selected = item.id === value
        const tabId = idPrefix ? `${idPrefix}-tab-${item.id}` : undefined
        const panelId = idPrefix ? `${idPrefix}-panel-${item.id}` : undefined

        return (
          <button
            key={item.id}
            ref={(el) => {
              refs.current[index] = el
            }}
            id={tabId}
            type="button"
            role="tab"
            aria-selected={selected}
            aria-controls={panelId}
            tabIndex={selected ? 0 : -1}
            disabled={item.disabled}
            onClick={() => onChange(item.id)}
            onKeyDown={(event) => onKeyDown(event, index)}
            className={`-mb-px inline-flex h-9 cursor-pointer items-center gap-1.5 border-b-2 px-0.5 text-ui transition-colors duration-150 ease-out disabled:cursor-not-allowed disabled:opacity-50 ${
              selected ? 'border-primary font-medium text-foreground' : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            {item.icon && <item.icon aria-hidden="true" className="size-3.5 shrink-0" />}
            <span>{item.label}</span>
            {item.badge !== undefined && <span className="font-mono text-code text-muted-foreground">{item.badge}</span>}
          </button>
        )
      })}
    </div>
  )
}

export interface TabPanelProps {
  idPrefix?: string
  tabId: string
  active: boolean
  className?: string
  children: ReactNode
}

export function TabPanel({ idPrefix, tabId, active, className, children }: TabPanelProps) {
  if (!active) {
    return null
  }

  return (
    <div
      role="tabpanel"
      id={idPrefix ? `${idPrefix}-panel-${tabId}` : undefined}
      aria-labelledby={idPrefix ? `${idPrefix}-tab-${tabId}` : undefined}
      className={className}
    >
      {children}
    </div>
  )
}
