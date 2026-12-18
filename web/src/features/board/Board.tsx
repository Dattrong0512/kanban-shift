import { memo, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  DndContext,
  DragOverlay,
  PointerSensor,
  useDroppable,
  useSensor,
  useSensors,
  type DragEndEvent,
  type DragStartEvent,
} from '@dnd-kit/core'
import { createPortal } from 'react-dom'
import {
  Bookmark,
  CheckCircle2,
  CheckSquare,
  Circle,
  Download,
  MoreHorizontal,
  Plug,
  Search,
  Terminal,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../components/Button'
import type { AgentSummary } from '../../lib/agents'
import type { TicketCard } from '../../lib/jira'
import { COLUMNS, type Column, type WorkflowCard } from '../../lib/workflow'
import { DraggableCard, DragOverlayCard, TicketCardView } from './BoardCard'
import { relativeTime } from './cardMeta'
import { useTicketColumnMap } from './useWorkflowCards'

export { DraggableCard, relativeTime, TicketCardView }

const SENSOR_OPTIONS = { activationConstraint: { distance: 6 } } as const
const EMPTY_TICKETS: readonly TicketCard[] = []

interface ColumnAccent {
  borderClass: string
  iconClass: string
  icon: LucideIcon
}

/** 3px top accent borders and colored Lucide icons matching the agent-board mockup. */
const COLUMN_ACCENTS: Record<Column, ColumnAccent> = {
  backlog: { borderClass: 'border-t-subtle-foreground', iconClass: 'text-subtle-foreground', icon: Circle },
  explain: { borderClass: 'border-t-running', iconClass: 'text-running', icon: Search },
  plan: { borderClass: 'border-t-primary', iconClass: 'text-primary', icon: Bookmark },
  planReview: { borderClass: 'border-t-warning', iconClass: 'text-warning', icon: CheckCircle2 },
  implement: { borderClass: 'border-t-running', iconClass: 'text-running', icon: Terminal },
  testing: { borderClass: 'border-t-success', iconClass: 'text-success', icon: CheckSquare },
  codeReview: { borderClass: 'border-t-warning', iconClass: 'text-warning', icon: CheckCircle2 },
  done: { borderClass: 'border-t-success', iconClass: 'text-success', icon: CheckCircle2 },
}

interface Props {
  projectId?: string | null
  tickets?: readonly TicketCard[]
  workflows?: Map<string, WorkflowCard>
  agentSummaries?: Map<string, AgentSummary>
  selectedId?: string | null
  onSelect?: (ticketId: string) => void
  /** Enter on a focused card: open or focus the ticket terminal (or select the ticket). */
  onOpenTerminal?: (ticketId: string) => void
  /** Drag-and-drop or "Move to…": the server decides; Backlog cards open the start form instead. */
  onMove?: (ticketId: string, target: Column) => void
  /** When true and Backlog is empty, show a quick action to load tickets from Jira. */
  jiraConnected?: boolean
  /** Invoked when the user clicks the empty-Backlog Jira CTA while Jira is connected. */
  onLoadFromJira?: () => void
  /** Invoked when the user clicks the empty-Backlog Connect Jira CTA while Jira is disconnected. */
  onConnectJira?: () => void
  /** Optional column-level filter toggle invoked from a column's ⋯ overflow menu. */
  focusedColumn?: Column | null
  onFocusColumn?: (column: Column | null) => void
}

/** Kanban board (UI guidelines): drag cards between columns, or use "Move to…" / J, K, Enter from the keyboard. */
export const Board = memo(function Board({
  projectId = null,
  tickets = EMPTY_TICKETS,
  workflows,
  agentSummaries,
  selectedId = null,
  onSelect,
  onOpenTerminal,
  onMove,
  jiraConnected = false,
  onLoadFromJira,
  onConnectJira,
  focusedColumn = null,
  onFocusColumn,
}: Props) {
  const sensors = useSensors(useSensor(PointerSensor, SENSOR_OPTIONS))
  const boardRef = useRef<HTMLDivElement>(null)
  const [activeId, setActiveId] = useState<string | null>(null)
  const storeColumns = useTicketColumnMap(workflows === undefined ? projectId : null)

  // Group all tickets into columns in a single O(N) pass rather than filtering per column.
  const ticketsByColumn = useMemo(() => {
    const grouped = new Map<Column, TicketCard[]>()

    for (const col of COLUMNS) {
      grouped.set(col.id, [])
    }

    for (const ticket of tickets) {
      const col = (
        workflows !== undefined
          ? (workflows.get(ticket.id)?.column ?? ticket.column)
          : (storeColumns.get(ticket.id) ?? ticket.column)
      ) as Column
      const bucket = grouped.get(col)

      if (bucket) {
        bucket.push(ticket)
      }
    }

    return grouped
  }, [tickets, workflows, storeColumns])

  const activeTicket = useMemo(
    () => (activeId ? (tickets.find((t) => t.id === activeId) ?? null) : null),
    [activeId, tickets],
  )
  const visibleColumns = useMemo(
    () => (focusedColumn ? COLUMNS.filter((c) => c.id === focusedColumn) : COLUMNS),
    [focusedColumn],
  )

  // UI guidelines: J / K move focus between cards in reading order (column by column).
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.ctrlKey || e.metaKey || e.altKey || (e.key !== 'j' && e.key !== 'k')) {
        return
      }

      const target = e.target as HTMLElement | null

      if (target && (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName))) {
        return
      }

      const cards = Array.from(boardRef.current?.querySelectorAll<HTMLElement>('[data-card]') ?? [])

      if (cards.length === 0) {
        return
      }

      const current = cards.indexOf(document.activeElement as HTMLElement)
      const next = current < 0 ? 0 : Math.min(cards.length - 1, Math.max(0, current + (e.key === 'j' ? 1 : -1)))
      e.preventDefault()
      cards[next]?.focus()
    }

    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const onDragStart = useCallback((e: DragStartEvent) => {
    setActiveId(String(e.active.id))
  }, [])

  const onDragCancel = useCallback(() => {
    setActiveId(null)
  }, [])

  const onDragEnd = useCallback(
    (e: DragEndEvent) => {
      setActiveId(null)
      const ticketId = String(e.active.id)
      const target = e.over?.id as Column | undefined
      const ticket = tickets.find((t) => t.id === ticketId)

      if (!ticket || !target) {
        return
      }

      const currentColumn = (
        workflows !== undefined
          ? (workflows.get(ticket.id)?.column ?? ticket.column)
          : (storeColumns.get(ticket.id) ?? ticket.column)
      ) as Column

      if (target !== currentColumn) {
        onMove?.(ticketId, target)
      }
    },
    [tickets, workflows, storeColumns, onMove],
  )

  return (
    <DndContext sensors={sensors} onDragStart={onDragStart} onDragEnd={onDragEnd} onDragCancel={onDragCancel}>
      <div ref={boardRef} className="flex h-full gap-3 overflow-x-auto p-3.5" aria-label="Kanban board" aria-describedby="board-help">
        <p id="board-help" className="sr-only">
          J and K move between cards, Enter opens the ticket terminal, and each card has a Move to menu.
        </p>
        {visibleColumns.map(({ id, label }) => {
          const columnTickets = ticketsByColumn.get(id) ?? EMPTY_TICKETS
          const columnSelectedId = selectedId && columnTickets.some((t) => t.id === selectedId) ? selectedId : null

          return (
            <BoardColumn
              key={id}
              id={id}
              label={label}
              projectId={projectId}
              tickets={columnTickets}
              workflows={workflows}
              agentSummaries={agentSummaries}
              selectedId={columnSelectedId}
              jiraConnected={jiraConnected}
              onLoadFromJira={onLoadFromJira}
              onConnectJira={onConnectJira}
              onSelect={onSelect}
              onOpenTerminal={onOpenTerminal}
              onMove={onMove}
              focusedColumn={focusedColumn}
              onFocusColumn={onFocusColumn}
            />
          )
        })}
      </div>
      {/* The dragged card floats above every column (a portal), so a column's scroll area never clips it. */}
      {createPortal(
        <DragOverlay zIndex={9999} dropAnimation={null}>
          {activeTicket ? (
            <DragOverlayCard
              projectId={projectId}
              ticket={activeTicket}
              workflow={workflows !== undefined ? (workflows.get(activeTicket.id) ?? null) : undefined}
              agentSummary={agentSummaries !== undefined ? (agentSummaries.get(activeTicket.id) ?? null) : undefined}
              selected={activeTicket.id === selectedId}
            />
          ) : null}
        </DragOverlay>,
        document.body,
      )}
    </DndContext>
  )
})

