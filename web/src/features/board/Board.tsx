import { memo, useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import { DndContext, PointerSensor, useDraggable, useDroppable, useSensor, useSensors, type DragEndEvent } from '@dnd-kit/core'
import {
  AlertTriangle,
  BookOpen,
  Bug,
  CheckSquare,
  ChevronDown,
  ChevronsDown,
  ChevronsUp,
  ChevronUp,
  Equal,
  FlaskConical,
  GitBranch,
  Hourglass,
  Inbox,
  ListChecks,
  MoreHorizontal,
  ShieldCheck,
  ShieldOff,
  ShieldX,
  Ticket,
  Zap,
  type LucideIcon,
} from 'lucide-react'
import type { TicketCard } from '../../lib/jira'
import { COLUMNS, columnLabel, moveTargets, type Column, type Substate, type WorkflowCard } from '../../lib/workflow'
import { DeliveryChip } from '../workflow/DeliveryChip'
import { WorkflowBadge } from '../workflow/WorkflowBadge'

interface Props {
  tickets?: TicketCard[]
  workflows?: Map<string, WorkflowCard>
  selectedId?: string | null
  onSelect?: (ticketId: string) => void
  /** Enter on a focused card (§17.4): open the ticket's chat. */
  onOpenChat?: (ticketId: string) => void
  /** Drag-and-drop or "Move to…": the server decides; Backlog cards open the start form instead. */
  onMove?: (ticketId: string, target: Column) => void
}

const PROVIDER: Record<string, string> = { claudeCode: 'Claude', codex: 'Codex' }

const REASON: Record<string, string> = {
  confirmAc: 'Confirm AC',
  manualChanges: 'Manual changes',
  invalidStructuredOutput: 'Invalid agent output',
  retryBudgetExhausted: 'Retry limit reached',
  stepFailed: 'Step failed',
  providerUnavailable: 'Agent unavailable',
  rateLimited: 'Usage limit',
  providerPolicy: 'Provider refused',
  ticketBusy: 'Session busy',
  noVerificationCommands: 'No test commands',
  verificationError: 'Tests could not run',
  verificationStale: 'Tests stale',
  testsFailed: 'Tests failed',
  testEvidenceStale: 'Tests out of date',
  reviewInvalid: 'Review invalid',
  reviewQuestion: 'Question for you',
  ticketChanged: 'Requirement changed',
  cancelled: 'Stopped',
  appRestarted: 'App restarted',
}

function TypeGlyph({ type }: { type: string | null }) {
  const t = (type ?? '').toLowerCase()
  const label = type ?? 'Ticket'
  const cls = 'size-3.5 shrink-0'
  if (t.includes('bug')) return <Bug aria-label={label} className={cls} />
  if (t.includes('story')) return <BookOpen aria-label={label} className={cls} />
  if (t.includes('epic')) return <Zap aria-label={label} className={cls} />
  if (t.includes('task')) return <CheckSquare aria-label={label} className={cls} />
  return <Ticket aria-label={label} className={cls} />
}

function priorityIcon(priority: string | null): { icon: LucideIcon; tone: string } | null {
  switch ((priority ?? '').toLowerCase()) {
    case 'highest':
    case 'blocker':
    case 'critical':
      return { icon: ChevronsUp, tone: 'text-danger' }
    case 'high':
    case 'major':
      return { icon: ChevronUp, tone: 'text-warning' }
    case 'medium':
      return { icon: Equal, tone: 'text-muted-foreground' }
    case 'low':
    case 'minor':
      return { icon: ChevronDown, tone: 'text-muted-foreground' }
    case 'lowest':
    case 'trivial':
      return { icon: ChevronsDown, tone: 'text-muted-foreground' }
    default:
      return null
  }
}

export function relativeTime(at: number, now = Date.now()): string {
  const s = Math.max(0, Math.round((now - at) / 1000))
  if (s < 60) return 'just now'
  const m = Math.round(s / 60)
  if (m < 60) return `${m}m ago`
  const h = Math.round(m / 60)
  if (h < 48) return `${h}h ago`
  return `${Math.round(h / 24)}d ago`
}

/** Kanban board (§17.3/§17.4): drag cards between columns, or use "Move to…" / J, K, Enter from the keyboard. */
export const Board = memo(function Board({ tickets = [], workflows, selectedId = null, onSelect, onOpenChat, onMove }: Props) {
  const sensors = useSensors(useSensor(PointerSensor, { activationConstraint: { distance: 6 } }))
  const boardRef = useRef<HTMLDivElement>(null)
  const columnOf = (t: TicketCard): Column => (workflows?.get(t.id)?.column ?? t.column) as Column
  const ordered = COLUMNS.flatMap((c) => tickets.filter((t) => columnOf(t) === c.id))

  // §17.4: J / K move focus between cards in reading order (column by column).
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.ctrlKey || e.metaKey || e.altKey || (e.key !== 'j' && e.key !== 'k')) return
      const target = e.target as HTMLElement | null
      if (target && (target.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(target.tagName))) return
      const cards = Array.from(boardRef.current?.querySelectorAll<HTMLElement>('[data-card]') ?? [])
      if (cards.length === 0) return
      const current = cards.indexOf(document.activeElement as HTMLElement)
      const next = current < 0 ? 0 : Math.min(cards.length - 1, Math.max(0, current + (e.key === 'j' ? 1 : -1)))
      e.preventDefault()
      cards[next]?.focus()
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const onDragEnd = (e: DragEndEvent) => {
    const ticketId = String(e.active.id)
    const target = e.over?.id as Column | undefined
    const ticket = tickets.find((t) => t.id === ticketId)
    if (ticket && target && target !== columnOf(ticket)) {
      onMove?.(ticketId, target)
    }
  }

  return (
    <DndContext sensors={sensors} onDragEnd={onDragEnd}>
      <div ref={boardRef} className="flex h-full gap-3 overflow-x-auto p-3" aria-label="Kanban board" aria-describedby="board-help">
        <p id="board-help" className="sr-only">
          J and K move between cards, Enter opens the ticket chat, and each card has a Move to menu.
        </p>
        {COLUMNS.map(({ id, label }) => (
          <BoardColumn key={id} id={id} label={label}>
            {ordered
              .filter((t) => columnOf(t) === id)
              .map((t) => (
                <li key={t.id}>
                  <DraggableCard
                    ticket={t}
                    workflow={workflows?.get(t.id) ?? null}
                    selected={t.id === selectedId}
                    onSelect={onSelect}
                    onOpenChat={onOpenChat}
                    onMove={onMove}
                  />
                </li>
              ))}
          </BoardColumn>
        ))}
      </div>
    </DndContext>
  )
})

