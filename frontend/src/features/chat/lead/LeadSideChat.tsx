import { memo, useCallback, useEffect, useMemo, useRef, type KeyboardEvent } from 'react'
import {
  AlertCircle,
  Ban,
  Bot,
  CheckCircle2,
  Clock,
  Eye,
  History,
  Loader2,
  PauseCircle,
  RotateCcw,
  ShieldAlert,
  X,
} from 'lucide-react'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../../lib/realtime'
import { AgentIcon } from '../../../shared/ui/AgentIcon'
import { Button } from '../../../shared/ui/Button'
import { CalmError } from '../../../shared/ui/CalmError'
import { Markdown } from '../../../shared/ui/Markdown'
import type { ProviderStatus } from '../../providers/providerApi'
import { columnLabel, type Substate } from '../../workflow/workflowApi'
import { formatLeadChoiceLabel } from '../providerDisplay'
import {
  LEAD_CHAT_CHANGED_EVENT,
  type LeadChatWorkerDto,
  type LeadMessageDto,
  type LeadProposalAction,
  type LeadProposalDto,
  type LeadProposalState,
} from './leadChatApi'
import {
  decideLeadChatProposal,
  isProposalBasisValid,
  loadLeadChat,
  retryLeadChatMessageById,
  setLeadChatDraft,
  submitLeadChatMessage,
  useLeadChatTicketState,
} from './leadChatStore'

export interface LeadSideChatProps {
  projectId: string
  ticketId: string
  ticketKey: string
  realtime: Realtime | null
  providers?: readonly ProviderStatus[]
  /** Preserves user access to the previous session transcript through existing workspace controls. */
  onOpenTranscript?: () => void
  onClose?: () => void
  className?: string
}

function substateDisplay(substate: Substate): { label: string; icon: typeof Clock; tone: string } {
  switch (substate) {
    case 'running':
      return { label: 'Running', icon: Loader2, tone: 'text-running' }
    case 'awaitingUser':
      return { label: 'Needs you', icon: ShieldAlert, tone: 'text-warning' }
    case 'blocked':
      return { label: 'Blocked', icon: AlertCircle, tone: 'text-danger' }
    case 'interrupted':
      return { label: 'Interrupted', icon: PauseCircle, tone: 'text-warning' }
    default:
      return { label: 'Idle', icon: Clock, tone: 'text-muted-foreground' }
  }
}

function workerStatusDisplay(status: string): { label: string; icon: typeof Clock; tone: string } {
  switch (status) {
    case 'running':
      return { label: 'Running', icon: Loader2, tone: 'text-running' }
    case 'succeeded':
      return { label: 'Succeeded', icon: CheckCircle2, tone: 'text-success' }
    case 'failed':
      return { label: 'Failed', icon: AlertCircle, tone: 'text-danger' }
    case 'cancelled':
      return { label: 'Cancelled', icon: Ban, tone: 'text-muted-foreground' }
    case 'interrupted':
      return { label: 'Interrupted', icon: PauseCircle, tone: 'text-warning' }
    default:
      return { label: status, icon: Clock, tone: 'text-muted-foreground' }
  }
}

function proposalStateDisplay(state: LeadProposalState): {
  label: string
  icon: typeof Clock
  tone: string
  spin?: boolean
} {
  switch (state) {
    case 'pending':
      return { label: 'Waiting for your approval', icon: ShieldAlert, tone: 'text-warning' }
    case 'approved':
      return { label: 'Approved · queued', icon: Clock, tone: 'text-running' }
    case 'waitingSafePoint':
      return { label: 'Approved · waiting for safe point', icon: Loader2, tone: 'text-running', spin: true }
    case 'applied':
      return { label: 'Applied', icon: CheckCircle2, tone: 'text-success' }
    case 'failed':
      return { label: 'Could not apply', icon: AlertCircle, tone: 'text-danger' }
    case 'rejected':
      return { label: 'Kept old plan', icon: Ban, tone: 'text-muted-foreground' }
    case 'expired':
      return { label: 'Expired', icon: Clock, tone: 'text-muted-foreground' }
    case 'stale':
      return { label: 'Out of date', icon: AlertCircle, tone: 'text-muted-foreground' }
  }
}

