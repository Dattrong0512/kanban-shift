import { memo, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import { useDraggable } from '@dnd-kit/core'
import {
  AlertTriangle,
  BookOpen,
  Bug,
  CheckSquare,
  Loader2,
  MoreHorizontal,
  PauseCircle,
  Ticket,
  Zap,
} from 'lucide-react'
import { Chip } from '../../shared/ui/Chip'
import { formatAgentFooter, type AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { columnLabel, moveTargets, type Column, type Substate, type WorkflowCard } from '../workflow/workflowApi'
import {
  buildCardAriaLabel,
  buildCardTooltip,
  priorityIcon,
  resolveDeliveryChip,
  resolveProvider,
  resolveReason,
  resolveStatusChip,
  type ProviderMeta,
} from './cardMeta'
import { useAgentSummary } from './useAgentSummaries'
import { useWorkflowCard } from './useWorkflowCards'

export interface CardProps {
  ticket: TicketCard
  workflow: WorkflowCard | null
  agentSummary?: AgentSummary | null
  selected: boolean
  onSelect?: (id: string) => void
  onOpenTerminal?: (id: string) => void
  onMove?: (id: string, target: Column) => void
}

export interface DraggableCardProps {
  projectId?: string | null
  ticket: TicketCard
  /** When omitted alongside `projectId`, the card subscribes directly to the project workflow store. */
  workflow?: WorkflowCard | null
  /** When omitted alongside `projectId`, the card subscribes directly to the project agent-summary store. */
  agentSummary?: AgentSummary | null
  selected: boolean
  onSelect?: (id: string) => void
  onOpenTerminal?: (id: string) => void
  onMove?: (id: string, target: Column) => void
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

export const DraggableCard = memo(function DraggableCard({
  projectId = null,
  ticket,
  workflow: workflowProp,
  agentSummary: agentSummaryProp,
  selected,
  onSelect,
  onOpenTerminal,
  onMove,
}: DraggableCardProps) {
  const storeWorkflow = useWorkflowCard(workflowProp === undefined ? projectId : null, ticket.id)
  const storeSummary = useAgentSummary(agentSummaryProp === undefined ? projectId : null, ticket.id)
  const workflow = workflowProp !== undefined ? workflowProp : storeWorkflow
  const agentSummary = agentSummaryProp !== undefined ? agentSummaryProp : storeSummary

  const { attributes, listeners, setNodeRef, isDragging } = useDraggable({
    id: ticket.id,
  })
  const dragProps = useMemo(() => ({ ...attributes, ...listeners }), [attributes, listeners])

  // The card stays in place (dimmed) while DragOverlay shows the moving copy.
  return (
    <div ref={setNodeRef} className={isDragging ? 'opacity-40' : undefined}>
      <TicketCardView
        ticket={ticket}
        workflow={workflow}
        agentSummary={agentSummary}
        selected={selected}
        onSelect={onSelect}
        onOpenTerminal={onOpenTerminal}
        onMove={onMove}
        dragProps={dragProps}
      />
    </div>
  )
})

export const DragOverlayCard = memo(function DragOverlayCard({
  projectId = null,
  ticket,
  workflow: workflowProp,
  agentSummary: agentSummaryProp,
  selected,
}: {
  projectId?: string | null
  ticket: TicketCard
  workflow?: WorkflowCard | null
  agentSummary?: AgentSummary | null
  selected: boolean
}) {
  const storeWorkflow = useWorkflowCard(workflowProp === undefined ? projectId : null, ticket.id)
  const storeSummary = useAgentSummary(agentSummaryProp === undefined ? projectId : null, ticket.id)
  const workflow = workflowProp !== undefined ? workflowProp : storeWorkflow
  const agentSummary = agentSummaryProp !== undefined ? agentSummaryProp : storeSummary

  return (
    <div className="pointer-events-none">
      <TicketCardView ticket={ticket} workflow={workflow} agentSummary={agentSummary} selected={selected} dragging />
    </div>
  )
})

export const TicketCardView = memo(function TicketCardView({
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
  const reasonLabel = resolveReason(workflow?.reason, workflow?.signInRestored)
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
      {onMove && (
        <MoveMenu
          ticket={ticket}
          column={column}
          substate={substate}
          isConfigured={Boolean(workflow?.codeProvider && workflow?.branch)}
          onMove={onMove}
        />
      )}
    </div>
  )
})

/** WCAG 2.5.7: every drag has a click/keyboard alternative. */
const MoveMenu = memo(function MoveMenu({
  ticket,
  column,
  substate,
  isConfigured,
  onMove,
}: {
  ticket: TicketCard
  column: Column
  substate: Substate
  isConfigured: boolean
  onMove: (id: string, c: Column) => void
}) {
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
                {column === 'backlog'
                  ? isConfigured
                    ? 'Explain'
                    : 'Start…'
                  : c === 'testing' && column !== 'implement'
                    ? 'Testing (run tests)'
                    : columnLabel(c)}
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
})
