import { useCallback, useEffect, useLayoutEffect, useRef, useState, type DragEvent, type KeyboardEvent, type ReactNode } from 'react'
import { ArrowLeftRight, Columns2, MoreHorizontal, Plus, Rows2, X, type LucideIcon } from 'lucide-react'
import { ResizeHandle } from '../../shared/ui/ResizeHandle'
import {
  activateTab,
  closeGroup,
  closeTab,
  listGroups,
  moveTabToGroup,
  moveTabToOtherPane,
  openTab,
  paneTabLabel,
  resizeSplit,
  splitGroupWithTab,
  type DropZone,
  type PaneGroup,
  type PaneNode,
  type PaneSplit,
  type PaneTab,
} from './paneTree'

const DRAG_MIME = 'application/x-kanbanshift-pane-tab'
const MIN_PANE_PIXELS = 260

interface DragPayload {
  fromGroupId: string
  tabId: string
}

export interface PaneLayoutProps {
  /** What is on the screen. It can be a part of the whole tree, so a change is a function for the whole one. */
  root: PaneNode
  onChange: (change: (panes: PaneNode) => PaneNode) => void
  renderTab: (tab: PaneTab) => ReactNode
  keepMounted?: (tab: PaneTab) => boolean
  badge?: (tab: PaneTab) => string | number | undefined
  icon?: (tab: PaneTab) => ReactNode
  /** The file has changes that are not saved. */
  isDirty?: (tab: PaneTab) => boolean
  /** Tabs that the menu of a pane can open again. */
  closedTabs?: readonly PaneTab[]
  className?: string
}

function readDragPayload(event: DragEvent<HTMLElement>, fallback: DragPayload | null): DragPayload | null {
  try {
    const raw = event.dataTransfer.getData(DRAG_MIME)

    if (raw) {
      const parsed = JSON.parse(raw) as unknown

      if (
        typeof parsed === 'object' &&
        parsed !== null &&
        typeof (parsed as DragPayload).fromGroupId === 'string' &&
        typeof (parsed as DragPayload).tabId === 'string'
      ) {
        return parsed as DragPayload
      }
    }
  } catch {
    // Ignore malformed drag payloads.
  }

  return fallback
}

function detectDropZone(event: DragEvent<HTMLElement>): DropZone {
  const rect = event.currentTarget.getBoundingClientRect()

  if (rect.width <= 0 || rect.height <= 0) {
    return 'center'
  }

  const x = (event.clientX - rect.left) / rect.width
  const y = (event.clientY - rect.top) / rect.height

  if (x < 0.25) {
    return 'left'
  }

  if (x > 0.75) {
    return 'right'
  }

  if (y < 0.25) {
    return 'top'
  }

  if (y > 0.75) {
    return 'bottom'
  }

  return 'center'
}

const ZONE_OVERLAY_CLASS: Record<DropZone, string> = {
  center: 'inset-2',
  left: 'inset-y-2 left-2 right-1/2',
  right: 'inset-y-2 left-1/2 right-2',
  top: 'inset-x-2 top-2 bottom-1/2',
  bottom: 'inset-x-2 top-1/2 bottom-2',
}

export function PaneLayout({ root, className, ...rest }: PaneLayoutProps) {
  const [dragging, setDragging] = useState<DragPayload | null>(null)
  const { onChange } = rest

  const handleDrop = useCallback(
    ({ fromGroupId, tabId }: DragPayload, targetGroupId: string, zone: DropZone, insertIndex?: number) => {
      setDragging(null)
      onChange((panes) =>
        zone === 'center'
          ? moveTabToGroup(panes, fromGroupId, tabId, targetGroupId, insertIndex)
          : splitGroupWithTab(panes, fromGroupId, tabId, targetGroupId, zone),
      )
    },
    [onChange],
  )

  const shared: PaneShared = { ...rest, groupCount: listGroups(root).length, dragging, setDragging, onDrop: handleDrop }
  return (
    <div className={`flex min-h-0 min-w-0 flex-1 overflow-hidden bg-background ${className ?? ''}`}>
      <PaneNodeView node={root} shared={shared} />
    </div>
  )
}