function BoardColumn({ id, label, children }: { id: Column; label: string; children: React.ReactNode[] }) {
  const { setNodeRef, isOver } = useDroppable({ id })
  return (
    <section
      ref={setNodeRef}
      aria-labelledby={`col-${id}`}
      className={`flex h-full w-[var(--layout-column)] shrink-0 flex-col rounded-card border bg-surface transition-colors duration-150 ${
        isOver ? 'border-primary' : 'border-border'
      }`}
    >
      <header className="flex h-9 shrink-0 items-center justify-between border-b border-border px-3">
        <h2 id={`col-${id}`} className="text-[13px] font-semibold">
          {label}
        </h2>
        <span className="font-mono text-[12px] text-muted-foreground" aria-label={`${children.length} tickets`}>
          {children.length}
        </span>
      </header>
      {children.length === 0 ? (
        <div className="flex flex-1 flex-col items-center justify-center gap-1 p-4 text-center text-[12px] text-muted-foreground">
          <Inbox aria-hidden="true" className="size-4" />
          <span>No tickets</span>
        </div>
      ) : (
        <ul className="flex min-h-0 flex-1 flex-col gap-2 overflow-y-auto p-2">{children}</ul>
      )}
    </section>
  )
}

interface CardProps {
  ticket: TicketCard
  workflow: WorkflowCard | null
  selected: boolean
  onSelect?: (id: string) => void
  onOpenChat?: (id: string) => void
  onMove?: (id: string, target: Column) => void
}