interface BoardColumnProps {
  id: Column
  label: string
  projectId?: string | null
  tickets: readonly TicketCard[]
  workflows?: Map<string, WorkflowCard>
  agentSummaries?: Map<string, AgentSummary>
  selectedId: string | null
  jiraConnected: boolean
  onLoadFromJira?: () => void
  onConnectJira?: () => void
  onSelect?: (ticketId: string) => void
  onOpenTerminal?: (ticketId: string) => void
  onMove?: (ticketId: string, target: Column) => void
  focusedColumn?: Column | null
  onFocusColumn?: (column: Column | null) => void
}

export const BoardColumn = memo(function BoardColumn({
  id,
  label,
  projectId = null,
  tickets,
  workflows,
  agentSummaries,
  selectedId,
  jiraConnected,
  onLoadFromJira,
  onConnectJira,
  onSelect,
  onOpenTerminal,
  onMove,
  focusedColumn,
  onFocusColumn,
}: BoardColumnProps) {
  const { setNodeRef, isOver } = useDroppable({ id })
  const countLabel = `${tickets.length} ${tickets.length === 1 ? 'ticket' : 'tickets'}`
  const firstTicketId = tickets[0]?.id ?? null
  const showLoadFromJira = id === 'backlog' && jiraConnected && !!onLoadFromJira
  const showConnectJira = id === 'backlog' && !jiraConnected && !!onConnectJira
  const accent = COLUMN_ACCENTS[id]
  const AccentIcon = accent.icon

  return (
    <section
      ref={setNodeRef}
      aria-labelledby={`col-${id}`}
      data-column={id}
      className={`flex max-h-full w-[var(--layout-column)] shrink-0 flex-col rounded-[12px] border border-border border-t-[3px] bg-surface transition-[background-color,box-shadow] duration-150 ease-out ${accent.borderClass} ${
        isOver ? 'ring-2 ring-inset ring-primary/60' : ''
      }`}
    >
      <header className="flex shrink-0 items-center gap-2 px-3 pb-2 pt-2.5">
        <AccentIcon aria-hidden="true" className={`size-4 shrink-0 ${accent.iconClass}`} />
        <h2 id={`col-${id}`} className="truncate text-[13.5px] font-semibold text-foreground">
          {label}
        </h2>
        <span
          className="rounded-pill bg-muted px-2 py-0.5 font-mono text-[12px] leading-none text-muted-foreground"
          aria-label={countLabel}
        >
          {tickets.length}
        </span>
        <ColumnOverflowMenu
          column={id}
          label={label}
          firstTicketId={firstTicketId}
          focused={focusedColumn === id}
          onFocusColumn={onFocusColumn}
          onSelectFirst={onSelect}
          onLoadFromJira={id === 'backlog' && jiraConnected ? onLoadFromJira : undefined}
        />
      </header>
      {tickets.length === 0 ? (
        showLoadFromJira ? (
          <div className="flex flex-col items-start gap-2.5 px-3 py-2.5">
            <p className="text-[13px] text-muted-foreground">No tickets</p>
            <Button variant="secondary" onClick={onLoadFromJira} className="px-3 text-[13px]">
              <Download aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Load tickets from a Jira board</span>
            </Button>
          </div>
        ) : showConnectJira ? (
          <div className="flex flex-col items-start gap-2.5 px-3 py-2.5">
            <p className="text-[13px] text-muted-foreground">No tickets</p>
            <p className="text-[12px] text-muted-foreground">Connect Jira to import tickets into your Backlog.</p>
            <Button variant="secondary" onClick={onConnectJira} className="px-3 text-[13px]">
              <Plug aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Connect Jira</span>
            </Button>
          </div>
        ) : (
          <p className="px-3 pb-3 pt-1 text-[13px] text-muted-foreground">No tickets</p>
        )
      ) : (
        <ul className="flex min-h-0 flex-1 flex-col gap-2 overflow-y-auto px-2.5 pb-2.5 pt-0.5">
          {tickets.map((t) => (
            <li key={t.id}>
              <DraggableCard
                projectId={projectId}
                ticket={t}
                workflow={workflows !== undefined ? (workflows.get(t.id) ?? null) : undefined}
                agentSummary={agentSummaries !== undefined ? (agentSummaries.get(t.id) ?? null) : undefined}
                selected={t.id === selectedId}
                onSelect={onSelect}
                onOpenTerminal={onOpenTerminal}
                onMove={onMove}
              />
            </li>
          ))}
        </ul>
      )}
    </section>
  )
})

