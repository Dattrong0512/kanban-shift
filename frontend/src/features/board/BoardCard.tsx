import { memo, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import { useDraggable } from '@dnd-kit/core'
import {
  BookOpen,
  Bug,
  CheckSquare,
  MoreHorizontal,
  Ticket,
  Zap,
} from 'lucide-react'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import type { ChipTone } from '../../shared/ui/Chip'
import { OpenInJiraLink, sanitizeJiraUrl } from '../../shared/ui/OpenInJiraLink'
import { formatAgentFooter, type AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { columnLabel, moveTargets, normalizeColumn, skipTargets, type Column, type Substate, type WorkflowCard } from '../workflow/workflowApi'
import {
  buildCardAriaLabel,
  buildCardTooltip,
  priorityIcon,
  providerLabel,
  resolveCardStatus,
  resolveReason,
  type CardStatus,
} from './cardMeta'
import { useAgentSummary } from './useAgentSummaries'
import { useWorkflowCard } from './useWorkflowCards'

export interface CardProps {
  ticket: TicketCard
  workflow: WorkflowCard | null
  agentSummary?: AgentSummary | null
  selected: boolean
  onSelect?: (id: string, open?: boolean) => void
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
  onSelect?: (id: string, open?: boolean) => void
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

const STATUS_TONE: Record<ChipTone, { pill: string; dot: string }> = {
  neutral: { pill: 'bg-muted', dot: 'bg-subtle-foreground' },
  success: { pill: 'bg-tint-green', dot: 'bg-success' },
  danger: { pill: 'bg-danger/12', dot: 'bg-danger' },
  warning: { pill: 'bg-tint-amber', dot: 'bg-warning' },
  running: { pill: 'bg-tint-teal', dot: 'bg-running' },
  primary: { pill: 'bg-primary/12', dot: 'bg-primary' },
}

function StatusPill({ status }: { status: CardStatus }) {
  const tone = STATUS_TONE[status.tone]
  return (
    <span
      data-card-status={status.tone}
      className={`inline-flex min-w-0 max-w-full items-center gap-1.5 self-start rounded-control px-2 py-0.5 text-meta font-medium text-foreground ${tone.pill}`}
    >
      <span
        aria-hidden="true"
        className={`size-1.5 shrink-0 rounded-pill ${tone.dot} ${status.live ? 'agent-pulse motion-reduce:animate-none' : ''}`}
      />
      <span className="truncate">{status.label}</span>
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
  const column = normalizeColumn(workflow?.column ?? ticket.column)
  const substate = (workflow?.substate ?? ticket.substate ?? 'idle') as Substate
  const cardJiraUrl = sanitizeJiraUrl((ticket as TicketCard & { jiraUrl?: string | null }).jiraUrl)
  const priority = priorityIcon(ticket.priority)
  const reasonLabel = resolveReason(workflow?.reason, workflow?.signInRestored)
  const status = resolveCardStatus(column, substate, workflow, reasonLabel, agentSummary)
  const provider = providerLabel(workflow?.codeProvider)
  const agentNeedsUser = Boolean(agentSummary?.needsUser || agentSummary?.status === 'needs_user')
  const agentLabel = (agentSummary ? formatAgentFooter(agentSummary, workflow) : null) ?? provider
  const contextPercent =
    agentSummary?.contextPercent !== null && agentSummary?.contextPercent !== undefined
      ? Math.max(0, Math.min(100, Math.round(agentSummary.contextPercent)))
      : null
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
      data-workflow-live={status?.live ? column : undefined}
      data-needs-user={agentNeedsUser ? 'true' : undefined}
      className={`group relative rounded-card text-left transition-[background-color,border-color,box-shadow] duration-150 ease-out ${shadowClass} ${
        selected ? 'card-selected border border-primary/70' : 'border border-transparent bg-card hover:bg-muted'
      }`}
    >
      <button
        type="button"
        data-card={ticket.id}
        {...dragProps}
        // dnd-kit's attributes give the button role="button"/aria-roledescription; keep ours readable.
        aria-roledescription="draggable ticket"
        onClick={() => onSelect?.(ticket.id)}
        onDoubleClick={() => onSelect?.(ticket.id, true)}
        onKeyDown={onKeyDown}
        aria-pressed={selected}
        aria-label={ariaLabel}
        title={tooltip}
        className="flex w-full cursor-grab flex-col gap-1.5 rounded-card px-3 py-2.5 text-left active:cursor-grabbing"
      >
        <span className={`flex w-full items-center gap-1.5 text-muted-foreground ${cardJiraUrl ? 'pr-14' : 'pr-7'}`}>
          <span className="font-mono text-code leading-none">{ticket.issueKey}</span>
          <TypeGlyph type={ticket.type} />
          {priority && <priority.icon aria-label={`Priority ${ticket.priority}`} className={`size-3.5 shrink-0 ${priority.tone}`} />}
        </span>
        <span className="line-clamp-2 text-body font-medium text-foreground">{ticket.title}</span>
        {status && <StatusPill status={status} />}
        {agentLabel && (
          <span className="flex w-full min-w-0 items-center gap-1.5 text-meta text-muted-foreground">
            <AgentIcon
              provider={workflow?.codeProvider ?? agentSummary?.provider}
              label={`Agent ${provider ?? agentLabel}`}
              className="size-3.5 shrink-0" />
            <span className="truncate">{agentLabel}</span>
          </span>
        )}
        {contextPercent !== null && contextPercent > 0 && (
          <span className="flex w-full items-center gap-2" title={`Context used: ${contextPercent}%`}>
            <span className="block h-1 min-w-0 flex-1 overflow-hidden rounded-pill bg-muted" aria-hidden="true">
              <span
                data-context-bar
                data-hot={contextPercent > 70 ? 'true' : 'false'}
                ref={(el) => {
                  if (el) {
                    el.style.width = `${contextPercent}%`
                  }
                }}
                className={`block h-full rounded-pill ${contextPercent > 70 ? 'bg-warning' : 'bg-primary'}`}
              />
            </span>
            <span className="shrink-0 font-mono text-code text-muted-foreground" aria-label={`Context ${contextPercent}%`}>
              {contextPercent}%
            </span>
          </span>
        )}
      </button>
      {(cardJiraUrl || onMove) && (
        <div className="absolute right-2 top-2 flex items-center gap-0.5">
          {cardJiraUrl && <OpenInJiraLink url={cardJiraUrl} variant="card" issueKey={ticket.issueKey} />}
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
  const later = skipTargets(column).filter((c) => !targets.includes(c))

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
    <div ref={ref} className="relative">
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
          className="absolute right-0 z-20 mt-1 w-44 rounded-card border border-border bg-card p-1 text-ui shadow-card-drag"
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
          {later.length > 0 && (
            <li role="none" className="mt-1 border-t border-border px-2.5 pb-1 pt-2 text-meta text-muted-foreground">
              Skip to
            </li>
          )}
          {later.map((c) => (
            <li key={c} role="none">
              <button
                type="button"
                role="menuitem"
                aria-label={`Skip to ${columnLabel(c)}`}
                onClick={() => {
                  setOpen(false)
                  onMove(ticket.id, c)
                }}
                className="w-full rounded-input px-2.5 py-1.5 text-left text-foreground hover:bg-muted focus-visible:bg-muted"
              >
                {columnLabel(c)}
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
})