function DraggableCard(props: CardProps) {
  const { ticket } = props
  const { attributes, listeners, setNodeRef, transform, isDragging } = useDraggable({ id: ticket.id })
  const style = transform ? { transform: `translate3d(${transform.x}px, ${transform.y}px, 0)` } : undefined
  return (
    <div ref={setNodeRef} style={style} className={isDragging ? 'relative z-10 rounded-card shadow-card-drag' : undefined}>
      <TicketCardView {...props} dragProps={{ ...attributes, ...listeners }} />
    </div>
  )
}

function TicketCardView({
  ticket,
  workflow,
  selected,
  onSelect,
  onOpenChat,
  onMove,
  dragProps,
}: CardProps & { dragProps?: Record<string, unknown> }) {
  const column = (workflow?.column ?? ticket.column) as Column
  const substate = (workflow?.substate ?? ticket.substate ?? 'idle') as Substate
  const priority = priorityIcon(ticket.priority)
  const reason = workflow?.reason ? (REASON[workflow.reason] ?? workflow.reason) : null
  const stepIndex = COLUMNS.findIndex((c) => c.id === column)

  const onKeyDown = (e: ReactKeyboardEvent) => {
    if (e.key === 'Enter' && onOpenChat) {
      e.preventDefault()
      onOpenChat(ticket.id)
    }
  }

  return (
    <div
      className={`relative rounded-card border bg-card text-left shadow-card transition-[border-color,box-shadow] duration-150 hover:border-primary/60 ${
        selected ? 'border-primary inset-shadow-[2px_0_0_var(--primary)]' : 'border-border'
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
        aria-label={`${ticket.issueKey} ${ticket.title}, ${columnLabel(column)}${substate !== 'idle' ? `, ${workflow?.waiting && substate === 'running' ? 'waiting' : substate}` : ''}${reason ? `, ${reason}` : ''}`}
        className="flex w-full cursor-grab flex-col gap-1.5 p-2 pr-8 text-left active:cursor-grabbing"
      >
        <span className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
          <TypeGlyph type={ticket.type} />
          <span className="font-mono">{ticket.issueKey}</span>
          {priority && <priority.icon aria-label={`Priority ${ticket.priority}`} className={`size-3.5 shrink-0 ${priority.tone}`} />}
          {ticket.version > 1 && <span className="ml-auto font-mono">v{ticket.version}</span>}
        </span>
        <span className="line-clamp-2 text-[13px] font-medium">{ticket.title}</span>
        <span className="flex flex-wrap items-center gap-1.5 text-[12px]">
          {substate !== 'idle' && <WorkflowBadge substate={substate} waiting={!!workflow?.waiting} />}
          {workflow?.codeProvider && (
            <span className="rounded-badge border border-border px-1.5 text-muted-foreground">{PROVIDER[workflow.codeProvider] ?? workflow.codeProvider}</span>
          )}
          {!workflow && ticket.jiraStatus && <span className="rounded-badge border border-border px-1.5 text-muted-foreground">{ticket.jiraStatus}</span>}
          {ticket.acFound ? (
            <span className="inline-flex items-center gap-1 text-muted-foreground">
              <ListChecks aria-hidden="true" className="size-3.5" /> {ticket.acCount} AC
            </span>
          ) : (
            <span className="inline-flex items-center gap-1 text-warning">
              <AlertTriangle aria-hidden="true" className="size-3.5" /> No AC
            </span>
          )}
        </span>
        {workflow?.branch && (
          <span className="flex min-w-0 items-center gap-1 text-[12px] text-muted-foreground">
            <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate font-mono">{workflow.branch}</span>
          </span>
        )}
        {substate === 'running' && workflow?.waitingDetail && (
          <span className="flex items-center gap-1 text-[12px] text-muted-foreground">
            <Hourglass aria-hidden="true" className="size-3.5 shrink-0" /> {workflow.waitingDetail}
          </span>
        )}
        {reason && substate !== 'running' && (
          <span className={`flex items-center gap-1 text-[12px] ${substate === 'blocked' ? 'text-danger' : 'text-warning'}`}>
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> {reason}
          </span>
        )}
        <span className="flex flex-wrap items-center gap-2 text-[12px] text-muted-foreground">
          {column !== 'backlog' && <MiniSteps index={stepIndex} substate={substate} />}
          {workflow?.lastTest && <TestChip status={workflow.lastTest} />}
          {workflow?.lastCodeReview && <ReviewChip effective={workflow.lastCodeReview} />}
          {column === 'done' && workflow?.delivery && <DeliveryChip status={workflow.delivery} />}
          <span className="ml-auto shrink-0">{relativeTime(workflow?.updatedAt ?? ticket.lastActivityAt)}</span>
        </span>
      </button>
      {onMove && <MoveMenu ticket={ticket} column={column} substate={substate} onMove={onMove} />}
    </div>
  )
}

function MiniSteps({ index, substate }: { index: number; substate: Substate }) {
  // Explain … Done: 7 segments after Backlog.
  const steps = COLUMNS.slice(1)
  const current = index - 1
  return (
    <span className="flex gap-0.5" aria-hidden="true">
      {steps.map((s, i) => (
        <span
          key={s.id}
          className={`h-1 w-2.5 rounded-full ${
            i < current || (i === current && s.id === 'done')
              ? 'bg-success'
              : i === current
                ? substate === 'blocked'
                  ? 'bg-danger'
                  : substate === 'running'
                    ? 'bg-running'
                    : 'bg-warning'
                : 'bg-muted'
          }`}
        />
      ))}
    </span>
  )
}

function TestChip({ status }: { status: NonNullable<WorkflowCard['lastTest']> }) {
  const tone = status === 'passed' ? 'text-success' : status === 'failed' || status === 'blocked' ? 'text-danger' : 'text-muted-foreground'
  return (
    <span className={`inline-flex items-center gap-0.5 ${tone}`}>
      <FlaskConical aria-hidden="true" className="size-3.5" /> {status === 'passed' ? 'Tests' : `Tests ${status}`}
    </span>
  )
}

function ReviewChip({ effective }: { effective: NonNullable<WorkflowCard['lastCodeReview']> }) {
  const map = {
    passed: { icon: ShieldCheck, tone: 'text-success', label: 'Reviewed' },
    rejected: { icon: ShieldX, tone: 'text-danger', label: 'Changes' },
    invalid: { icon: ShieldOff, tone: 'text-warning', label: 'Review invalid' },
    stale: { icon: ShieldOff, tone: 'text-muted-foreground', label: 'Review stale' },
  }[effective]
  return (
    <span className={`inline-flex items-center gap-0.5 ${map.tone}`}>
      <map.icon aria-hidden="true" className="size-3.5" /> {map.label}
    </span>
  )
}

/** WCAG 2.5.7: every drag has a click/keyboard alternative. */
function MoveMenu({ ticket, column, substate, onMove }: { ticket: TicketCard; column: Column; substate: Substate; onMove: (id: string, c: Column) => void }) {
  const [open, setOpen] = useState(false)
  const ref = useRef<HTMLDivElement>(null)
  const targets: Column[] = column === 'backlog' ? ['explain'] : moveTargets(column, substate)

  useEffect(() => {
    if (!open) return
    const close = (e: MouseEvent) => {
      if (!ref.current?.contains(e.target as Node)) setOpen(false)
    }
    window.addEventListener('mousedown', close)
    return () => window.removeEventListener('mousedown', close)
  }, [open])

  if (targets.length === 0) return null

  return (
    <div ref={ref} className="absolute right-1 top-1">
      <button
        type="button"
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={`Move ${ticket.issueKey} to…`}
        title="Move to…"
        onClick={() => setOpen((o) => !o)}
        className="inline-flex size-6 items-center justify-center rounded-badge text-muted-foreground hover:bg-muted hover:text-foreground"
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </button>
      {open && (
        <ul
          role="menu"
          aria-label={`Move ${ticket.issueKey} to`}
          className="absolute right-0 z-20 mt-1 w-44 rounded-card border border-border bg-surface p-1 text-[12px] shadow-lg"
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              setOpen(false)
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
                className="w-full rounded-input px-2 py-1 text-left hover:bg-muted focus-visible:bg-muted"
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
