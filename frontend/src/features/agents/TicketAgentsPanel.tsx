import { useCallback, useEffect, useId, useMemo, useState } from 'react'
import { createPortal } from 'react-dom'
import {
  AlertTriangle,
  ArrowRight,
  Ban,
  CheckCircle2,
  Clock,
  CornerDownRight,
  FileCode2,
  FolderOpen,
  Hand,
  Hourglass,
  Loader2,
  PauseCircle,
  RefreshCw,
  Settings2,
  Users,
  X,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { formatAgentRole } from '../../lib/agentLabels'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { Button } from '../../shared/ui/Button'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { columnLabel } from '../workflow/workflowApi'
import { AgentActivityLog, useClock } from './AgentActivityLog'
import { useAgentActivity } from './agentActivity'
import {
  formatAgentChoice,
  formatElapsed,
  formatEstimatedCost,
  formatTokensCompact,
  getTicketAgents,
  type TicketAgentRow,
  type TicketAgentsResponse,
  type TicketAgentsTotals,
  type TicketLeadSwitch,
} from './ticketAgentsApi'

const MONITOR_EVENTS = [
  'WorkflowChanged',
  'WorkflowTeamChanged',
  'WorkflowWaitingChanged',
  'SessionChanged',
  'SessionTurnCompleted',
  'AgentSummaryChanged',
] as const

interface StatusDisplay {
  label: string
  tone: ChipTone
  icon: LucideIcon
  spin?: boolean
}

function agentStatusDisplay(status: string): StatusDisplay {
  switch (status) {
    case 'running':
    case 'starting':
      return { label: 'Running', tone: 'running', icon: Loader2, spin: true }
    case 'queued':
      return { label: 'Queued', tone: 'neutral', icon: Hourglass }
    case 'awaitingApproval':
      return { label: 'Needs approval', tone: 'warning', icon: Hand }
    case 'succeeded':
    case 'completed':
      return { label: 'Done', tone: 'success', icon: CheckCircle2 }
    case 'failed':
    case 'rejected':
      return { label: 'Failed', tone: 'danger', icon: XCircle }
    case 'interrupted':
      return { label: 'Interrupted', tone: 'warning', icon: PauseCircle }
    case 'cancelled':
    case 'superseded':
      return { label: 'Stopped', tone: 'neutral', icon: Ban }
    case 'blocked':
      return { label: 'Blocked', tone: 'danger', icon: AlertTriangle }
    case 'idle':
      return { label: 'Idle', tone: 'neutral', icon: Clock }
    default:
      return { label: status, tone: 'neutral', icon: Clock }
  }
}

function switchStatusDisplay(status: string): StatusDisplay {
  switch (status) {
    case 'applied':
      return { label: 'Applied', tone: 'success', icon: CheckCircle2 }
    case 'failed':
      return { label: 'Failed', tone: 'danger', icon: XCircle }
    case 'pending':
      return { label: 'Pending', tone: 'running', icon: Loader2, spin: true }
    case 'replaced':
      return { label: 'Replaced', tone: 'neutral', icon: Ban }
    default:
      return { label: status, tone: 'neutral', icon: Clock }
  }
}

function isRunningStatus(status: string): boolean {
  return status === 'running' || status === 'starting' || status === 'queued' || status === 'awaitingApproval'
}

interface StepGroup {
  key: string
  stepLabel: string
  leads: TicketAgentRow[]
  children: Array<{
    agent: TicketAgentRow
    clarifications: TicketAgentRow[]
  }>
  orphanClarifications: TicketAgentRow[]
}

function groupAgentsByStep(agents: readonly TicketAgentRow[]): StepGroup[] {
  const groups: StepGroup[] = []
  const byKey = new Map<string, { rows: TicketAgentRow[]; stepLabel: string }>()

  for (const agent of agents) {
    const key = agent.stepRunId ?? `standalone:${agent.id}`
    let entry = byKey.get(key)

    if (!entry) {
      const stepLabel = agent.step ? columnLabel(agent.step) : formatAgentRole(agent.role)
      entry = { rows: [], stepLabel }
      byKey.set(key, entry)
    }

    entry.rows.push(agent)
  }

  for (const [key, entry] of byKey) {
    const leads: TicketAgentRow[] = []
    const workers: TicketAgentRow[] = []
    const clarificationsByPos = new Map<number, TicketAgentRow[]>()

    for (const row of entry.rows) {
      if (row.role === 'clarify') {
        const list = clarificationsByPos.get(row.position) ?? []
        list.push(row)
        clarificationsByPos.set(row.position, list)
      } else if (row.role === 'worker' || (row.role === 'reviewer' && row.position > 0)) {
        workers.push(row)
      } else {
        leads.push(row)
      }
    }

    const attachedPositions = new Set<number>()
    const children = workers.map((agent, index) => {
      // Attach clarifications to the first row of their worker position so each clarification renders once under its worker.
      const isFirstForPos = workers.findIndex((w) => w.position === agent.position) === index
      const clarifications = isFirstForPos ? (clarificationsByPos.get(agent.position) ?? []) : []

      if (isFirstForPos && clarifications.length > 0) {
        attachedPositions.add(agent.position)
      }

      return { agent, clarifications }
    })

    const orphanClarifications: TicketAgentRow[] = []
    for (const [pos, list] of clarificationsByPos) {
      if (!attachedPositions.has(pos)) {
        orphanClarifications.push(...list)
      }
    }

    groups.push({ key, stepLabel: entry.stepLabel, leads, children, orphanClarifications })
  }

  return groups
}

function ContextBar({ percent }: { percent: number }) {
  const clamped = Math.max(0, Math.min(100, Math.round(percent)))
  const fillClass = clamped >= 85 ? 'fill-danger' : clamped >= 65 ? 'fill-warning' : 'fill-primary'

  return (
    <span className="inline-flex items-center gap-1.5">
      <svg
        role="progressbar"
        aria-label="Context used"
        aria-valuemin={0}
        aria-valuemax={100}
        aria-valuenow={clamped}
        viewBox="0 0 100 6"
        preserveAspectRatio="none"
        className="h-1.5 w-14 shrink-0 overflow-hidden rounded-pill bg-muted"
      >
        <rect x="0" y="0" width={clamped} height="6" rx="3" className={fillClass} />
      </svg>
      <span className="font-mono text-code tabular-nums text-muted-foreground">{clamped}%</span>
    </span>
  )
}

function AgentRowButton({
  agent,
  selected,
  now,
  indented = false,
  nested = false,
  onSelect,
}: {
  agent: TicketAgentRow
  selected: boolean
  now: number
  indented?: boolean
  nested?: boolean
  onSelect: (id: string) => void
}) {
  const status = agentStatusDisplay(agent.status)
  const failed = agent.status === 'failed' || agent.status === 'rejected'
  const choiceLabel = formatAgentChoice({ provider: agent.provider, model: agent.model, effort: agent.effort })
  const elapsed = formatElapsed(agent.startedAt, agent.endedAt, now)

  return (
    <button
      type="button"
      aria-pressed={selected}
      onClick={() => onSelect(agent.id)}
      className={`flex w-full cursor-pointer flex-col gap-1.5 rounded-card border px-3 py-2 text-left transition-colors duration-150 ${
        selected
          ? 'border-primary bg-primary/8'
          : failed
            ? 'border-danger/35 bg-card hover:bg-muted/60'
            : 'border-border bg-card hover:bg-muted/60'
      }`}
    >
      <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
        {(indented || nested) && (
          <CornerDownRight aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
        )}
        <Chip tone={status.tone} icon={status.icon} spin={status.spin} className="h-6 px-2 text-meta">
          {status.label}
        </Chip>
        <span className="text-ui font-semibold text-foreground">{agent.label}</span>
        {agent.attempt > 1 && (
          <span className="rounded-pill bg-muted px-2 py-0.5 font-mono text-code text-muted-foreground">
            Attempt {agent.attempt}
          </span>
        )}
        {agent.taskTitle && (
          <span className="min-w-0 flex-1 break-words text-ui text-foreground">{agent.taskTitle}</span>
        )}
      </div>

      <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-meta text-muted-foreground">
        <span className="flex min-w-0 items-center gap-1.5 break-words">
          <AgentIcon provider={agent.provider} className="size-3.5 shrink-0" />
          {choiceLabel}
        </span>
        {agent.contextPercent !== null && <ContextBar percent={agent.contextPercent} />}
        {agent.totalTokens > 0 && (
          <span className="font-mono text-code tabular-nums">{formatTokensCompact(agent.totalTokens)} tok</span>
        )}
        {agent.estimatedCostUsd !== null && (
          <span className="font-mono text-code tabular-nums">{formatEstimatedCost(agent.estimatedCostUsd)}</span>
        )}
        <span className="ml-auto font-mono text-code tabular-nums">{elapsed}</span>
      </div>

      {failed && agent.detail && (
        <p className="break-words text-meta text-danger">{agent.detail}</p>
      )}
    </button>
  )
}

function SessionLiveLog({
  projectId,
  ticketId,
  agent,
  realtime,
}: {
  projectId: string
  ticketId: string
  agent: TicketAgentRow
  realtime: Realtime | null
}) {
  const activity = useAgentActivity({
    realtime,
    id: agent.sessionId,
    kind: 'session',
    projectId,
    ticketId,
  })
  const running = isRunningStatus(agent.status)

  if (!agent.sessionId) {
    return <p className="text-meta text-muted-foreground">No session log is recorded for this agent.</p>
  }

  if (running) {
    return (
      <AgentActivityLog
        activity={activity}
        startedAt={agent.startedAt}
        agent={formatAgentChoice({ provider: agent.provider, model: agent.model, effort: null })}
      />
    )
  }

  if (activity.items.length === 0) {
    return <p className="text-meta text-muted-foreground">No activity events recorded for this session.</p>
  }

  return (
    <ol
      role="log"
      aria-label="Session activity"
      tabIndex={0}
      className="flex max-h-64 flex-col gap-1 overflow-y-auto rounded-card border border-border bg-surface px-3 py-2"
    >
      {activity.items.map((item) => (
        <li key={item.id} className="flex items-start gap-2 text-meta">
          <span className="shrink-0 font-mono text-code tabular-nums text-muted-foreground">
            {formatElapsed(agent.startedAt, item.at, item.at)}
          </span>
          <span className="min-w-0 flex-1 break-words text-foreground">
            {item.label}
            {item.detail ? <span className="font-mono text-code text-muted-foreground"> {item.detail}</span> : null}
            {item.state === 'failed' ? <span className="text-danger"> · failed</span> : null}
          </span>
        </li>
      ))}
    </ol>
  )
}

function AgentDetailsCard({
  projectId,
  ticketId,
  agent,
  realtime,
  now,
  onClose,
}: {
  projectId: string
  ticketId: string
  agent: TicketAgentRow
  realtime: Realtime | null
  now: number
  onClose: () => void
}) {
  const status = agentStatusDisplay(agent.status)
  const failed = agent.status === 'failed' || agent.status === 'rejected'

  return (
    <section
      aria-label={`Details for ${agent.label}`}
      className="flex flex-col gap-3 rounded-card border border-border bg-card p-3.5"
    >
      <div className="flex flex-wrap items-start justify-between gap-2">
        <div className="flex min-w-0 flex-col gap-1">
          <div className="flex flex-wrap items-center gap-2">
            <Chip tone={status.tone} icon={status.icon} spin={status.spin} className="h-6 px-2 text-meta">
              {status.label}
            </Chip>
            <h3 className="text-ui font-semibold text-foreground">{agent.label}</h3>
            <span className="text-meta text-muted-foreground">{formatAgentRole(agent.role)}</span>
            {agent.attempt > 1 && <span className="font-mono text-code text-muted-foreground">Attempt {agent.attempt}</span>}
          </div>
          <p className="break-words text-meta text-muted-foreground">
            {formatAgentChoice({ provider: agent.provider, model: agent.model, effort: agent.effort })} ·{' '}
            {formatElapsed(agent.startedAt, agent.endedAt, now)}
          </p>
        </div>
        <Button variant="icon" aria-label="Close agent details" onClick={onClose} className="size-7 shrink-0">
          <X aria-hidden="true" className="size-4" />
        </Button>
      </div>

      {(agent.taskTitle || agent.taskInstructions) && (
        <div className="flex flex-col gap-1">
          <h4 className="text-meta font-semibold text-muted-foreground">Task</h4>
          {agent.taskTitle && <p className="break-words text-ui font-medium text-foreground">{agent.taskTitle}</p>}
          {agent.taskInstructions && (
            <p className="whitespace-pre-wrap break-words text-ui text-foreground">{agent.taskInstructions}</p>
          )}
        </div>
      )}

      {agent.paths.length > 0 && (
        <div className="flex flex-col gap-1">
          <h4 className="flex items-center gap-1.5 text-meta font-semibold text-muted-foreground">
            <FolderOpen aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Paths</span>
          </h4>
          <ul className="flex flex-wrap gap-1.5">
            {agent.paths.map((path) => (
              <li key={path} className="break-all rounded-control bg-muted px-2 py-0.5 font-mono text-code text-foreground">
                {path}
              </li>
            ))}
          </ul>
        </div>
      )}

      {agent.summary && (
        <div className="flex flex-col gap-1">
          <h4 className="text-meta font-semibold text-muted-foreground">Summary</h4>
          <p className="whitespace-pre-wrap break-words text-ui text-foreground">{agent.summary}</p>
        </div>
      )}

      {agent.changedFiles.length > 0 && (
        <div className="flex flex-col gap-1">
          <h4 className="flex items-center gap-1.5 text-meta font-semibold text-muted-foreground">
            <FileCode2 aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Changed files</span>
          </h4>
          <ul className="flex flex-col gap-0.5 font-mono text-code text-foreground">
            {agent.changedFiles.map((file) => (
              <li key={file} className="break-all">
                {file}
              </li>
            ))}
          </ul>
        </div>
      )}

      {agent.detail && (
        <div className="flex flex-col gap-1">
          <h4 className="text-meta font-semibold text-muted-foreground">{failed ? 'Error' : 'Detail'}</h4>
          <p className={`whitespace-pre-wrap break-words text-ui ${failed ? 'text-danger' : 'text-foreground'}`}>
            {agent.detail}
          </p>
        </div>
      )}

      <dl className="grid grid-cols-2 gap-x-4 gap-y-1.5 rounded-card bg-surface px-3 py-2 text-meta sm:grid-cols-4">
        <div>
          <dt className="text-muted-foreground">Input tokens</dt>
          <dd className="font-mono text-code tabular-nums text-foreground">{formatTokensCompact(agent.inputTokens)}</dd>
        </div>
        <div>
          <dt className="text-muted-foreground">Output tokens</dt>
          <dd className="font-mono text-code tabular-nums text-foreground">{formatTokensCompact(agent.outputTokens)}</dd>
        </div>
        <div>
          <dt className="text-muted-foreground">Cached tokens</dt>
          <dd className="font-mono text-code tabular-nums text-foreground">{formatTokensCompact(agent.cachedTokens)}</dd>
        </div>
        <div>
          <dt className="text-muted-foreground">Estimated API cost</dt>
          <dd className="font-mono text-code tabular-nums text-foreground">{formatEstimatedCost(agent.estimatedCostUsd)}</dd>
        </div>
        {agent.contextTokens !== null && agent.contextWindow !== null && (
          <div className="col-span-2 sm:col-span-4">
            <dt className="text-muted-foreground">Context</dt>
            <dd className="flex flex-wrap items-center gap-2 font-mono text-code tabular-nums text-foreground">
              <span>
                {formatTokensCompact(agent.contextTokens)} / {formatTokensCompact(agent.contextWindow)}
              </span>
              {agent.contextPercent !== null && <ContextBar percent={agent.contextPercent} />}
            </dd>
          </div>
        )}
      </dl>

      <div className="flex flex-col gap-1.5">
        <h4 className="text-meta font-semibold text-muted-foreground">Session log</h4>
        <SessionLiveLog projectId={projectId} ticketId={ticketId} agent={agent} realtime={realtime} />
      </div>
    </section>
  )
}

function formatSliceUsage(label: string, slice: TicketAgentsTotals | null): string {
  if (!slice) {
    return `${label}: —`
  }

  const parts = [`${formatTokensCompact(slice.totalTokens)} tok`]

  if (slice.estimatedCostUsd !== null) {
    parts.push(formatEstimatedCost(slice.estimatedCostUsd))
  }

  return `${label}: ${parts.join(' · ')}`
}

function ModelHistorySection({ switches }: { switches: readonly TicketLeadSwitch[] }) {
  if (switches.length === 0) {
    return null
  }

  return (
    <section aria-label="Model history" className="flex flex-col gap-2">
      <h3 className="text-meta font-semibold text-muted-foreground">Model history</h3>
      <ol className="flex flex-col gap-2">
        {switches.map((sw) => {
          const status = switchStatusDisplay(sw.status)
          return (
            <li key={sw.id} className="flex flex-col gap-1 rounded-card border border-border bg-card px-3 py-2 text-meta">
              <div className="flex flex-wrap items-center gap-2">
                <Chip tone={status.tone} icon={status.icon} spin={status.spin} className="h-6 px-2 text-meta">
                  {status.label}
                </Chip>
                <span className="inline-flex min-w-0 flex-wrap items-center gap-1 text-ui text-foreground">
                  <span>{formatAgentChoice(sw.from)}</span>
                  <ArrowRight aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                  <span className="font-medium">{formatAgentChoice(sw.to)}</span>
                </span>
                <time
                  className="ml-auto shrink-0 text-meta text-muted-foreground"
                  dateTime={new Date(sw.createdAt).toISOString()}
                >
                  {new Date(sw.createdAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}
                </time>
              </div>
              {sw.detail && (
                <p className={`break-words text-meta ${sw.status === 'failed' ? 'text-danger' : 'text-muted-foreground'}`}>
                  {sw.detail}
                </p>
              )}
              <div className="flex flex-wrap gap-x-4 gap-y-0.5 font-mono text-code text-muted-foreground">
                <span>{formatSliceUsage('Before', sw.usageBefore)}</span>
                <span>{formatSliceUsage('After', sw.usageAfter)}</span>
              </div>
            </li>
          )
        })}
      </ol>
    </section>
  )
}

export interface TicketAgentsPanelProps {
  projectId: string
  ticketId: string
  realtime: Realtime | null
}

/**
 * Monitors all agent sessions of a ticket's current revision: Lead -> workers/reviewers tree,
 * nested clarifications, failed attempts, live session logs, Lead model history, and totals.
 */
export function TicketAgentsPanel({ projectId, ticketId, realtime }: TicketAgentsPanelProps) {
  const [data, setData] = useState<TicketAgentsResponse | null>(null)
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const [selectedId, setSelectedId] = useState<string | null>(null)

  const load = useCallback(
    (signal?: AbortSignal) => {
      getTicketAgents(ticketId, signal)
        .then((next) => {
          setData(next)
          setError(null)
          setLoading(false)
        })
        .catch((e: unknown) => {
          if (signal?.aborted) {
            return
          }

          setError(apiErrorMessage(e, 'Could not load ticket agents.'))
          setLoading(false)
        })
    },
    [ticketId],
  )

  useEffect(() => {
    const controller = new AbortController()
    load(controller.signal)
    return () => controller.abort()
  }, [load])

  const handleRealtime = useCallback(
    (events?: EventEnvelope[]) => {
      if (!events || events.some((ev) => !ev.ticketId || ev.ticketId === ticketId)) {
        load()
      }
    },
    [load, ticketId],
  )

  useRealtimeEvents(realtime, MONITOR_EVENTS, projectId, handleRealtime)

  const hasRunning = Boolean(data?.agents.some((a) => isRunningStatus(a.status)))
  const now = useClock(hasRunning)

  const groups = useMemo(() => (data ? groupAgentsByStep(data.agents) : []), [data])
  const selectedAgent = useMemo(
    () => (selectedId && data ? (data.agents.find((a) => a.id === selectedId) ?? null) : null),
    [data, selectedId],
  )

  if (loading) {
    return (
      <div role="status" className="flex items-center gap-2 py-8 text-ui text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin text-running motion-reduce:animate-none" />
        <span>Loading agents…</span>
      </div>
    )
  }

  if (error) {
    return (
      <div role="alert" className="flex flex-col items-start gap-2.5 rounded-card border border-danger/40 bg-danger/10 p-3.5 text-ui text-danger">
        <p className="flex items-start gap-2">
          <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          <span>{error}</span>
        </p>
        <Button
          variant="secondary"
          onClick={() => {
            setLoading(true)
            load()
          }}
          className="h-8 px-3 text-meta"
        >
          <RefreshCw aria-hidden="true" className="size-3.5" />
          Try again
        </Button>
      </div>
    )
  }

  if (!data || (data.agents.length === 0 && data.switches.length === 0)) {
    return (
      <div className="flex flex-col items-center justify-center gap-1.5 rounded-card border border-border bg-surface px-4 py-8 text-center">
        <Users aria-hidden="true" className="size-5 text-muted-foreground" />
        <p className="text-ui font-medium text-foreground">No agents have run in this revision yet</p>
        <p className="max-w-sm text-meta text-muted-foreground">
          Lead, worker, reviewer and verification sessions will appear here as soon as a step starts.
        </p>
      </div>
    )
  }

  return (
    <div className="flex flex-col gap-4">
      {groups.length > 0 && (
        <div className="flex flex-col gap-3" aria-label="Ticket agent runs">
          {groups.map((group) => (
            <section key={group.key} aria-label={group.stepLabel} className="flex flex-col gap-2">
              <h3 className="text-meta font-semibold text-muted-foreground">{group.stepLabel}</h3>

              <div className="flex flex-col gap-1.5">
                {group.leads.map((lead) => (
                  <AgentRowButton
                    key={lead.id}
                    agent={lead}
                    selected={selectedId === lead.id}
                    now={now}
                    onSelect={(id) => setSelectedId((prev) => (prev === id ? null : id))}
                  />
                ))}

                {group.children.length > 0 && (
                  <div className="flex flex-col gap-1.5 pl-4">
                    {group.children.map(({ agent, clarifications }) => (
                      <div key={agent.id} className="flex flex-col gap-1.5">
                        <AgentRowButton
                          agent={agent}
                          selected={selectedId === agent.id}
                          now={now}
                          indented
                          onSelect={(id) => setSelectedId((prev) => (prev === id ? null : id))}
                        />
                        {clarifications.length > 0 && (
                          <div className="flex flex-col gap-1.5 pl-4">
                            {clarifications.map((clarify) => (
                              <AgentRowButton
                                key={clarify.id}
                                agent={clarify}
                                selected={selectedId === clarify.id}
                                now={now}
                                nested
                                onSelect={(id) => setSelectedId((prev) => (prev === id ? null : id))}
                              />
                            ))}
                          </div>
                        )}
                      </div>
                    ))}
                  </div>
                )}

                {group.orphanClarifications.map((clarify) => (
                  <div key={clarify.id} className="pl-4">
                    <AgentRowButton
                      agent={clarify}
                      selected={selectedId === clarify.id}
                      now={now}
                      nested
                      onSelect={(id) => setSelectedId((prev) => (prev === id ? null : id))}
                    />
                  </div>
                ))}
              </div>
            </section>
          ))}
        </div>
      )}

      {selectedAgent && (
        <AgentDetailsCard
          projectId={projectId}
          ticketId={ticketId}
          agent={selectedAgent}
          realtime={realtime}
          now={now}
          onClose={() => setSelectedId(null)}
        />
      )}

      <ModelHistorySection switches={data.switches} />

      <footer
        aria-label="Agent totals"
        className="flex flex-wrap items-center justify-between gap-x-4 gap-y-2 rounded-card border border-border bg-surface px-3.5 py-2.5 text-meta"
      >
        <div className="flex flex-wrap items-center gap-x-4 gap-y-1">
          <span>
            <strong className="font-mono text-code tabular-nums text-foreground">{data.totals.sessions}</strong>{' '}
            <span className="text-muted-foreground">{data.totals.sessions === 1 ? 'session' : 'sessions'}</span>
          </span>
          {data.workers.limit > 0 && (
            <span className="font-mono text-code tabular-nums text-foreground">
              Workers {data.workers.used}/{data.workers.limit}
            </span>
          )}
          <span className="font-mono text-code tabular-nums text-foreground">
            {formatTokensCompact(data.totals.totalTokens)} tok
          </span>
          <span className="text-muted-foreground">
            In {formatTokensCompact(data.totals.inputTokens)} · Out {formatTokensCompact(data.totals.outputTokens)} · Cached{' '}
            {formatTokensCompact(data.totals.cachedTokens)}
          </span>
        </div>
        <div className="flex items-center gap-1.5">
          <span className="text-muted-foreground">Estimated API cost</span>
          <span className="font-mono text-code font-semibold tabular-nums text-foreground">
            {formatEstimatedCost(data.totals.estimatedCostUsd)}
          </span>
        </div>
      </footer>
    </div>
  )
}

export interface TicketAgentsMonitorDialogProps {
  open: boolean
  projectId: string
  ticketId: string
  realtime: Realtime | null
  canConfigure: boolean
  onConfigure: () => void
  onClose: () => void
}

/** Modal drawer opened from the Ticket Workspace to inspect running/past agents and jump to team configuration. */
export function TicketAgentsMonitorDialog({
  open,
  projectId,
  ticketId,
  realtime,
  canConfigure,
  onConfigure,
  onClose,
}: TicketAgentsMonitorDialogProps) {
  const titleId = useId()
  const { dialogRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open, onCancel: onClose })

  if (!open) {
    return null
  }

  return createPortal(
    <div
      className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-3 backdrop-blur-[1px] sm:p-4"
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) {
          onClose()
        }
      }}
    >
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="flex max-h-[90vh] w-full max-w-4xl flex-col gap-4 overflow-y-auto rounded-dialog border border-border bg-background p-4 shadow-card-drag focus:outline-none sm:p-5"
      >
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-2">
            <Users aria-hidden="true" className="size-5 shrink-0 text-primary" />
            <h2 id={titleId} className="font-serif text-title font-medium leading-snug text-foreground">
              Agents
            </h2>
          </div>
          <div className="flex items-center gap-1.5">
            {canConfigure && (
              <Button variant="secondary" onClick={onConfigure} className="h-8 px-3 text-meta">
                <Settings2 aria-hidden="true" className="size-3.5" />
                Configure…
              </Button>
            )}
            <Button variant="icon" aria-label="Close agents panel" onClick={onClose} className="size-8 shrink-0">
              <X aria-hidden="true" className="size-4" />
            </Button>
          </div>
        </div>

        <TicketAgentsPanel projectId={projectId} ticketId={ticketId} realtime={realtime} />
      </section>
    </div>,
    document.body,
  )
}