interface PaneShared extends Omit<PaneLayoutProps, 'root' | 'className'> {
  groupCount: number
  dragging: DragPayload | null
  setDragging: (payload: DragPayload | null) => void
  onDrop: (payload: DragPayload, targetGroupId: string, zone: DropZone, insertIndex?: number) => void
}

function PaneNodeView({ node, shared }: { node: PaneNode; shared: PaneShared }) {
  return node.type === 'group' ? <PaneGroupView group={node} shared={shared} /> : <PaneSplitView split={node} shared={shared} />
}

function PaneSplitView({ split, shared }: { split: PaneSplit; shared: PaneShared }) {
  const isRow = split.direction === 'row'
  const container = useRef<HTMLDivElement>(null)
  const panes = useRef<(HTMLDivElement | null)[]>([])
  const [length, setLength] = useState(1000)

  useLayoutEffect(() => {
    const element = container.current

    if (!element) {
      return undefined
    }

    const measure = () => {
      const next = isRow ? element.clientWidth : element.clientHeight

      if (next > 0) {
        setLength(next)
      }
    }
    measure()

    if (typeof ResizeObserver === 'undefined') {
      return undefined
    }

    const observer = new ResizeObserver(measure)
    observer.observe(element)
    return () => observer.disconnect()
  }, [isRow])

  const setSize = (element: HTMLDivElement | null, size: number) => {
    if (element) {
      element.style.flex = `${size} 1 0%`
    }
  }

  return (
    <div ref={container} data-direction={split.direction} className={`flex min-h-0 min-w-0 flex-1 overflow-hidden ${isRow ? 'flex-row' : 'flex-col'}`}>
      {split.children.map((child, index) => {
        const next = split.children[index + 1]
        const size = split.sizes[index]!
        const both = next ? size + split.sizes[index + 1]! : size
        const pixels = Math.round((both / 100) * length)
        const smallest = Math.min(MIN_PANE_PIXELS, Math.round(pixels / 2))
        return (
          <div key={child.id} className="contents">
            <div
              ref={(element) => {
                panes.current[index] = element
                setSize(element, size)
              }}
              className="flex min-h-0 min-w-0 overflow-hidden"
            >
              <PaneNodeView node={child} shared={shared} />
            </div>
            {next && (
              <ResizeHandle
                orientation={isRow ? 'vertical' : 'horizontal'}
                label={isRow ? 'Resize the panes side by side' : 'Resize the panes above each other'}
                value={Math.round(pixels * (1 - size / both))}
                min={smallest}
                max={pixels - smallest}
                onDragStart={() => container.current?.setAttribute('data-dock-resizing', 'true')}
                onDrag={(second) => {
                  setSize(panes.current[index] ?? null, both * (1 - second / pixels))
                  setSize(panes.current[index + 1] ?? null, both * (second / pixels))
                }}
                onDragEnd={() => {
                  container.current?.removeAttribute('data-dock-resizing')
                  window.dispatchEvent(new Event('kanbanshift:dock-resize-end'))
                }}
                onChange={(second) => shared.onChange((panes) => resizeSplit(panes, child.id, next.id, 1 - second / pixels))}
              />
            )}
          </div>
        )
      })}
    </div>
  )
}

/** File and pull request tabs also support middle-click and Delete. */
const isExtra = (tab: PaneTab) => tab.kind === 'file' || tab.kind === 'diff' || tab.kind === 'pullRequest'

const barLabel = (tabs: readonly PaneTab[]) =>
  tabs.every((tab) => tab.kind === 'chat') ? 'Chat pane' : tabs.every(isExtra) ? 'Open files' : 'Ticket workspace'

