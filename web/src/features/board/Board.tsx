import { memo, useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import {
  DndContext,
  DragOverlay,
  PointerSensor,
  useDraggable,
  useDroppable,
  useSensor,
  useSensors,
  type DragEndEvent,
  type DragStartEvent,
} from '@dnd-kit/core'
import { createPortal } from 'react-dom'
import {
  AlertTriangle,
  Bookmark,
  BookOpen,
  Bug,
  CheckCircle2,
  CheckSquare,
  Circle,
  Download,
  Loader2,
  MoreHorizontal,
  PauseCircle,
  Plug,
  Search,
  Terminal,
  Ticket,
  Zap,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { Chip } from '../../components/Chip'
import { formatAgentFooter, type AgentSummary } from '../../lib/agents'
import type { TicketCard } from '../../lib/jira'
import { COLUMNS, columnLabel, moveTargets, type Column, type Substate, type WorkflowCard } from '../../lib/workflow'
import {
  buildCardAriaLabel,
  buildCardTooltip,
  priorityIcon,
  relativeTime,
  resolveDeliveryChip,
  resolveProvider,
  resolveReason,
  resolveStatusChip,
  type ProviderMeta,
} from './cardMeta'

export { relativeTime }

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
  tickets?: TicketCard[]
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

function TypeGlyph({ type }: { type: string | null }) {
  const t = (type ?? '').toLowerCase()
  const label = type ?? 'Ticket'
  const cls = 'size-3.5 shrink-0'

  if (t.includes('bug')) {
    return <Bug aria-label={label} className={cls} />
  }

  if (t.includes('story')) {
    return <BookOpen aria-label={label} className={cls} />
  }

  if (t.includes('epic')) {
    return <Zap aria-label={label} className={cls} />
  }

  if (t.includes('task')) {
    return <CheckSquare aria-label={label} className={cls} />
  }

  return <Ticket aria-label={label} className={cls} />
}

function ProviderGlyph({ meta }: { meta: ProviderMeta }) {
  const Icon = meta.icon
  return (
    <span
      role="img"
      aria-label={`Agent ${meta.label}`}
      title={`Agent: ${meta.label}`}
      className="ml-auto inline-flex shrink-0 items-center text-muted-foreground"
    >
      <Icon aria-hidden="true" className="size-3.5" />
    </span>
  )
}

/** Kanban board (UI guidelines): drag cards between columns, or use "Move to…" / J, K, Enter from the keyboard. */
export const Board = memo(function Board({
  tickets = [],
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
  const sensors = useSensors(useSensor(PointerSensor, { activationConstraint: { distance: 6 } }))
  const boardRef = useRef<HTMLDivElement>(null)
  const [activeId, setActiveId] = useState<string | null>(null)
  const columnOf = (t: TicketCard): Column => (workflows?.get(t.id)?.column ?? t.column) as Column
  const ordered = COLUMNS.flatMap((c) => tickets.filter((t) => columnOf(t) === c.id))
  const activeTicket = activeId ? (tickets.find((t) => t.id === activeId) ?? null) : null
  const visibleColumns = focusedColumn ? COLUMNS.filter((c) => c.id === focusedColumn) : COLUMNS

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

  const onDragStart = (e: DragStartEvent) => {
    setActiveId(String(e.active.id))
  }

  const onDragEnd = (e: DragEndEvent) => {
    setActiveId(null)
    const ticketId = String(e.active.id)
    const target = e.over?.id as Column | undefined
    const ticket = tickets.find((t) => t.id === ticketId)

    if (ticket && target && target !== columnOf(ticket)) {
      onMove?.(ticketId, target)
    }
  }

  return (
    <DndContext sensors={sensors} onDragStart={onDragStart} onDragEnd={onDragEnd} onDragCancel={() => setActiveId(null)}>
      <div ref={boardRef} className="flex h-full gap-3 overflow-x-auto p-3.5" aria-label="Kanban board" aria-describedby="board-help">
        <p id="board-help" className="sr-only">
          J and K move between cards, Enter opens the ticket terminal, and each card has a Move to menu.
        </p>
        {visibleColumns.map(({ id, label }) => {
          const columnTickets = ordered.filter((t) => columnOf(t) === id)
          return (
            <BoardColumn
              key={id}
              id={id}
              label={label}
              firstTicketId={columnTickets[0]?.id ?? null}
              jiraConnected={jiraConnected}
              onLoadFromJira={onLoadFromJira}
              onConnectJira={onConnectJira}
              onSelectFirst={onSelect}
              focusedColumn={focusedColumn}
              onFocusColumn={onFocusColumn}
            >
              {columnTickets.map((t) => (
                <li key={t.id}>
                  <DraggableCard
                    ticket={t}
                    workflow={workflows?.get(t.id) ?? null}
                    agentSummary={agentSummaries?.get(t.id) ?? null}
                    selected={t.id === selectedId}
                    onSelect={onSelect}
                    onOpenTerminal={onOpenTerminal}
                    onMove={onMove}
                  />
                </li>
              ))}
            </BoardColumn>
          )
        })}
      </div>
      {/* The dragged card floats above every column (a portal), so a column's scroll area never clips it. */}
      {createPortal(
        <DragOverlay zIndex={9999} dropAnimation={null}>
          {activeTicket ? (
            <div className="pointer-events-none">
              <TicketCardView
                ticket={activeTicket}
                workflow={workflows?.get(activeTicket.id) ?? null}
                agentSummary={agentSummaries?.get(activeTicket.id) ?? null}
                selected={activeTicket.id === selectedId}
                dragging
              />
            </div>
          ) : null}
        </DragOverlay>,
        document.body,
      )}
    </DndContext>
  )
})

function BoardColumn({
  id,
  label,
  firstTicketId,
  jiraConnected,
  onLoadFromJira,
  onConnectJira,
  onSelectFirst,
  focusedColumn,
  onFocusColumn,
  children,
}: {
  id: Column
  label: string
  firstTicketId: string | null
  jiraConnected: boolean
  onLoadFromJira?: () => void
  onConnectJira?: () => void
  onSelectFirst?: (ticketId: string) => void
  focusedColumn?: Column | null
  onFocusColumn?: (column: Column | null) => void
  children: React.ReactNode[]
}) {
  const { setNodeRef, isOver } = useDroppable({ id })
  const countLabel = `${children.length} ${children.length === 1 ? 'ticket' : 'tickets'}`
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
          {children.length}
        </span>
        <ColumnOverflowMenu
          column={id}
          label={label}
          firstTicketId={firstTicketId}
          focused={focusedColumn === id}
          onFocusColumn={onFocusColumn}
          onSelectFirst={onSelectFirst}
          onLoadFromJira={id === 'backlog' && jiraConnected ? onLoadFromJira : undefined}
        />
      </header>
      {children.length === 0 ? (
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
        <ul className="flex min-h-0 flex-1 flex-col gap-2 overflow-y-auto px-2.5 pb-2.5 pt-0.5">{children}</ul>
      )}
    </section>
  )
}

function ColumnOverflowMenu({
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
}

interface CardProps {
  ticket: TicketCard
  workflow: WorkflowCard | null
  agentSummary?: AgentSummary | null
  selected: boolean
  onSelect?: (id: string) => void
  onOpenTerminal?: (id: string) => void
  onMove?: (id: string, target: Column) => void
}

function DraggableCard(props: CardProps) {
  const { ticket } = props
  const { attributes, listeners, setNodeRef, isDragging } = useDraggable({
    id: ticket.id,
  })
  // The card stays in place (dimmed) while DragOverlay shows the moving copy.
  return (
    <div ref={setNodeRef} className={isDragging ? 'opacity-40' : undefined}>
      <TicketCardView {...props} dragProps={{ ...attributes, ...listeners }} />
    </div>
  )
}

export function TicketCardView({
  ticket,
  workflow,
  agentSummary = null,
  selected,
  dragging = false,
  onSelect,
  onOpenTerminal,
  onMove,
  dragProps,
}: CardProps & { dragging?: boolean; dragProps?: Record<string, unknown> }) {
  const column = (workflow?.column ?? ticket.column) as Column
  const substate = (workflow?.substate ?? ticket.substate ?? 'idle') as Substate
  const priority = priorityIcon(ticket.priority)
  const reasonLabel = resolveReason(workflow?.reason)
  const statusChip = resolveStatusChip(column, substate, !!workflow?.waiting, reasonLabel)
  const deliveryChip = resolveDeliveryChip(column, workflow?.delivery)
  const providerMeta = resolveProvider(workflow?.codeProvider)

  const agentRunning = agentSummary?.status === 'running'
  const agentNeedsUser = Boolean(agentSummary?.needsUser || agentSummary?.status === 'needs_user')
  const agentNeedsLabel = agentSummary?.needsUserReason || 'Needs you'
  const isTerminalPaused = Boolean(agentSummary?.isTerminalPaused || agentSummary?.status === 'paused_terminal')
  const agentLine = agentSummary?.lastLine ?? null
  const agentFooterLabel = agentSummary ? formatAgentFooter(agentSummary, workflow) : null
  const contextPercent =
    agentSummary?.contextPercent !== null && agentSummary?.contextPercent !== undefined
      ? Math.max(0, Math.min(100, Math.round(agentSummary.contextPercent)))
      : null
  const hasAgentFooter = agentFooterLabel !== null || contextPercent !== null
  const showWorkflowStatusChip =
    statusChip !== null &&
    !agentNeedsUser &&
    !isTerminalPaused &&
    !(agentSummary !== null && statusChip.label === 'Running' && agentRunning)
  const showChipRow = agentNeedsUser || isTerminalPaused || showWorkflowStatusChip || deliveryChip !== null || (!hasAgentFooter && providerMeta !== null)
  const ariaLabel = buildCardAriaLabel(ticket, workflow, column, substate, reasonLabel, agentSummary)
  const tooltip = buildCardTooltip(ticket, workflow, column, substate, reasonLabel, undefined, agentSummary)

  const onKeyDown = (e: ReactKeyboardEvent) => {
    if (e.key === 'Enter') {
      if (onOpenTerminal) {
        e.preventDefault()
        onOpenTerminal(ticket.id)
      } else if (onSelect) {
        e.preventDefault()
        onSelect(ticket.id)
      }
    }
  }

  const shadowClass = agentNeedsUser
    ? dragging
      ? 'card-needs-user-drag'
      : 'card-needs-user'
    : dragging
      ? 'shadow-card-drag'
      : 'shadow-card'

  return (
    <div
      data-needs-user={agentNeedsUser ? 'true' : undefined}
      className={`relative rounded-card bg-card text-left transition-[border-color,box-shadow] duration-150 ease-out ${shadowClass} ${
        selected ? 'border-[1.5px] border-primary' : 'border border-border hover:border-primary/60'
      }`}
    >
      <button
        type="button"
        data-card={ticket.id}
        {...dragProps}
        // dnd-kit's attributes give the button role="button"/aria-roledescription; keep ours readable.
        aria-roledescription="draggable ticket"
        onClick={() => onSelect?.(ticket.id)}
        onKeyDown={onKeyDown}
        aria-pressed={selected}
        aria-label={ariaLabel}
        title={tooltip}
        className="flex w-full cursor-grab flex-col gap-2 rounded-card p-3 text-left active:cursor-grabbing"
      >
        <span className="flex w-full items-center gap-1.5 pr-7 text-muted-foreground">
          <span className="font-mono text-[12.5px] leading-none">{ticket.issueKey}</span>
          <TypeGlyph type={ticket.type} />
          {priority && <priority.icon aria-label={`Priority ${ticket.priority}`} className={`size-3.5 shrink-0 ${priority.tone}`} />}
          {agentRunning && (
            <span className="ml-auto inline-flex shrink-0 items-center text-running" title="Agent running">
              <Loader2 aria-label="Agent running" className="size-3.5 animate-spin motion-reduce:animate-none" />
            </span>
          )}
        </span>
        <span className="line-clamp-2 text-[14px] font-medium leading-snug text-foreground">{ticket.title}</span>
        {showChipRow && (
          <span className="flex w-full min-w-0 flex-wrap items-center gap-1.5">
            {agentNeedsUser && (
              <Chip tone="warning" icon={AlertTriangle} className="min-w-0 max-w-full [&_span]:truncate">
                {agentNeedsLabel}
              </Chip>
            )}
            {isTerminalPaused && (
              <Chip tone="warning" icon={PauseCircle} className="min-w-0 max-w-full [&_span]:truncate">
                Terminal open · workflow paused
              </Chip>
            )}
            {showWorkflowStatusChip && statusChip && (
              <Chip tone={statusChip.tone} icon={statusChip.icon} spin={statusChip.spin} className="min-w-0 max-w-full [&_span]:truncate">
                {statusChip.label}
              </Chip>
            )}
            {deliveryChip && (
              <Chip tone={deliveryChip.tone} icon={deliveryChip.icon} className="shrink-0">
                {deliveryChip.label}
              </Chip>
            )}
            {!hasAgentFooter && providerMeta && <ProviderGlyph meta={providerMeta} />}
          </span>
        )}
        {agentLine && (
          <span
            data-agent-line
            title={agentLine}
            className={`block w-full rounded-[8px] px-[9px] py-[7px] font-mono text-[12px] leading-[1.45] ${
              agentNeedsUser ? 'agent-live-ask' : 'bg-muted text-muted-foreground'
            }`}
          >
            <span className="line-clamp-2 [overflow-wrap:anywhere]">{agentLine}</span>
          </span>
        )}
        {hasAgentFooter && (
          <span className="flex w-full min-w-0 flex-col gap-1.5">
            <span className="flex w-full min-w-0 items-center gap-2 text-[12px] text-muted-foreground">
              {agentFooterLabel && <span className="truncate">{agentFooterLabel}</span>}
              {contextPercent !== null && (
                <span className="ml-auto shrink-0 font-mono" aria-label={`Context ${contextPercent}%`}>
                  {contextPercent}%
                </span>
              )}
            </span>
            {contextPercent !== null && (
              <span className="block h-[3px] w-full overflow-hidden rounded-pill bg-muted" aria-hidden="true">
                <span
                  data-context-bar
                  data-hot={contextPercent > 70 ? 'true' : 'false'}
                  ref={(el) => {
                    if (el) {
                      el.style.width = `${contextPercent}%`
                    }
                  }}
                  className={`block h-full rounded-pill ${contextPercent > 70 ? 'bg-warning' : 'bg-running'}`}
                />
              </span>
            )}
          </span>
        )}
      </button>
      {onMove && <MoveMenu ticket={ticket} column={column} substate={substate} onMove={onMove} />}
    </div>
  )
}

/** WCAG 2.5.7: every drag has a click/keyboard alternative. */
function MoveMenu({ ticket, column, substate, onMove }: { ticket: TicketCard; column: Column; substate: Substate; onMove: (id: string, c: Column) => void }) {
  const [open, setOpen] = useState(false)
  const ref = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const targets: Column[] = column === 'backlog' ? ['explain'] : moveTargets(column, substate)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const close = (e: MouseEvent) => {
      if (!ref.current?.contains(e.target as Node)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', close)
    return () => window.removeEventListener('mousedown', close)
  }, [open])

  if (targets.length === 0) {
    return null
  }

  return (
    <div ref={ref} className="absolute right-2 top-2">
      <button
        ref={triggerRef}
        type="button"
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={`Move ${ticket.issueKey} to…`}
        title="Move to…"
        onClick={() => setOpen((o) => !o)}
        className="inline-flex size-6 items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </button>
      {open && (
        <ul
          role="menu"
          aria-label={`Move ${ticket.issueKey} to`}
          className="absolute right-0 z-20 mt-1 w-44 rounded-card border border-border bg-card p-1 text-[13px] shadow-card-drag"
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              setOpen(false)
              triggerRef.current?.focus()
            }
          }}
        >
          {targets.map((c) => (
            <li key={c} role="none">
              <button
                type="button"
                role="menuitem"
                autoFocus={c === targets[0]}
                onClick={() => {
                  setOpen(false)
                  onMove(ticket.id, c)
                }}
                className="w-full rounded-input px-2.5 py-1.5 text-left text-foreground hover:bg-muted focus-visible:bg-muted"
              >
                {column === 'backlog' ? 'Start…' : c === 'testing' && column !== 'implement' ? 'Testing (run tests)' : columnLabel(c)}
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
