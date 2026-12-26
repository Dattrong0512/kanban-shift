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

/** The chat alone needs no tab. Its pane gets tabs when another one is dropped there. */
const isChatAlone = (group: PaneGroup) => group.tabs.length === 1 && group.tabs[0]!.kind === 'chat'

/** These have a close button. The others are part of every ticket, so the menu closes them. */
const isExtra = (tab: PaneTab) => tab.kind === 'file' || tab.kind === 'diff' || tab.kind === 'pullRequest'

function PaneGroupView({ group, shared }: { group: PaneGroup; shared: PaneShared }) {
  const { onChange, dragging, setDragging, onDrop, renderTab, keepMounted } = shared
  const [dropZone, setDropZone] = useState<DropZone | null>(null)
  const tabRefs = useRef<Record<string, HTMLButtonElement | null>>({})
  const active = group.tabs.find((tab) => tab.id === group.active) ?? null

  const select = (tab: PaneTab | undefined, focus = false) => {
    if (tab) {
      onChange((panes) => activateTab(panes, group.id, tab.id))

      if (focus) {
        tabRefs.current[tab.id]?.focus()
      }
    }
  }

  const close = (tab: PaneTab) => onChange((panes) => closeTab(panes, group.id, tab.id))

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
      {!isChatAlone(group) && (
        <div className="flex shrink-0 items-stretch gap-1 border-b border-border bg-background pl-4 pr-1.5">
          <div
            role="tablist"
            aria-label={group.tabs.some((tab) => !isExtra(tab)) ? 'Ticket workspace' : 'Open files'}
            onDragOver={(event) => over(event, 'center')}
            onDragLeave={() => setDropZone(null)}
            onDrop={(event) => drop(event, 'center')}
            className="flex min-w-0 flex-1 items-end gap-4 overflow-x-auto [scrollbar-width:none]"
          >
            {group.tabs.map((tab, index) => {
              const selected = tab === active
              const label = paneTabLabel(tab)
              const badge = shared.badge?.(tab)
              const dirty = shared.isDirty?.(tab) ?? false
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
                  className={`-mb-px flex h-10 shrink-0 items-center border-b-2 text-ui transition-colors duration-150 ease-out ${
                    selected ? 'border-primary font-semibold text-foreground' : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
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
                    className="flex h-full cursor-pointer items-center gap-1.5 px-1"
                  >
                    <span className="max-w-44 truncate">{label}</span>
                    {dirty && <span className="text-meta font-normal text-warning">Not saved</span>}
                    {badge !== undefined && <span className="font-mono text-code text-muted-foreground">{badge}</span>}
                  </button>
                  {isExtra(tab) && (
                    <button
                      type="button"
                      aria-label={`Close ${label}`}
                      onClick={() => close(tab)}
                      className="inline-flex size-5 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
                    >
                      <X aria-hidden="true" className="size-3.5" />
                    </button>
                  )}
                </div>
              )
            })}
          </div>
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
              role={isChatAlone(group) ? undefined : 'tabpanel'}
              aria-label={isChatAlone(group) ? undefined : paneTabLabel(tab)}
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

function PaneMenu({ group, tab, shared }: { group: PaneGroup; tab: PaneTab; shared: PaneShared }) {
  const { onChange, groupCount, closedTabs = [] } = shared
  const [open, setOpen] = useState(false)
  const trigger = useRef<HTMLButtonElement>(null)
  const menu = useRef<HTMLDivElement>(null)
  const label = paneTabLabel(tab)
  const alone = group.tabs.length === 1

  useEffect(() => {
    if (!open) {
      return undefined
    }

    menu.current?.querySelector<HTMLElement>('[role="menuitem"]:not(:disabled)')?.focus()
    const onMouseDown = (event: MouseEvent) => {
      if (!menu.current?.contains(event.target as Node) && !trigger.current?.contains(event.target as Node)) {
        setOpen(false)
      }
    }
    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [open])

  const handleKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const items = [...(menu.current?.querySelectorAll<HTMLElement>('[role="menuitem"]:not(:disabled)') ?? [])]
    const current = items.indexOf(document.activeElement as HTMLElement)
    const step = { ArrowDown: 1, ArrowUp: -1 }[event.key]

    if (step) {
      event.preventDefault()
      items[(current + step + items.length) % items.length]?.focus()
    } else if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      setOpen(false)
      trigger.current?.focus()
    }
  }

  const item = (icon: LucideIcon, text: string, change: (panes: PaneNode) => PaneNode, disabled = false) => {
    const Icon = icon
    return (
      <button
        key={text}
        type="button"
        role="menuitem"
        disabled={disabled}
        onClick={() => {
          setOpen(false)
          onChange(change)
        }}
        className="flex cursor-pointer items-center gap-2 whitespace-nowrap rounded-control px-2.5 py-1.5 text-left text-ui text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
      >
        <Icon aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
        <span>{text}</span>
      </button>
    )
  }

  return (
    <div className="relative flex shrink-0 items-center">
      <button
        ref={trigger}
        type="button"
        aria-label="Pane actions"
        title="Split, move or open a tab"
        aria-haspopup="menu"
        aria-expanded={open}
        onClick={() => setOpen(!open)}
        className="inline-flex size-7 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </button>
      {open && (
        <div
          ref={menu}
          role="menu"
          aria-label="Pane actions"
          onKeyDown={handleKeyDown}
          className="absolute right-0 top-full z-30 mt-1 flex flex-col rounded-control border border-border bg-card p-1 shadow-card-drag"
        >
          {item(Columns2, `Split ${label} right`, (panes) => splitGroupWithTab(panes, group.id, tab.id, group.id, 'right'), alone)}
          {item(Rows2, `Split ${label} down`, (panes) => splitGroupWithTab(panes, group.id, tab.id, group.id, 'bottom'), alone)}
          {groupCount > 1 && item(ArrowLeftRight, `Move ${label} to the other pane`, (panes) => moveTabToOtherPane(panes, group.id, tab.id))}
          {item(X, `Close ${label}`, (panes) => closeTab(panes, group.id, tab.id))}
          {groupCount > 1 && !alone && item(X, 'Close this pane', (panes) => closeGroup(panes, group.id))}
          {closedTabs.length > 0 && <div role="separator" className="my-1 border-t border-border" />}
          {closedTabs.map((closed) =>
            item(Plus, `Open ${paneTabLabel(closed)}`, (panes) => openInPane(panes, closed, group.id)),
          )}
        </div>
      )}
    </div>
  )
}

/** "Open" in the menu of a pane means: in this pane. */
function openInPane(root: PaneNode, tab: PaneTab, groupId: string): PaneNode {
  const panes = openTab(root, tab)
  const at = listGroups(panes).find((group) => group.tabs.some((t) => t.id === tab.id))
  return at && at.id !== groupId ? moveTabToGroup(panes, at.id, tab.id, groupId) : panes
}