function PaneGroupView({ group, shared }: { group: PaneGroup; shared: PaneShared }) {
  const { onChange, dragging, setDragging, onDrop, renderTab, keepMounted } = shared
  const [dropZone, setDropZone] = useState<DropZone | null>(null)
  const tabRefs = useRef<Record<string, HTMLButtonElement | null>>({})
  const active = group.tabs.find((tab) => tab.id === group.active) ?? null
  const activeId = active?.id
  const canClose = group.tabs.length > 1 || shared.groupCount > 1

  // A tab that something else opened can be outside the bar.
  useEffect(() => {
    if (activeId) {
      tabRefs.current[activeId]?.parentElement?.scrollIntoView?.({ block: 'nearest', inline: 'nearest' })
    }
  }, [activeId])

  const select = (tab: PaneTab | undefined, focus = false) => {
    if (tab) {
      onChange((panes) => activateTab(panes, group.id, tab.id))

      if (focus) {
        tabRefs.current[tab.id]?.focus()
      }
    }
  }

  const close = (tab: PaneTab) => {
    if (!canClose) {
      return
    }

    const index = group.tabs.indexOf(tab)
    const next = tab === active ? group.tabs[index + 1] ?? group.tabs[index - 1] : active
    if (next) {
      tabRefs.current[next.id]?.focus()
    }

    onChange((panes) => closeTab(panes, group.id, tab.id))
  }

  const handleTabKeyDown = (event: KeyboardEvent<HTMLButtonElement>, index: number, tab: PaneTab) => {
    const count = group.tabs.length
    const target = { ArrowRight: index + 1, ArrowLeft: index - 1 + count, Home: 0, End: count - 1 }[event.key]

    if (target !== undefined) {
      event.preventDefault()
      select(group.tabs[target % count], true)
    } else if (event.key === 'Delete' && isExtra(tab)) {
      event.preventDefault()
      close(tab)
    }
  }

  const drop = (event: DragEvent<HTMLElement>, zone: DropZone, index?: number) => {
    event.preventDefault()
    event.stopPropagation()
    const payload = readDragPayload(event, dragging)
    setDropZone(null)

    if (payload) {
      onDrop(payload, group.id, zone, index)
    }
  }

  // Files from the Explorer of the system must not look like a tab.
  const over = (event: DragEvent<HTMLElement>, zone: DropZone) => {
    if (dragging) {
      event.preventDefault()
      setDropZone(zone)
    }
  }

  return (
    <section data-pane-group={group.id} className="relative flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-background">
      {group.tabs.length > 0 && (
        <div className="flex h-9 shrink-0 items-center gap-1 border-b border-border bg-tabbar px-1.5">
          <div
            role="tablist"
            aria-label={barLabel(group.tabs)}
            onDragOver={(event) => over(event, 'center')}
            onDragLeave={() => setDropZone(null)}
            onDrop={(event) => drop(event, 'center')}
            className="flex min-w-0 items-center gap-0.5 overflow-x-auto [scrollbar-width:none]"
          >
            {group.tabs.map((tab, index) => {
              const selected = tab === active
              const label = paneTabLabel(tab)
              const badge = shared.badge?.(tab)
              const dirty = shared.isDirty?.(tab) ?? false
              const showClose = canClose && (selected || isExtra(tab))
              return (
                <div
                  key={tab.id}
                  draggable
                  title={'path' in tab ? tab.path : undefined}
                  onDragStart={(event) => {
                    const payload: DragPayload = { fromGroupId: group.id, tabId: tab.id }

                    try {
                      event.dataTransfer.setData(DRAG_MIME, JSON.stringify(payload))
                    } catch {
                      // Some synthetic test events do not support setData.
                    }

                    setDragging(payload)
                  }}
                  onDragEnd={() => {
                    setDropZone(null)
                    setDragging(null)
                  }}
                  onDragOver={(event) => {
                    event.stopPropagation()
                    over(event, 'center')
                  }}
                  onDrop={(event) => drop(event, 'center', index)}
                  className={`group flex h-7 shrink-0 items-center rounded-control text-ui ${
                    selected ? 'bg-tab-active text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
                  }`}
                >
                  <button
                    ref={(element) => {
                      tabRefs.current[tab.id] = element
                    }}
                    type="button"
                    role="tab"
                    aria-selected={selected}
                    tabIndex={selected ? 0 : -1}
                    onClick={() => select(tab)}
                    onAuxClick={(event) => {
                      if (event.button === 1 && isExtra(tab)) {
                        close(tab)
                      }
                    }}
                    onKeyDown={(event) => handleTabKeyDown(event, index, tab)}
                    className={`flex h-full cursor-pointer items-center gap-1.5 pl-1.5 ${showClose ? 'pr-1' : 'pr-2'}`}
                  >
                    {shared.icon?.(tab)}
                    <span className="max-w-44 truncate">{label}</span>
                    {dirty && <span className="text-meta font-normal text-warning">Not saved</span>}
                    {badge !== undefined && <span className="text-meta tabular-nums text-muted-foreground">{badge}</span>}
                  </button>
                  {showClose && (
                    <button
                      type="button"
                      aria-label={`Close ${label}`}
                      title={`Close ${label}`}
                      onClick={() => close(tab)}
                      className="mr-1 inline-flex size-4 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-border hover:text-foreground"
                    >
                      <X aria-hidden="true" className="size-3" />
                    </button>
                  )}
                </div>
              )
            })}
          </div>
          <AddTabMenu group={group} shared={shared} />
          <div className="flex-1" />
          {active && <PaneMenu group={group} tab={active} shared={shared} />}
        </div>
      )}

      <div
        data-pane-body={group.id}
        onDragOver={(event) => over(event, detectDropZone(event))}
        onDragLeave={() => setDropZone(null)}
        onDrop={(event) => drop(event, detectDropZone(event))}
        className="relative flex min-h-0 flex-1 flex-col overflow-hidden"
      >
        {group.tabs.map((tab) =>
          tab === active || keepMounted?.(tab) ? (
            <div
              key={tab.id}
              role="tabpanel"
              aria-label={paneTabLabel(tab)}
              hidden={tab !== active}
              className={tab === active ? 'flex min-h-0 flex-1 flex-col overflow-hidden' : 'hidden'}
            >
              {renderTab(tab)}
            </div>
          ) : null,
        )}
        {/* A terminal or an editor would take the drag for itself. */}
        {dragging && <div aria-hidden="true" className="absolute inset-0 z-10" />}
        {dropZone && (
          <div
            aria-hidden="true"
            data-drop-zone={dropZone}
            className={`pointer-events-none absolute z-20 rounded-card border-2 border-primary bg-primary/10 ${ZONE_OVERLAY_CLASS[dropZone]}`}
          />
        )}
      </div>
    </section>
  )
}

