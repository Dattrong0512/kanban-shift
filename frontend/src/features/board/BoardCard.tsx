import { memo, useEffect, useMemo, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import { useDraggable } from '@dnd-kit/core'
import {
  AlertTriangle,
  BookOpen,
  Bug,
  CheckSquare,
  CircleDot,
  CloudUpload,
  Eye,
  GitCommitHorizontal,
  Hand,
  Hourglass,
  Loader2,
  MoreHorizontal,
  PauseCircle,
  Ticket,
  Zap,
} from 'lucide-react'
import { useT } from '../../lib/useLanguage'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import type { ChipTone } from '../../shared/ui/Chip'
import { OpenInJiraLink, sanitizeJiraUrl } from '../../shared/ui/OpenInJiraLink'
import { formatAgentFooter, type AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { moveTargets, normalizeColumn, skipTargets, type Column, type Substate, type WorkflowCard } from '../workflow/workflowApi'
import {
  buildCardAriaLabel,
  buildCardTooltip,
  localizedColumnLabel,
  priorityIcon,
  providerLabel,
  relativeTimeCompact,
  resolveCardStatus,
  resolveNextStep,
  resolveReason,
  type CardStatus,
  type StatusIconKind,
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
  onQuickView?: (id: string) => void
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
  onQuickView?: (id: string) => void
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

const STATUS_TONE: Record<ChipTone, { pill: string; icon: string }> = {
  neutral: { pill: 'bg-muted', icon: 'text-muted-foreground' },
  success: { pill: 'bg-tint-green', icon: 'text-success' },
  danger: { pill: 'bg-danger/12', icon: 'text-danger' },
  warning: { pill: 'bg-tint-amber', icon: 'text-warning' },
  running: { pill: 'bg-tint-teal', icon: 'text-running' },
  primary: { pill: 'bg-primary/12', icon: 'text-primary' },
}

function StatusGlyph({ kind, className }: { kind: StatusIconKind; className: string }) {
  switch (kind) {
    case 'running':
      return <Loader2 aria-hidden="true" className={`${className} animate-spin motion-reduce:animate-none`} />
    case 'waiting':
      return <Hourglass aria-hidden="true" className={className} />
    case 'needsUser':
      return <Hand aria-hidden="true" className={className} />
    case 'blocked':
      return <AlertTriangle aria-hidden="true" className={className} />
    case 'interrupted':
      return <PauseCircle aria-hidden="true" className={className} />
    case 'pushed':
      return <CloudUpload aria-hidden="true" className={className} />
    case 'committed':
      return <GitCommitHorizontal aria-hidden="true" className={className} />
    case 'uncommitted':
    case 'success':
    case 'idle':
      return <CircleDot aria-hidden="true" className={className} />
  }
}

export function StatusPill({ status }: { status: CardStatus }) {
  const tone = STATUS_TONE[status.tone]
  const liveClass = status.live ? 'agent-pulse motion-reduce:animate-none' : ''
  return (
    <span
      data-card-status={status.tone}
      className={`ks-status-pill inline-flex min-w-0 max-w-full items-center gap-1 self-start rounded-control px-1.5 py-0.5 text-meta font-medium text-foreground ${tone.pill}`}
    >
      <StatusGlyph kind={status.icon} className={`size-3 shrink-0 ${tone.icon} ${liveClass}`} />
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
  onQuickView,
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
        onQuickView={onQuickView}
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
  onQuickView,
  onMove,
  dragProps,
}: CardProps & { dragging?: boolean; dragProps?: Record<string, unknown> }) {
  const t = useT()
  const column = normalizeColumn(workflow?.column ?? ticket.column)
  const substate = (workflow?.substate ?? ticket.substate ?? 'idle') as Substate
  const cardJiraUrl = sanitizeJiraUrl((ticket as TicketCard & { jiraUrl?: string | null }).jiraUrl)
  const priority = priorityIcon(ticket.priority)
  const reasonLabel = resolveReason(workflow?.reason, workflow?.signInRestored, t)
  const status = resolveCardStatus(column, substate, workflow, reasonLabel, agentSummary, t)
  const nextStep = resolveNextStep(column, substate, workflow, agentSummary, t)
  const provider = providerLabel(workflow?.codeProvider)
  const agentNeedsUser = Boolean(agentSummary?.needsUser || agentSummary?.status === 'needs_user')
  const agentLabel = (agentSummary ? formatAgentFooter(agentSummary, workflow) : null) ?? provider
  const contextPercent =
    agentSummary?.contextPercent !== null && agentSummary?.contextPercent !== undefined
      ? Math.max(0, Math.min(100, Math.round(agentSummary.contextPercent)))
      : null
  const ageText = relativeTimeCompact(workflow?.updatedAt ?? agentSummary?.updatedAt ?? ticket.lastActivityAt, undefined, t)
  const ariaLabel = buildCardAriaLabel(ticket, workflow, column, substate, reasonLabel, agentSummary, t)
  const tooltip = buildCardTooltip(ticket, workflow, column, substate, reasonLabel, undefined, agentSummary, t)

  const onKeyDown = (e: ReactKeyboardEvent) => {
    if (e.key === 'Enter') {
      if (onOpenTerminal) {
        e.preventDefault()
        onOpenTerminal(ticket.id)
      } else if (onSelect) {
        e.preventDefault()
        onSelect(ticket.id)
      }
      return
    }

    if ((e.key === 'q' || e.key === 'Q') && !e.ctrlKey && !e.metaKey && !e.altKey && onQuickView) {
      e.preventDefault()
      onQuickView(ticket.id)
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
      className={`ks-board-card group relative text-left ${shadowClass} ${
        selected ? 'card-selected border border-primary/70' : 'border border-transparent'
      }`}
    >
      <button
        type="button"
        data-card={ticket.id}
        {...dragProps}
        // dnd-kit's attributes give the button role="button"/aria-roledescription; keep ours readable.
        aria-roledescription={t('board.card.draggableRole')}
        onClick={() => onSelect?.(ticket.id)}
        onDoubleClick={() => onSelect?.(ticket.id, true)}
        onKeyDown={onKeyDown}
        aria-pressed={selected}
        aria-label={ariaLabel}
        title={tooltip}
        className="ks-board-card-body"
      >
        <span className="flex w-full min-w-0 items-center gap-1.5 text-muted-foreground">
          <span className="shrink-0 font-mono text-code leading-none">{ticket.issueKey}</span>
          <TypeGlyph type={ticket.type} />
          {priority && (
            <priority.icon
              aria-label={t('board.card.priorityAria', { priority: ticket.priority ?? '' })}
              className={`size-3.5 shrink-0 ${priority.tone}`}
            />
          )}
        </span>
        <span className="line-clamp-2 text-body font-medium leading-snug text-foreground">{ticket.title}</span>
        {status && <StatusPill status={status} />}
        <span className="truncate text-meta text-muted-foreground">{t('board.nextPrefix', { step: nextStep })}</span>
        {contextPercent !== null && contextPercent > 0 && (
          <span
            className="flex w-full items-center gap-1.5"
            title={t('board.card.contextTitle', { percent: contextPercent })}
          >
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
            <span
              className="shrink-0 font-mono text-code text-muted-foreground tabular-nums"
              aria-label={t('board.card.contextAria', { percent: contextPercent })}
            >
              {contextPercent}%
            </span>
          </span>
        )}
        <span data-card-footer className="ks-board-card-footer">
          {agentLabel ? (
            <span className="flex min-w-0 items-center gap-1 text-meta text-muted-foreground">
              <AgentIcon
                provider={workflow?.codeProvider ?? agentSummary?.provider}
                label={t('board.card.agentAria', { name: provider ?? agentLabel })}
                className="size-3.5 shrink-0"
              />
              <span className="truncate">{agentLabel}</span>
            </span>
          ) : (
            <span className="min-w-0" />
          )}
          {ageText && (
            <span className="shrink-0 font-mono text-code text-muted-foreground tabular-nums">
              {ageText}
            </span>
          )}
        </span>
      </button>
      {(onQuickView || cardJiraUrl || onMove) && (
        <div className="ks-card-actions absolute right-1 top-1 flex items-center gap-0.5">
          {onQuickView && (
            <button
              type="button"
              aria-label={t('board.action.quickViewAria', { issueKey: ticket.issueKey })}
              title={`${t('board.action.quickView')} (Q)`}
              onPointerDown={(e) => e.stopPropagation()}
              onMouseDown={(e) => e.stopPropagation()}
              onClick={(e) => {
                e.stopPropagation()
                onQuickView(ticket.id)
              }}
              className="inline-flex size-6 items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
            >
              <Eye aria-hidden="true" className="size-3.5" />
            </button>
          )}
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
  const t = useT()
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
        aria-label={t('board.card.moveTriggerAria', { issueKey: ticket.issueKey })}
        title={t('board.card.moveTriggerTitle')}
        onClick={() => setOpen((o) => !o)}
        className="inline-flex size-6 items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </button>
      {open && (
        <ul
          role="menu"
          aria-label={t('board.card.moveMenuAria', { issueKey: ticket.issueKey })}
          className="absolute right-0 z-20 mt-1 w-44 rounded-card border border-border bg-card p-1 text-ui shadow-card-drag"
          onKeyDown={(e) => {
            if (e.key === 'Escape') {
              e.preventDefault()
              e.stopPropagation()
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
                    ? localizedColumnLabel('explain', t)
                    : t('board.card.startAction')
                  : c === 'testing' && column !== 'implement'
                    ? t('board.card.testingRerun')
                    : localizedColumnLabel(c, t)}
              </button>
            </li>
          ))}
          {later.length > 0 && (
            <li role="none" className="mt-1 border-t border-border px-2.5 pb-1 pt-2 text-meta text-muted-foreground">
              {t('board.card.skipTo')}
            </li>
          )}
          {later.map((c) => {
            const label = localizedColumnLabel(c, t)
            return (
              <li key={c} role="none">
                <button
                  type="button"
                  role="menuitem"
                  aria-label={t('board.card.skipToAria', { column: label })}
                  onClick={() => {
                    setOpen(false)
                    onMove(ticket.id, c)
                  }}
                  className="w-full rounded-input px-2.5 py-1.5 text-left text-foreground hover:bg-muted focus-visible:bg-muted"
                >
                  {label}
                </button>
              </li>
            )
          })}
        </ul>
      )}
    </div>
  )
})
