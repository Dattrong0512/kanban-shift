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
import { useT } from '../../lib/useLanguage'
import { Button } from '../../shared/ui/Button'
import type { AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { COLUMNS, normalizeColumn, type Column, type WorkflowCard } from '../workflow/workflowApi'
import './board.css'
import { DraggableCard, DragOverlayCard, TicketCardView } from './BoardCard'
import { localizedColumnLabel, relativeTime } from './cardMeta'
import { useDragToPan } from './useDragToPan'
import { useTicketColumnMap } from './useWorkflowCards'

export { DraggableCard, relativeTime, TicketCardView }

const SENSOR_OPTIONS = { activationConstraint: { distance: 6 } } as const
const EMPTY_TICKETS: readonly TicketCard[] = []

interface ColumnAccent {
  iconClass: string
  icon: LucideIcon
}

/** Workflow colors are shared with active ticket progress. */
const COLUMN_ACCENTS: Record<Column, ColumnAccent> = {
  backlog: { iconClass: 'text-muted-foreground', icon: Layers },
  explain: { iconClass: 'text-column-explain', icon: Search },
  plan: { iconClass: 'text-column-plan', icon: FileText },
  implement: { iconClass: 'text-column-implement', icon: Code },
  testing: { iconClass: 'text-warning', icon: FlaskConical },
  codeReview: { iconClass: 'text-running', icon: MessageSquare },
  done: { iconClass: 'text-success', icon: SquareCheck },
}

interface Props {
  projectId?: string | null
  tickets?: readonly TicketCard[]
  workflows?: Map<string, WorkflowCard>
  agentSummaries?: Map<string, AgentSummary>
  selectedId?: string | null
  /** Unfiltered ticket count for the repository; distinguishes filtered-empty and empty-Backlog states. */
  totalTicketCount?: number
  /** True when a non-default board filter is active. */
  isFiltered?: boolean
  onResetFilters?: () => void
  onSelect?: (ticketId: string, open?: boolean) => void
  /** Enter on a focused card: open or focus the ticket terminal (or select the ticket). */
  onOpenTerminal?: (ticketId: string) => void
  /** Opens lightweight quick view for a ticket from the card button or keyboard shortcut (Q). */
  onQuickView?: (ticketId: string) => void
  /** Drag-and-drop or "Move to…": the server decides; Backlog cards open the start form instead. */
  onMove?: (ticketId: string, target: Column) => void
  /** When true and the repo is empty, show a quick action to load tickets from Jira. */
  jiraConnected?: boolean
  /** Invoked when the user clicks the empty-Backlog Jira CTA while Jira is connected. */
  onLoadFromJira?: () => void
  /** Invoked when the user clicks the empty-Backlog Connect Jira CTA while Jira is disconnected. */
  onConnectJira?: () => void
}

/** Kanban board (UI guidelines): drag cards between columns, or use "Move to…" / J, K, Q, Enter from the keyboard. */
export const Board = memo(function Board({
  projectId = null,
  tickets = EMPTY_TICKETS,
  workflows,
  agentSummaries,
  selectedId = null,
  totalTicketCount,
  isFiltered = false,
  onResetFilters,
  onSelect,
  onOpenTerminal,
  onQuickView,
  onMove,
  jiraConnected = false,
  onLoadFromJira,
  onConnectJira,
}: Props) {
  const t = useT()
  const sensors = useSensors(useSensor(PointerSensor, SENSOR_OPTIONS))
  const boardRef = useRef<HTMLDivElement>(null)
  const onPan = useDragToPan()
  const [activeId, setActiveId] = useState<string | null>(null)
  const storeColumns = useTicketColumnMap(workflows === undefined ? projectId : null)

  // Group unique tickets into columns in a single O(N) pass so reconnect races never duplicate cards.
  const { ticketsByColumn, uniqueTickets } = useMemo(() => {
    const grouped = new Map<Column, TicketCard[]>()
    const seen = new Set<string>()
    const unique: TicketCard[] = []

    for (const col of COLUMNS) {
      grouped.set(col.id, [])
    }

    for (const ticket of tickets) {
      if (seen.has(ticket.id)) {
        continue
      }

      seen.add(ticket.id)
      unique.push(ticket)

      const col = normalizeColumn(
        workflows !== undefined
          ? (workflows.get(ticket.id)?.column ?? ticket.column)
          : (storeColumns.get(ticket.id) ?? ticket.column),
      )
      const bucket = grouped.get(col)

      if (bucket) {
        bucket.push(ticket)
      }
    }

    return { ticketsByColumn: grouped, uniqueTickets: unique }
  }, [tickets, workflows, storeColumns])

  const effectiveTotalCount = totalTicketCount ?? uniqueTickets.length
  const repoTrulyEmpty = !isFiltered && effectiveTotalCount === 0
  const filteredEmpty = isFiltered && effectiveTotalCount > 0 && uniqueTickets.length === 0
  const boardDensity = uniqueTickets.length <= 5 ? 'sparse' : 'dense'

  const activeTicket = useMemo(
    () => (activeId ? (uniqueTickets.find((item) => item.id === activeId) ?? null) : null),
    [activeId, uniqueTickets],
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
      const ticket = uniqueTickets.find((item) => item.id === ticketId)

      if (!ticket || !target) {
        return
      }

      const currentColumn = normalizeColumn(
        workflows !== undefined
          ? (workflows.get(ticket.id)?.column ?? ticket.column)
          : (storeColumns.get(ticket.id) ?? ticket.column),
      )

      if (target !== currentColumn) {
        onMove?.(ticketId, target)
      }
    },
    [uniqueTickets, workflows, storeColumns, onMove],
  )

  const filteredSummary =
    effectiveTotalCount === 1
      ? t('board.filters.emptySummaryOne', { count: effectiveTotalCount })
      : t('board.filters.emptySummaryMany', { count: effectiveTotalCount })

  return (
    <DndContext sensors={sensors} onDragStart={onDragStart} onDragEnd={onDragEnd} onDragCancel={onDragCancel}>
      <div className={boardDensity === 'sparse' ? 'flex flex-col' : 'flex h-full min-h-0 flex-col'}>
        {filteredEmpty && (
          <div role="status" className="ks-board-filtered-banner">
            <div className="flex min-w-0 flex-col gap-0.5">
              <p className="text-ui font-medium text-foreground">{t('board.filters.emptyTitle')}</p>
              <p className="text-meta text-muted-foreground">{filteredSummary}</p>
            </div>
            {onResetFilters && (
              <Button variant="secondary" onClick={onResetFilters} className="h-8 px-3 text-ui">
                {t('board.action.clearFilter')}
              </Button>
            )}
          </div>
        )}
        <div
          ref={boardRef}
          onPointerDown={onPan}
          data-board-density={boardDensity}
          className="ks-board-scroll cursor-grab"
          aria-label={t('board.regionAria')}
          aria-describedby="board-help"
        >
          <p id="board-help" className="sr-only">
            {t('board.helpText')}
          </p>
          {COLUMNS.map(({ id }) => {
            const label = localizedColumnLabel(id, t)
            const columnTickets = ticketsByColumn.get(id) ?? EMPTY_TICKETS
            const columnSelectedId = selectedId && columnTickets.some((item) => item.id === selectedId) ? selectedId : null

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
                repoTrulyEmpty={repoTrulyEmpty}
                jiraConnected={jiraConnected}
                onLoadFromJira={onLoadFromJira}
                onConnectJira={onConnectJira}
                onSelect={onSelect}
                onOpenTerminal={onOpenTerminal}
                onQuickView={onQuickView}
                onMove={onMove}
              />
            )
          })}
        </div>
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
  repoTrulyEmpty: boolean
  jiraConnected: boolean
  onLoadFromJira?: () => void
  onConnectJira?: () => void
  onSelect?: (ticketId: string, open?: boolean) => void
  onOpenTerminal?: (ticketId: string) => void
  onQuickView?: (ticketId: string) => void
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
  repoTrulyEmpty,
  jiraConnected,
  onLoadFromJira,
  onConnectJira,
  onSelect,
  onOpenTerminal,
  onQuickView,
  onMove,
}: BoardColumnProps) {
  const t = useT()
  const { setNodeRef, isOver } = useDroppable({ id })
  const countLabel =
    tickets.length === 1
      ? t('board.count.one', { count: tickets.length })
      : t('board.count.many', { count: tickets.length })
  const showEmptyRepoActions = id === 'backlog' && repoTrulyEmpty
  const showLoadFromJira = showEmptyRepoActions && jiraConnected && !!onLoadFromJira
  const showConnectJira = showEmptyRepoActions && !jiraConnected && !!onConnectJira
  const accent = COLUMN_ACCENTS[id]
  const AccentIcon = accent.icon
  const density = tickets.length >= 5 ? 'dense' : 'sparse'

  return (
    <section
      ref={setNodeRef}
      aria-labelledby={`col-${id}`}
      data-column={id}
      data-density={density}
      className={`ks-board-lane rounded-card bg-surface/70 ${isOver ? 'ring-2 ring-inset ring-primary/60' : ''}`}
    >
      <header className="ks-board-lane-header">
        <AccentIcon aria-hidden="true" className={`size-3.5 shrink-0 ${accent.iconClass}`} />
        <h2 id={`col-${id}`} className="truncate text-ui font-semibold text-foreground">
          {label}
        </h2>
        <span
          className="ks-board-lane-count text-meta font-medium text-muted-foreground"
          aria-label={countLabel}
        >
          {tickets.length}
        </span>
      </header>
      {tickets.length === 0 ? (
        showLoadFromJira || showConnectJira ? (
          <div className="flex flex-col items-start gap-2.5 px-2.5 py-3">
            <p className="text-ui text-muted-foreground">{t('board.empty.noTickets')}</p>
            {showConnectJira && (
              <p className="text-meta text-muted-foreground">{t('board.empty.connectJiraHint')}</p>
            )}
            <div className="flex w-full flex-col items-stretch gap-2">
              {showLoadFromJira && (
                <Button variant="secondary" onClick={onLoadFromJira} className="h-auto min-h-8 justify-start px-2.5 py-1.5 text-left text-meta leading-tight">
                  <Download aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{t('board.action.loadFromJiraBoard')}</span>
                </Button>
              )}
              {showConnectJira && (
                <Button variant="secondary" onClick={onConnectJira} className="h-auto min-h-8 justify-start px-2.5 py-1.5 text-left text-meta leading-tight">
                  <Plug aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{t('board.action.connectJira')}</span>
                </Button>
              )}
            </div>
          </div>
        ) : (
          <p className="px-2.5 py-3 text-ui text-muted-foreground">{t('board.empty.noTickets')}</p>
        )
      ) : (
        <ul className="ks-board-lane-list">
          {tickets.map((item) => (
            <li key={item.id}>
              <DraggableCard
                projectId={projectId}
                ticket={item}
                workflow={workflows !== undefined ? (workflows.get(item.id) ?? null) : undefined}
                agentSummary={agentSummaries !== undefined ? (agentSummaries.get(item.id) ?? null) : undefined}
                selected={item.id === selectedId}
                onSelect={onSelect}
                onOpenTerminal={onOpenTerminal}
                onQuickView={onQuickView}
                onMove={onMove}
              />
            </li>
          ))}
        </ul>
      )}
    </section>
  )
})