interface MenuItem {
  icon: ReactNode
  text: string
  change: (panes: PaneNode) => PaneNode
  disabled?: boolean
}

/** A button of the tab bar with a list below it. */
function BarMenu({ label, title, icon: Icon, items, align, onChange }: { label: string; title: string; icon: LucideIcon; items: readonly MenuItem[]; align: 'left' | 'right'; onChange: PaneShared['onChange'] }) {
  const [at, setAt] = useState<{ top: number; left?: number; right?: number } | null>(null)
  const trigger = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!at) {
      return undefined
    }

    menu.current?.querySelector<HTMLElement>('[role="menuitem"]:not(:disabled)')?.focus()
    const close = () => setAt(null)
    const onMouseDown = (event: MouseEvent) => {
      if (!menu.current?.contains(event.target as Node) && !trigger.current?.contains(event.target as Node)) {
        close()
      }
    }
    window.addEventListener('mousedown', onMouseDown)
    window.addEventListener('resize', close)
    return () => {
      window.removeEventListener('mousedown', onMouseDown)
      window.removeEventListener('resize', close)
    }
  }, [at])

  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const entries = [...(menu.current?.querySelectorAll<HTMLElement>('[role="menuitem"]:not(:disabled)') ?? [])]
    const current = entries.indexOf(document.activeElement as HTMLElement)
    const step = { ArrowDown: 1, ArrowUp: -1 }[event.key]

    if (step) {
      event.preventDefault()
      entries[(current + step + entries.length) % entries.length]?.focus()
    } else if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      setAt(null)
      trigger.current?.focus()
    }
  }

  const toggle = () => {
    const box = trigger.current!.getBoundingClientRect()
    // The pane hides what leaves it, so the list is placed on the window.
    setAt((prev) => (prev ? null : { top: box.bottom + 4, ...(align === 'left' ? { left: box.left } : { right: window.innerWidth - box.right }) }))
  }

  return (
    <>
      <button
        ref={trigger}
        type="button"
        aria-label={label}
        title={title}
        aria-haspopup="menu"
        aria-expanded={at !== null}
        onClick={toggle}
        className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
      >
        <Icon aria-hidden="true" className="size-4" />
      </button>
      {at && (
        <div
          ref={(element) => {
            menu.current = element

            if (element) {
              element.style.top = `${at.top}px`
              element.style.left = at.left === undefined ? 'auto' : `${at.left}px`
              element.style.right = at.right === undefined ? 'auto' : `${at.right}px`
            }
          }}
          role="menu"
          aria-label={label}
          onKeyDown={handleKeyDown}
          className="fixed z-50 flex min-w-44 flex-col rounded-card border border-border bg-card p-1 shadow-card-drag"
        >
          {items.map(({ icon, text, change, disabled = false }) => (
            <button
              key={text}
              type="button"
              role="menuitem"
              disabled={disabled}
              onClick={() => {
                setAt(null)
                onChange(change)
              }}
              className="flex cursor-pointer items-center gap-2 whitespace-nowrap rounded-control px-2 py-1.5 text-left text-ui text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
            >
              <span className="flex size-3.5 shrink-0 items-center justify-center text-muted-foreground">{icon}</span>
              <span>{text}</span>
            </button>
          ))}
        </div>
      )}
    </>
  )
}