function ProposalCard({
  proposal,
  projectId,
  ticketId,
  decidingId,
  onDecide,
}: {
  proposal: LeadProposalDto
  projectId: string
  ticketId: string
  decidingId: string | null
  onDecide: (proposalId: string, action: LeadProposalAction, contentHash: string) => void
}) {
  const status = proposalStateDisplay(proposal.state)
  const StatusIcon = status.icon
  const basisValid = isProposalBasisValid(proposal, projectId, ticketId)
  const isDeciding = decidingId === proposal.id
  const locked = decidingId !== null
  const showPendingActions = proposal.state === 'pending' && basisValid
  const showRetryAction = (proposal.state === 'failed' || (proposal.state === 'approved' && Boolean(proposal.problem))) && basisValid
  const basisParts = [`Rev ${proposal.basis.revision}`]

  if (typeof proposal.basis.planVersion === 'number') {
    basisParts.push(`Plan v${proposal.basis.planVersion}`)
  }

  const cardTone =
    proposal.state === 'failed'
      ? 'border-danger/40 bg-card'
      : proposal.state === 'applied'
        ? 'border-success/40 bg-card'
        : 'border-border bg-card'

  return (
    <li
      data-testid="lead-proposal-card"
      data-proposal-id={proposal.id}
      data-proposal-state={proposal.state}
      className={`flex flex-col gap-1.5 rounded-card border px-2.5 py-2 text-meta text-foreground ${cardTone}`}
    >
      <div className="flex flex-wrap items-center justify-between gap-1.5">
        <span className={`inline-flex items-center gap-1 font-semibold ${status.tone}`}>
          <StatusIcon
            aria-hidden="true"
            className={`size-3.5 shrink-0${status.spin ? ' animate-spin motion-reduce:animate-none' : ''}`}
          />
          <span>
            {status.label}
            {proposal.state === 'applied' && typeof proposal.appliedRevision === 'number'
              ? ` · rev ${proposal.appliedRevision}`
              : ''}
          </span>
        </span>
        <span className="rounded-pill bg-muted px-1.5 py-0.5 text-meta font-medium text-muted-foreground">
          {proposal.kind === 'scope' ? 'Scope change' : 'Code change'}
        </span>
      </div>

      <p className="text-ui font-medium text-foreground">{proposal.summary}</p>
      <p className="text-meta text-muted-foreground">
        <span className="font-medium text-foreground">Impact:</span> {proposal.impact}
      </p>
      <p className="text-meta text-muted-foreground">
        <span className="font-medium text-foreground">Unchanged:</span> {proposal.unchanged}
      </p>
      <p className="text-meta text-muted-foreground">
        <span className="font-medium text-foreground">How:</span> {proposal.handling}
      </p>
      <p className="font-mono text-code text-muted-foreground">{basisParts.join(' · ')}</p>

      {proposal.problem && (
        <p className="rounded-md border border-warning/40 bg-surface px-2 py-1 text-meta text-foreground">
          {proposal.problem}
        </p>
      )}

      {proposal.state === 'pending' && !basisValid && (
        <p className="rounded-md border border-warning/40 bg-surface px-2 py-1 text-meta text-foreground">
          This proposal does not match the active ticket or is missing its hash. Ask the Lead to review again.
        </p>
      )}

      {showPendingActions && (
        <div className="mt-0.5 flex flex-wrap items-center gap-1.5">
          <Button
            variant="primary"
            disabled={locked}
            aria-busy={isDeciding || undefined}
            onClick={() => onDecide(proposal.id, 'approve', proposal.contentHash)}
            className="h-7 px-2.5 text-meta"
          >
            <CheckCircle2 aria-hidden="true" className="size-3 shrink-0" />
            <span>Approve</span>
          </Button>
          <Button
            variant="secondary"
            disabled={locked}
            aria-busy={isDeciding || undefined}
            onClick={() => onDecide(proposal.id, 'reject', proposal.contentHash)}
            className="h-7 px-2.5 text-meta"
          >
            <Ban aria-hidden="true" className="size-3 shrink-0" />
            <span>Keep old plan</span>
          </Button>
        </div>
      )}

      {showRetryAction && (
        <div className="mt-0.5 flex flex-wrap items-center gap-1.5">
          <Button
            variant="secondary"
            disabled={locked}
            aria-busy={isDeciding || undefined}
            onClick={() => onDecide(proposal.id, 'retry', proposal.contentHash)}
            className="h-7 px-2.5 text-meta"
          >
            <RotateCcw aria-hidden="true" className="size-3 shrink-0" />
            <span>Retry</span>
          </Button>
        </div>
      )}
    </li>
  )
}

