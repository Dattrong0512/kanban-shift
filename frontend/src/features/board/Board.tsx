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
  CircleCheck,
  Code,
  Download,
  FileText,
  FlaskConical,
  Layers,
  MessageSquare,
  Plug,
  Search,
  SquareCheck,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import type { AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { COLUMNS, type Column, type WorkflowCard } from '../workflow/workflowApi'
import { DraggableCard, DragOverlayCard, TicketCardView } from './BoardCard'
import { relativeTime } from './cardMeta'
import { useDragToPan } from './useDragToPan'
import { useTicketColumnMap } from './useWorkflowCards'

export { DraggableCard, relativeTime, TicketCardView }

const SENSOR_OPTIONS = { activationConstraint: { distance: 6 } } as const
const EMPTY_TICKETS: readonly TicketCard[] = []

interface ColumnAccent {
  headerClass: string
  iconClass: string
  icon: LucideIcon
}

/** Each step has its own tint. The two review steps share amber, and the verified steps share green. */
const COLUMN_ACCENTS: Record<Column, ColumnAccent> = {
  backlog: { headerClass: 'bg-muted/60', iconClass: 'text-muted-foreground', icon: Layers },
  explain: { headerClass: 'bg-tint-blue', iconClass: 'text-column-explain', icon: Search },
  plan: { headerClass: 'bg-tint-violet', iconClass: 'text-column-plan', icon: FileText },
  planReview: { headerClass: 'bg-tint-amber', iconClass: 'text-warning', icon: CircleCheck },
  implement: { headerClass: 'bg-tint-teal', iconClass: 'text-running', icon: Code },
  testing: { headerClass: 'bg-tint-green', iconClass: 'text-success', icon: FlaskConical },
  codeReview: { headerClass: 'bg-tint-amber', iconClass: 'text-warning', icon: MessageSquare },
  done: { headerClass: 'bg-tint-green', iconClass: 'text-success', icon: SquareCheck },
}

interface Props {
  projectId?: string | null
  tickets?: readonly TicketCard[]
  workflows?: Map<string, WorkflowCard>
  agentSummaries?: Map<string, AgentSummary>
  selectedId?: string | null
  onSelect?: (ticketId: string, open?: boolean) => void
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
  /** Optional column-level filter. */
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
}: Props) {
  const sensors = useSensors(useSensor(PointerSensor, SENSOR_OPTIONS))
  const boardRef = useRef<HTMLDivElement>(null)
  const onPan = useDragToPan()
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
      <div
        ref={boardRef}
        onPointerDown={onPan}
        className="flex h-full cursor-grab gap-3 overflow-x-auto p-3.5"
        aria-label="Kanban board"
        aria-describedby="board-help"
      >
        <p id="board-help" className="sr-only">
          J and K move between cards, Enter opens the ticket terminal, and each card has a Move to menu.
        </p>
        {COLUMNS.map(({ id, label }) => {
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
  onSelect?: (ticketId: string, open?: boolean) => void
  onOpenTerminal?: (ticketId: string) => void
  onMove?: (ticketId: string, target: Column) => void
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
}: BoardColumnProps) {
  const { setNodeRef, isOver } = useDroppable({ id })
  const countLabel = `${tickets.length} ${tickets.length === 1 ? 'ticket' : 'tickets'}`
  const showLoadFromJira = id === 'backlog' && jiraConnected && !!onLoadFromJira
  const showConnectJira = id === 'backlog' && !jiraConnected && !!onConnectJira
  const accent = COLUMN_ACCENTS[id]
  const AccentIcon = accent.icon

  return (
    <section
      ref={setNodeRef}
      aria-labelledby={`col-${id}`}
      data-column={id}
      className={`flex max-h-full w-[var(--layout-column)] shrink-0 flex-col rounded-[12px] border border-border bg-surface/60 transition-[background-color,box-shadow] duration-150 ease-out ${
        isOver ? 'ring-2 ring-inset ring-primary/60' : ''
      }`}
    >
      <header className={`flex h-11 shrink-0 items-center gap-2 rounded-t-[11px] px-3 ${accent.headerClass}`}>
        <AccentIcon aria-hidden="true" className={`size-4 shrink-0 ${accent.iconClass}`} />
        <h2 id={`col-${id}`} className="truncate text-ui font-semibold text-foreground">
          {label}
        </h2>
        <span
          className="ml-auto rounded-control bg-card/70 px-2 py-1 font-mono text-code leading-none text-foreground"
          aria-label={countLabel}
        >
          {tickets.length}
        </span>
      </header>
      {tickets.length === 0 ? (
        showLoadFromJira ? (
          <div className="flex flex-col items-start gap-2.5 px-3 py-2.5">
            <p className="text-ui text-muted-foreground">No tickets</p>
            <Button variant="secondary" onClick={onLoadFromJira} className="px-3 text-ui">
              <Download aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Load tickets from a Jira board</span>
            </Button>
          </div>
        ) : showConnectJira ? (
          <div className="flex flex-col items-start gap-2.5 px-3 py-2.5">
            <p className="text-ui text-muted-foreground">No tickets</p>
            <p className="text-meta text-muted-foreground">Connect Jira to import tickets into your Backlog.</p>
            <Button variant="secondary" onClick={onConnectJira} className="px-3 text-ui">
              <Plug aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Connect Jira</span>
            </Button>
          </div>
        ) : (
          <p className="px-3 py-3 text-ui text-muted-foreground">No tickets</p>
        )
      ) : (
        <ul className="flex min-h-0 flex-1 flex-col gap-2 overflow-y-auto p-2">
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
