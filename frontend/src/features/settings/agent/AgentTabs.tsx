import { useRef, type KeyboardEvent, type ReactNode } from 'react'
import type { AgentTabDefinition, AgentTabId } from './types'

interface AgentTabsProps {
  label: string
  items: readonly AgentTabDefinition[]
  value: AgentTabId
  onChange: (tab: AgentTabId) => void
  idPrefix?: string
  className?: string
}

/**
 * Keyboard-accessible Warm Paper horizontal tab bar for the 6 AI agent settings tabs.
 * Mirrors the WAI-ARIA roving tabindex pattern of Tabs.tsx without the 3-tab ticket-panel cap.
 */
export function AgentTabs({ label, items, value, onChange, idPrefix = 'agent-settings', className }: AgentTabsProps) {
  const refs = useRef<(HTMLButtonElement | null)[]>([])

  const moveFocus = (startIndex: number, step: 1 | -1) => {
    if (items.length === 0) {
      return
    }

    const nextIndex = (startIndex + step + items.length) % items.length
    const nextItem = items[nextIndex]

    if (nextItem) {
      onChange(nextItem.id)
      refs.current[nextIndex]?.focus()
    }
  }

  const focusEdge = (fromEnd: boolean) => {
    if (items.length === 0) {
      return
    }

    const edgeIndex = fromEnd ? items.length - 1 : 0
    const edgeItem = items[edgeIndex]

    if (edgeItem) {
      onChange(edgeItem.id)
      refs.current[edgeIndex]?.focus()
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

  const listClass = ['flex flex-wrap items-end gap-x-5 gap-y-1 border-b border-border', className].filter(Boolean).join(' ')

  return (
    <div role="tablist" aria-label={label} className={listClass}>
      {items.map((item, index) => {
        const selected = item.id === value
        const Icon = item.icon
        const tabId = `${idPrefix}-tab-${item.id}`
        const panelId = `${idPrefix}-panel-${item.id}`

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
            onClick={() => onChange(item.id)}
            onKeyDown={(event) => onKeyDown(event, index)}
            className={`-mb-px inline-flex h-10 shrink-0 cursor-pointer items-center gap-1.5 border-b-2 px-1 text-[14px] transition-colors duration-150 ease-out ${
              selected ? 'border-primary font-semibold text-foreground' : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            <Icon aria-hidden="true" className={`size-4 shrink-0 ${selected ? 'text-primary' : 'text-muted-foreground'}`} />
            <span>{item.label}</span>
          </button>
        )
      })}
    </div>
  )
}

interface AgentTabPanelProps {
  tabId: AgentTabId
  idPrefix?: string
  className?: string
  children: ReactNode
}

export function AgentTabPanel({ tabId, idPrefix = 'agent-settings', className, children }: AgentTabPanelProps) {
  return (
    <div
      role="tabpanel"
      id={`${idPrefix}-panel-${tabId}`}
      aria-labelledby={`${idPrefix}-tab-${tabId}`}
      className={className}
    >
      {children}
    </div>
  )
}