function WorkerRow({ worker }: { worker: LeadChatWorkerDto }) {
  const status = workerStatusDisplay(worker.status)
  const StatusIcon = status.icon
  const spinning = worker.status === 'running'

  return (
    <li className="flex items-start justify-between gap-2 rounded-md border border-border/70 bg-surface px-2 py-1.5">
      <div className="min-w-0 flex-1">
        <div className="flex items-center gap-1.5">
          <span className="truncate text-meta font-medium text-foreground">{worker.label}</span>
          {worker.role === 'reviewer' && (
            <span className="rounded-pill bg-muted px-1.5 py-0.5 text-meta text-muted-foreground">
              Reviewer
            </span>
          )}
        </div>
        {worker.task && (
          <p className="mt-0.5 truncate text-meta text-muted-foreground">{worker.task}</p>
        )}
      </div>
      <span className={`inline-flex shrink-0 items-center gap-1 text-meta font-medium ${status.tone}`}>
        <StatusIcon
          aria-hidden="true"
          className={`size-3 shrink-0${spinning ? ' animate-spin motion-reduce:animate-none' : ''}`}
        />
        <span>{status.label}</span>
      </span>
    </li>
  )
}

function MessageItem({
  message,
  providers,
  retrying,
  onRetry,
}: {
  message: LeadMessageDto
  providers?: readonly ProviderStatus[]
  retrying: boolean
  onRetry: (messageId: string) => void
}) {
  const responderLabel = message.lead ? formatLeadChoiceLabel(message.lead, providers) : 'Lead'

  return (
    <article className="flex flex-col gap-1.5">
      <div className="ml-auto max-w-[90%] rounded-card border border-border bg-muted/70 px-2.5 py-1.5 text-ui text-foreground whitespace-pre-wrap break-words">
        {message.text}
      </div>

      {message.state === 'waiting' && (
        <div className="inline-flex items-center gap-1.5 text-meta text-muted-foreground" role="status">
          <Clock aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Waiting</span>
        </div>
      )}

      {message.state === 'answering' && (
        <div className="inline-flex items-center gap-1.5 text-meta text-running" role="status">
          <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin motion-reduce:animate-none" />
          <span>Answering…</span>
        </div>
      )}

      {message.state === 'answered' && message.answer && (
        <div className="flex flex-col gap-1 rounded-card border border-border/80 bg-card px-2.5 py-2 shadow-card">
          <div className="flex items-center gap-1.5 text-meta text-muted-foreground">
            {message.lead ? (
              <AgentIcon provider={message.lead.provider} className="size-3.5 shrink-0" />
            ) : (
              <Bot aria-hidden="true" className="size-3.5 shrink-0" />
            )}
            <span className="truncate font-medium text-foreground">{responderLabel}</span>
          </div>
          <Markdown text={message.answer} className="text-ui" />
        </div>
      )}

      {(message.state === 'failed' || message.state === 'interrupted') && (
        <div className="flex flex-col gap-1.5 rounded-card border border-warning/40 bg-tint-amber px-2.5 py-2 text-meta text-foreground">
          <div className="flex items-center gap-1.5 font-medium">
            {message.state === 'interrupted' ? (
              <PauseCircle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
            ) : (
              <AlertCircle aria-hidden="true" className="size-3.5 shrink-0 text-danger" />
            )}
            <span>{message.state === 'interrupted' ? 'Interrupted' : 'Failed'}</span>
          </div>
          {message.problem && <p className="text-meta text-foreground">{message.problem}</p>}
          <div>
            <Button
              variant="secondary"
              disabled={retrying}
              onClick={() => onRetry(message.id)}
              className="h-7 px-2.5 text-meta"
            >
              <RotateCcw aria-hidden="true" className="size-3 shrink-0" />
              <span>Ask again</span>
            </Button>
          </div>
        </div>
      )}
    </article>
  )
}

/**
 * D45: Compact white side chat with the ticket's Lead.
 * Read-only by design: never writes files, interrupts workers, routes through `pickRunningStep`,
 * auto-sends on open/restart, or approves proposals on its own.
 */