const menuIcon = (Icon: LucideIcon) => <Icon aria-hidden="true" className="size-3.5" />

/** Tabs of the ticket that are not open. */
function AddTabMenu({ group, shared }: { group: PaneGroup; shared: PaneShared }) {
  const { onChange, closedTabs = [], icon } = shared

  if (closedTabs.length === 0) {
    return null
  }

  return (
    <BarMenu
      label="Open a tab"
      title="Open a tab"
      icon={Plus}
      align="left"
      onChange={onChange}
      items={closedTabs.map((tab) => ({ icon: icon?.(tab), text: `Open ${paneTabLabel(tab)}`, change: (panes) => openInPane(panes, tab, group.id) }))}
    />
  )
}

function PaneMenu({ group, tab, shared }: { group: PaneGroup; tab: PaneTab; shared: PaneShared }) {
  const { onChange, groupCount } = shared
  const label = paneTabLabel(tab)
  const alone = group.tabs.length === 1
  const items: MenuItem[] = [
    { icon: menuIcon(Columns2), text: `Split ${label} right`, change: (panes) => splitGroupWithTab(panes, group.id, tab.id, group.id, 'right'), disabled: alone },
    { icon: menuIcon(Rows2), text: `Split ${label} down`, change: (panes) => splitGroupWithTab(panes, group.id, tab.id, group.id, 'bottom'), disabled: alone },
    ...(groupCount > 1 ? [{ icon: menuIcon(ArrowLeftRight), text: `Move ${label} to the other pane`, change: (panes: PaneNode) => moveTabToOtherPane(panes, group.id, tab.id) }] : []),
    { icon: menuIcon(X), text: `Close ${label}`, change: (panes) => closeTab(panes, group.id, tab.id), disabled: alone && groupCount === 1 },
    ...(groupCount > 1 && !alone ? [{ icon: menuIcon(X), text: 'Close this pane', change: (panes: PaneNode) => closeGroup(panes, group.id) }] : []),
  ]
  return <BarMenu label="Pane actions" title="Split, move or close" icon={MoreHorizontal} align="right" onChange={onChange} items={items} />
}

/** "Open" in the menu of a pane means: in this pane. */
function openInPane(root: PaneNode, tab: PaneTab, groupId: string): PaneNode {
  const panes = openTab(root, tab)
  const at = listGroups(panes).find((group) => group.tabs.some((t) => t.id === tab.id))
  return at && at.id !== groupId ? moveTabToGroup(panes, at.id, tab.id, groupId) : panes
}
