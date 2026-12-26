import { useCallback, useEffect, useRef, useState, type DragEvent, type KeyboardEvent, type ReactNode } from 'react'
import { ArrowLeftRight, Columns2, MoreVertical, Rows2, X } from 'lucide-react'
import { ResizeHandle } from '../../shared/ui/ResizeHandle'
import {
  activateTab,
  closeGroup,
  closeTab,
  listGroups,
  moveTabToGroup,
  moveTabToOtherPane,
  paneTabLabel,
  resizeSplit,
  splitGroupWithTab,
  type DropZone,
  type PaneGroup,
  type PaneNode,
  type PaneSplit,
  type PaneTab,
} from './paneStore'

const DRAG_MIME = 'application/x-kanbanshift-pane-tab'

interface DragPayload {
  fromGroupId: string
  tabId: string
}

export interface PaneLayoutProps {
  root: PaneNode
  onChange: (next: PaneNode) => void
  renderTab: (tab: PaneTab) => ReactNode
  keepMounted?: (tab: PaneTab) => boolean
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

export function PaneLayout({ root, onChange, renderTab, keepMounted, className }: PaneLayoutProps) {
  const [dragging, setDragging] = useState<DragPayload | null>(null)
  const groupCount = listGroups(root).length

  const handleDrop = useCallback(
    (payload: DragPayload, targetGroupId: string, zone: DropZone, insertIndex?: number) => {
      setDragging(null)

      if (zone === 'center') {
        onChange(moveTabToGroup(root, payload.fromGroupId, payload.tabId, targetGroupId, insertIndex))
        return
      }

      onChange(splitGroupWithTab(root, payload.fromGroupId, payload.tabId, targetGroupId, zone))
    },
    [onChange, root],
  )

  return (
    <div className={`flex min-h-0 min-w-0 flex-1 overflow-hidden bg-background ${className ?? ''}`}>
      <PaneNodeView
        node={root}
        root={root}
        groupCount={groupCount}
        dragging={dragging}
        onStartDrag={setDragging}
        onEndDrag={() => setDragging(null)}
        onDrop={handleDrop}
        onChange={onChange}
        renderTab={renderTab}
        keepMounted={keepMounted}
      />
    </div>
  )
}

interface PaneNodeViewProps {
  node: PaneNode
  root: PaneNode
  groupCount: number
  dragging: DragPayload | null
  onStartDrag: (payload: DragPayload) => void
  onEndDrag: () => void
  onDrop: (payload: DragPayload, targetGroupId: string, zone: DropZone, insertIndex?: number) => void
  onChange: (next: PaneNode) => void
  renderTab: (tab: PaneTab) => ReactNode
  keepMounted?: (tab: PaneTab) => boolean
}

function PaneNodeView(props: PaneNodeViewProps) {
  if (props.node.type === 'group') {
    return <PaneGroupView {...props} group={props.node} />
  }

  return <PaneSplitView {...props} split={props.node} />
}

function PaneSplitView({
  split,
  root,
  groupCount,
  dragging,
  onStartDrag,
  onEndDrag,
  onDrop,
  onChange,
  renderTab,
  keepMounted,
}: PaneNodeViewProps & { split: PaneSplit }) {
  const isRow = split.direction === 'row'
  const childRefs = useRef<(HTMLDivElement | null)[]>([])

  const applyChildSize = (el: HTMLDivElement | null, size: number) => {
    if (!el) {
      return
    }

    el.style.flexGrow = String(size)
    el.style.flexShrink = '1'
    el.style.flexBasis = '0%'
  }

  return (
    <div
      data-pane-split={split.id}
      data-direction={split.direction}
      className={`flex min-h-0 min-w-0 flex-1 overflow-hidden ${isRow ? 'flex-row' : 'flex-col'}`}
    >
      {split.children.map((child, index) => {
        const size = split.sizes[index] ?? 50
        const nextSize = split.sizes[index + 1] ?? 50
        const combined = size + nextSize

        return (
          <div key={child.id} className={`contents`}>
            <div
              ref={(el) => {
                childRefs.current[index] = el
                applyChildSize(el, size)
              }}
              className="flex min-h-0 min-w-0 overflow-hidden"
            >
              <PaneNodeView
                node={child}
                root={root}
                groupCount={groupCount}
                dragging={dragging}
                onStartDrag={onStartDrag}
                onEndDrag={onEndDrag}
                onDrop={onDrop}
                onChange={onChange}
                renderTab={renderTab}
                keepMounted={keepMounted}
              />
            </div>

            {index < split.children.length - 1 && (
              <ResizeHandle
                orientation={isRow ? 'vertical' : 'horizontal'}
                label={isRow ? 'Resize split panes horizontally' : 'Resize split panes vertically'}
                value={Math.round(combined - size)}
                min={Math.round(Math.min(15, combined / 2))}
                max={Math.round(combined - Math.min(15, combined / 2))}
                onDrag={(nextSecondSize) => {
                  const first = combined - nextSecondSize
                  applyChildSize(childRefs.current[index] ?? null, first)
                  applyChildSize(childRefs.current[index + 1] ?? null, nextSecondSize)
                }}
                onChange={(nextSecondSize) => {
                  onChange(resizeSplit(root, split.id, index, combined - nextSecondSize))
                }}
              />
            )}
          </div>
        )
      })}
    </div>
  )
}

function PaneGroupView({
  group,
  root,
  groupCount,
  dragging,
  onStartDrag,
  onEndDrag,
  onDrop,
  onChange,
  renderTab,
  keepMounted,
}: PaneNodeViewProps & { group: PaneGroup }) {
  const [dropZone, setDropZone] = useState<DropZone | null>(null)
  const [openMenuTabId, setOpenMenuTabId] = useState<string | null>(null)
  const tabRefs = useRef<Record<string, HTMLButtonElement | null>>({})
  const menuTriggerRefs = useRef<Record<string, HTMLButtonElement | null>>({})
  const menuRef = useRef<HTMLDivElement | null>(null)

  useEffect(() => {
    if (!openMenuTabId) {
      return undefined
    }

    const menuEl = menuRef.current
    const triggerEl = menuTriggerRefs.current[openMenuTabId]

    if (menuEl && triggerEl) {
      const box = triggerEl.getBoundingClientRect()
      const maxLeft = Math.max(8, window.innerWidth - menuEl.offsetWidth - 8)
      menuEl.style.top = `${Math.round(box.bottom + 4)}px`
      menuEl.style.left = `${Math.round(Math.max(8, Math.min(box.left, maxLeft)))}px`
    }

    menuEl?.querySelector<HTMLElement>('[role="menuitem"]')?.focus()

    const onMouseDown = (event: MouseEvent) => {
      const target = event.target as Node

      if (!menuRef.current?.contains(target) && !triggerEl?.contains(target)) {
        setOpenMenuTabId(null)
      }
    }

    const onKeyDown = (event: globalThis.KeyboardEvent) => {
      if (event.key === 'Escape') {
        setOpenMenuTabId(null)
        triggerEl?.focus()
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('mousedown', onMouseDown)
      window.removeEventListener('keydown', onKeyDown)
    }
  }, [openMenuTabId])

  const handleTabKeyDown = (event: KeyboardEvent<HTMLButtonElement>, index: number, tab: PaneTab) => {
    if (event.key === 'ArrowRight') {
      event.preventDefault()
      const next = group.tabs[(index + 1) % group.tabs.length]

      if (next) {
        onChange(activateTab(root, group.id, next.id))
        tabRefs.current[next.id]?.focus()
      }

      return
    }

    if (event.key === 'ArrowLeft') {
      event.preventDefault()
      const prev = group.tabs[(index - 1 + group.tabs.length) % group.tabs.length]

      if (prev) {
        onChange(activateTab(root, group.id, prev.id))
        tabRefs.current[prev.id]?.focus()
      }

      return
    }

    if (event.key === 'Home') {
      event.preventDefault()
      const first = group.tabs[0]

      if (first) {
        onChange(activateTab(root, group.id, first.id))
        tabRefs.current[first.id]?.focus()
      }

      return
    }

    if (event.key === 'End') {
      event.preventDefault()
      const last = group.tabs[group.tabs.length - 1]

      if (last) {
        onChange(activateTab(root, group.id, last.id))
        tabRefs.current[last.id]?.focus()
      }

      return
    }

    if (event.key === 'Delete') {
      event.preventDefault()
      onChange(closeTab(root, group.id, tab.id))
    }
  }

  const handleMenuKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    const items = [...(menuRef.current?.querySelectorAll<HTMLElement>('[role="menuitem"]') ?? [])]
    const current = items.indexOf(document.activeElement as HTMLElement)

    if (event.key === 'ArrowDown') {
      event.preventDefault()
      items[(current + 1) % items.length]?.focus()
    } else if (event.key === 'ArrowUp') {
      event.preventDefault()
      items[(current - 1 + items.length) % items.length]?.focus()
    }
  }

  const canSplit = group.tabs.length > 1

  return (
    <section
      aria-label={`Pane ${group.id}`}
      data-pane-group={group.id}
      className="relative flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-background"
    >
      <div
        role="tablist"
        aria-label="Pane tabs"
        onDragOver={(event) => {
          event.preventDefault()
          setDropZone('center')
        }}
        onDragLeave={() => setDropZone(null)}
        onDrop={(event) => {
          event.preventDefault()
          const payload = readDragPayload(event, dragging)
          setDropZone(null)

          if (payload) {
            onDrop(payload, group.id, 'center')
          }
        }}
        className="flex h-9 shrink-0 items-center gap-0.5 overflow-x-auto border-b border-border bg-surface px-1"
      >
        {group.tabs.map((tab, index) => {
          const active = group.active === tab.id
          const label = paneTabLabel(tab)

          return (
            <div
              key={tab.id}
              draggable
              onDragStart={(event) => {
                const payload: DragPayload = { fromGroupId: group.id, tabId: tab.id }

                try {
                  event.dataTransfer.setData(DRAG_MIME, JSON.stringify(payload))
                } catch {
                  // Some synthetic test events do not support setData.
                }

                onStartDrag(payload)
              }}
              onDragEnd={() => {
                setDropZone(null)
                onEndDrag()
              }}
              onDragOver={(event) => {
                event.preventDefault()
                event.stopPropagation()
              }}
              onDrop={(event) => {
                event.preventDefault()
                event.stopPropagation()
                const payload = readDragPayload(event, dragging)
                setDropZone(null)

                if (payload) {
                  onDrop(payload, group.id, 'center', index)
                }
              }}
              className={`relative flex h-7 shrink-0 items-center rounded-control border text-meta transition-colors duration-150 ${
                active
                  ? 'border-border bg-card font-semibold text-foreground shadow-card'
                  : 'border-transparent text-muted-foreground hover:bg-muted/70 hover:text-foreground'
              }`}
            >
              <button
                ref={(el) => {
                  tabRefs.current[tab.id] = el
                }}
                type="button"
                role="tab"
                aria-selected={active}
                tabIndex={active ? 0 : -1}
                onClick={() => onChange(activateTab(root, group.id, tab.id))}
                onKeyDown={(event) => handleTabKeyDown(event, index, tab)}
                className="flex h-full cursor-pointer items-center gap-1.5 rounded-control pl-2.5 pr-1 text-left focus-visible:outline-2"
              >
                <span className="max-w-44 truncate">{label}</span>
              </button>

              <button
                ref={(el) => {
                  menuTriggerRefs.current[tab.id] = el
                }}
                type="button"
                aria-label={`Actions for ${label}`}
                aria-haspopup="menu"
                aria-expanded={openMenuTabId === tab.id}
                onClick={() => setOpenMenuTabId((prev) => (prev === tab.id ? null : tab.id))}
                className="inline-flex size-5 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
              >
                <MoreVertical aria-hidden="true" className="size-3.5" />
              </button>

              <button
                type="button"
                aria-label={`Close ${label}`}
                onClick={() => onChange(closeTab(root, group.id, tab.id))}
                className="mr-0.5 inline-flex size-5 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
              >
                <X aria-hidden="true" className="size-3.5" />
              </button>

              {openMenuTabId === tab.id && (
                <div
                  ref={menuRef}
                  role="menu"
                  aria-label={`Tab menu for ${label}`}
                  onKeyDown={handleMenuKeyDown}
                  className="fixed z-40 mt-1 flex min-w-44 flex-col rounded-control border border-border bg-card p-1 shadow-card-drag"
                >
                  <button
                    type="button"
                    role="menuitem"
                    disabled={!canSplit}
                    onClick={() => {
                      setOpenMenuTabId(null)
                      onChange(splitGroupWithTab(root, group.id, tab.id, group.id, 'right'))
                    }}
                    className="flex cursor-pointer items-center gap-2 rounded-control px-2.5 py-1.5 text-left text-meta text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                  >
                    <Columns2 aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                    <span>Split right</span>
                  </button>
                  <button
                    type="button"
                    role="menuitem"
                    disabled={!canSplit}
                    onClick={() => {
                      setOpenMenuTabId(null)
                      onChange(splitGroupWithTab(root, group.id, tab.id, group.id, 'bottom'))
                    }}
                    className="flex cursor-pointer items-center gap-2 rounded-control px-2.5 py-1.5 text-left text-meta text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                  >
                    <Rows2 aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                    <span>Split down</span>
                  </button>
                  <button
                    type="button"
                    role="menuitem"
                    disabled={groupCount <= 1 && !canSplit}
                    onClick={() => {
                      setOpenMenuTabId(null)
                      onChange(moveTabToOtherPane(root, group.id, tab.id))
                    }}
                    className="flex cursor-pointer items-center gap-2 rounded-control px-2.5 py-1.5 text-left text-meta text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                  >
                    <ArrowLeftRight aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                    <span>Move to other pane</span>
                  </button>
                </div>
              )}
            </div>
          )
        })}

        {groupCount > 1 && (
          <button
            type="button"
            aria-label="Close pane"
            title="Close pane"
            onClick={() => onChange(closeGroup(root, group.id))}
            className="ml-auto inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
          >
            <X aria-hidden="true" className="size-3.5" />
          </button>
        )}
      </div>

      <div
        data-pane-body={group.id}
        onDragOver={(event) => {
          event.preventDefault()
          setDropZone(detectDropZone(event))
        }}
        onDragLeave={() => setDropZone(null)}
        onDrop={(event) => {
          event.preventDefault()
          const payload = readDragPayload(event, dragging)
          const zone = detectDropZone(event)
          setDropZone(null)

          if (payload) {
            onDrop(payload, group.id, zone)
          }
        }}
        className="relative flex min-h-0 flex-1 flex-col overflow-hidden"
      >
        {group.tabs.map((tab) => {
          const active = group.active === tab.id
          const sticky = keepMounted?.(tab) ?? false

          if (!active && !sticky) {
            return null
          }

          return (
            <div
              key={tab.id}
              role="tabpanel"
              aria-label={paneTabLabel(tab)}
              hidden={!active}
              className={active ? 'flex min-h-0 flex-1 flex-col overflow-hidden' : 'hidden'}
            >
              {renderTab(tab)}
            </div>
          )
        })}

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