export const LeadSideChat = memo(function LeadSideChat({
  projectId,
  ticketId,
  ticketKey,
  realtime,
  providers,
  onOpenTranscript,
  onClose,
  className,
}: LeadSideChatProps) {
  const state = useLeadChatTicketState(ticketId)
  const listEndRef = useRef<HTMLDivElement | null>(null)
  const snapshot = state.snapshot

  useEffect(() => {
    void loadLeadChat(ticketId)
  }, [ticketId])

  const handleRealtimeEvent = useCallback(
    (events?: EventEnvelope[]) => {
      if (!events || events.some((event) => !event.ticketId || event.ticketId === ticketId)) {
        void loadLeadChat(ticketId)
      }
    },
    [ticketId],
  )

  useRealtimeEvents(realtime, [LEAD_CHAT_CHANGED_EVENT], projectId, handleRealtimeEvent)

  const messageCount = snapshot?.messages.length ?? 0

  useEffect(() => {
    if (messageCount > 0 && typeof listEndRef.current?.scrollIntoView === 'function') {
      listEndRef.current.scrollIntoView({ block: 'end' })
    }
  }, [messageCount, ticketId])

  const lead = snapshot?.lead ?? null
  const leadLabel = useMemo(
    () => (lead ? formatLeadChoiceLabel(lead, providers) : 'No Lead yet'),
    [lead, providers],
  )

  const proposals = useMemo(() => snapshot?.proposals ?? [], [snapshot?.proposals])
  const knownProposalIds = useMemo(() => new Set(proposals.map((item) => item.id)), [proposals])
  const unresolvedProposalIds = useMemo(
    () =>
      (snapshot?.messages ?? [])
        .map((message) => message.proposalId)
        .filter((id): id is string => typeof id === 'string' && id.length > 0 && !knownProposalIds.has(id)),
    [snapshot?.messages, knownProposalIds],
  )
  const hasPendingProposal = useMemo(() => proposals.some((item) => item.state === 'pending') || unresolvedProposalIds.length > 0, [proposals, unresolvedProposalIds.length])
  const showProposalSection = proposals.length > 0 || unresolvedProposalIds.length > 0 || Boolean(state.proposalError)

  const handleProposalDecision = useCallback(
    (proposalId: string, action: LeadProposalAction, contentHash: string) => {
      void decideLeadChatProposal(ticketId, proposalId, action, contentHash, projectId)
    },
    [ticketId, projectId],
  )

  const stepInfo = snapshot ? substateDisplay(snapshot.substate) : null
  const StepIcon = stepInfo?.icon ?? Clock
  const notStarted = snapshot !== null && snapshot.lead === null
  const inputDisabled = state.loading || state.sending || notStarted

  const handleKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key !== 'Enter' || event.shiftKey || event.nativeEvent.isComposing) {
      return
    }

    event.preventDefault()

    if (!inputDisabled && state.draft.trim().length > 0) {
      void submitLeadChatMessage(ticketId, state.draft)
    }
  }

  return (
    <aside
      data-testid="lead-side-chat"
      aria-label={`Lead chat for ${ticketKey}`}
      className={`flex min-h-0 flex-1 flex-col border-l border-border bg-card text-foreground ${className ?? ''}`}
    >
      <header className="flex shrink-0 items-center justify-between gap-2 border-b border-border px-3 py-2">
        <div className="flex min-w-0 items-center gap-2">
          <div className="grid size-7 shrink-0 place-items-center rounded-pill border border-border bg-surface">
            {lead ? (
              <AgentIcon provider={lead.provider} label={leadLabel} className="size-4" />
            ) : (
              <Bot aria-hidden="true" className="size-4 text-muted-foreground" />
            )}
          </div>
          <div className="min-w-0">
            <div className="flex items-center gap-1.5">
              <span className="truncate font-mono text-meta font-semibold text-foreground">{ticketKey}</span>
              <span className="inline-flex items-center gap-1 rounded-pill bg-muted px-1.5 py-0.5 text-meta text-muted-foreground">
                <Eye aria-hidden="true" className="size-3 shrink-0" />
                <span>Read-only</span>
              </span>
            </div>
            <p data-testid="lead-chat-lead" className="truncate text-meta text-muted-foreground">
              {leadLabel}
            </p>
          </div>
        </div>

        <div className="flex shrink-0 items-center gap-1">
          {onOpenTranscript && (
            <Button
              variant="ghost"
              aria-label="Previous transcript"
              title="Open previous session transcript"
              onClick={onOpenTranscript}
              className="h-7 px-2 text-meta"
            >
              <History aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="sr-only">Previous transcript</span>
            </Button>
          )}
          {onClose && (
            <Button
              variant="icon"
              aria-label="Close Lead chat"
              onClick={onClose}
              className="size-7"
            >
              <X aria-hidden="true" className="size-3.5" />
            </Button>
          )}
        </div>
      </header>

      {snapshot && stepInfo && (
        <div className="flex shrink-0 flex-wrap items-center justify-between gap-2 border-b border-border/70 bg-surface px-3 py-1.5 text-meta">
          <div data-testid="lead-chat-step" className="flex min-w-0 items-center gap-1.5">
            <StepIcon
              aria-hidden="true"
              className={`size-3.5 shrink-0 ${stepInfo.tone}${snapshot.substate === 'running' ? ' animate-spin motion-reduce:animate-none' : ''}`}
            />
            <span className="font-medium text-foreground">{columnLabel(snapshot.column)}</span>
            <span className="text-muted-foreground">· {stepInfo.label}</span>
          </div>
          {snapshot.reason && (
            <span className="truncate font-mono text-code text-muted-foreground">{snapshot.reason}</span>
          )}
        </div>
      )}

      {snapshot && snapshot.workers.length > 0 && (
        <section
          aria-label="Team status"
          className="shrink-0 border-b border-border/70 px-3 py-2"
        >
          <p className="mb-1.5 text-meta font-semibold text-muted-foreground">Team status</p>
          <ul className="m-0 flex max-h-36 list-none flex-col gap-1 overflow-y-auto p-0">
            {snapshot.workers.map((worker) => (
              <WorkerRow key={worker.id} worker={worker} />
            ))}
          </ul>
        </section>
      )}

      <div
        role="log"
        aria-live="polite"
        aria-label="Lead conversation"
        className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto px-3 py-3"
      >
        {state.loading && !snapshot && (
          <div className="flex items-center gap-1.5 text-meta text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin motion-reduce:animate-none" />
            <span>Loading Lead chat…</span>
          </div>
        )}

        {notStarted && (
          <p className="rounded-card border border-border bg-surface px-2.5 py-2 text-meta text-muted-foreground">
            Start this ticket first. It has no Lead yet.
          </p>
        )}

        {snapshot && !notStarted && snapshot.messages.length === 0 && (
          <p className="text-meta text-muted-foreground">
            Ask the Lead about progress or scope. Questions only read and never interrupt running workers.
          </p>
        )}

        {snapshot?.messages.map((message) => (
          <MessageItem
            key={message.id}
            message={message}
            providers={providers}
            retrying={state.retryingId === message.id}
            onRetry={(messageId) => void retryLeadChatMessageById(ticketId, messageId)}
          />
        ))}
        <div ref={listEndRef} />
      </div>

      {showProposalSection && (
        <section
          data-testid="lead-chat-proposal-panel"
          aria-label={hasPendingProposal ? 'Pending proposals' : 'Proposed changes'}
          className="max-h-72 shrink-0 overflow-y-auto border-t border-warning/40 bg-tint-amber px-3 py-2 text-meta text-foreground"
        >
          <div className="flex items-center gap-1.5 font-semibold">
            <ShieldAlert aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
            <span>{hasPendingProposal ? 'Pending your approval' : 'Proposed changes'}</span>
          </div>

          {proposals.length > 0 && (
            <ul className="m-0 mt-1.5 flex list-none flex-col gap-2 p-0">
              {proposals.map((proposal) => (
                <ProposalCard
                  key={proposal.id}
                  proposal={proposal}
                  projectId={projectId}
                  ticketId={ticketId}
                  decidingId={state.decidingProposalId}
                  onDecide={handleProposalDecision}
                />
              ))}
            </ul>
          )}

          {unresolvedProposalIds.length > 0 && (
            <>
              <ul className="m-0 mt-1 flex list-none flex-col gap-1 p-0">
                {unresolvedProposalIds.map((proposalId) => (
                  <li key={proposalId} className="font-mono text-code text-foreground">
                    {proposalId}
                  </li>
                ))}
              </ul>
              <p className="mt-1 text-meta text-foreground">
                Proposal details are unavailable. No decision can be made right now.
              </p>
            </>
          )}

          {hasPendingProposal && (
            <p className="mt-1.5 text-meta text-foreground">
              Changes are not applied yet. Even Auto mode never approves a proposal.
            </p>
          )}

          {state.proposalError && (
            <div className="mt-1.5">
              <CalmError message={state.proposalError} />
            </div>
          )}
        </section>
      )}

      {state.error && (
        <div className="shrink-0 border-t border-border px-3 pt-2">
          <CalmError message={state.error} />
        </div>
      )}

      <div className="shrink-0 border-t border-border bg-card p-2.5">
        <textarea
          aria-label="Message the Lead"
          rows={2}
          value={state.draft}
          disabled={inputDisabled}
          placeholder={
            notStarted
              ? 'Start this ticket first to chat with its Lead.'
              : 'Ask the Lead… (Enter to send, Shift+Enter for new line)'
          }
          onChange={(event) => setLeadChatDraft(ticketId, event.target.value)}
          onKeyDown={handleKeyDown}
          className="w-full resize-none rounded-input border bg-card px-2.5 py-2 text-ui text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:bg-surface disabled:opacity-70"
        />
      </div>
    </aside>
  )
})