const ColumnOverflowMenu = memo(function ColumnOverflowMenu({
  column,
  label,
  firstTicketId,
  focused,
  onFocusColumn,
  onSelectFirst,
  onLoadFromJira,
}: {
  column: Column
  label: string
  firstTicketId: string | null
  focused: boolean
  onFocusColumn?: (column: Column | null) => void
  onSelectFirst?: (ticketId: string) => void
  onLoadFromJira?: () => void
}) {
  const [open, setOpen] = useState(false)
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const close = (e: MouseEvent) => {
      if (!containerRef.current?.contains(e.target as Node)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', close)
    return () => window.removeEventListener('mousedown', close)
  }, [open])

  return (
    <div ref={containerRef} className="relative ml-auto">
      <button
        ref={triggerRef}
        type="button"
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={`${label} options`}
        title={`${label} options`}
        onClick={() => setOpen((o) => !o)}
        className="inline-flex size-7 cursor-pointer items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </button>
      {open && (
        <ul
          role="menu"
          aria-label={`${label} menu`}
          className="absolute right-0 z-20 mt-1 w-48 rounded-card border border-border bg-card p-1 text-[13px] shadow-card-drag"
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              setOpen(false)
              triggerRef.current?.focus()
            }
          }}
        >
          {onFocusColumn && (
            <li role="none">
              <button
                type="button"
                role="menuitem"
                autoFocus
                onClick={() => {
                  setOpen(false)
                  onFocusColumn(focused ? null : column)
                }}
                className="w-full cursor-pointer rounded-input px-2.5 py-1.5 text-left text-foreground hover:bg-muted focus-visible:bg-muted"
              >
                {focused ? 'Show all columns' : `Only show ${label}`}
              </button>
            </li>
          )}
          {firstTicketId && onSelectFirst && (
            <li role="none">
              <button
                type="button"
                role="menuitem"
                autoFocus={!onFocusColumn}
                onClick={() => {
                  setOpen(false)
                  onSelectFirst(firstTicketId)
                }}
                className="w-full cursor-pointer rounded-input px-2.5 py-1.5 text-left text-foreground hover:bg-muted focus-visible:bg-muted"
              >
                Select first ticket
              </button>
            </li>
          )}
          {onLoadFromJira && (
            <li role="none">
              <button
                type="button"
                role="menuitem"
                onClick={() => {
                  setOpen(false)
                  onLoadFromJira()
                }}
                className="w-full cursor-pointer rounded-input px-2.5 py-1.5 text-left text-foreground hover:bg-muted focus-visible:bg-muted"
              >
                Load from Jira…
              </button>
            </li>
          )}
          {!onFocusColumn && !firstTicketId && !onLoadFromJira && (
            <li role="none" className="px-2.5 py-1.5 text-[12px] text-muted-foreground">
              No column actions
            </li>
          )}
        </ul>
      )}
    </div>
  )
})
