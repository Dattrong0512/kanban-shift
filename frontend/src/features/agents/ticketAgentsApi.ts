import { api } from '../../lib/api'
import { formatProviderScope } from '../../lib/agentLabels'
import type { ProviderKind } from '../providers/providerApi'
import type { AgentChoice, Column, TeamRun } from '../workflow/workflowApi'
import { formatShortModel } from './agentApi'

export interface TicketAgentRow {
  id: string
  stepRunId: string | null
  step: Column | null
  role: 'lead' | 'worker' | 'reviewer' | 'split' | 'clarify' | 'formal' | 'browserQa' | string
  position: number
  label: string
  taskTitle: string | null
  taskInstructions: string | null
  paths: string[]
  provider: ProviderKind
  model: string | null
  effort: string | null
  status: string
  attempt: number
  startedAt: number
  endedAt: number | null
  contextTokens: number | null
  contextWindow: number | null
  contextPercent: number | null
  inputTokens: number
  outputTokens: number
  cachedTokens: number
  totalTokens: number
  estimatedCostUsd: number | null
  sessionId: string | null
  summary: string | null
  changedFiles: string[]
  detail: string | null
}

export interface TicketAgentsTotals {
  sessions: number
  inputTokens: number
  outputTokens: number
  cachedTokens: number
  totalTokens: number
  estimatedCostUsd: number | null
}

export interface TicketWorkersCount {
  used: number
  limit: number
}

export interface TicketLeadSwitch {
  id: string
  from: AgentChoice
  to: AgentChoice
  status: 'pending' | 'applied' | 'failed' | 'replaced' | string
  detail: string | null
  createdAt: number
  settledAt: number | null
  usageBefore: TicketAgentsTotals | null
  usageAfter: TicketAgentsTotals | null
}

export interface TicketAgentsResponse {
  ticketId: string
  revision: number
  column: Column
  phase: TeamRun['phase']
  workers: TicketWorkersCount
  agents: TicketAgentRow[]
  totals: TicketAgentsTotals
  switches: TicketLeadSwitch[]
}

export const getTicketAgents = (ticketId: string, signal?: AbortSignal) =>
  api<TicketAgentsResponse>(`/api/tickets/${encodeURIComponent(ticketId)}/agents`, { signal })

/** Compact phase label and worker counter for the ticket step area while a team works. */
export function formatTeamPhaseSummary(teamRun: TeamRun): { phaseText: string; workersText: string | null } {
  const workers = teamRun.agents.filter((a) => a.role === 'worker' || a.role === 'reviewer')
  const latestByPosition = new Map<number, (typeof workers)[number]>()

  for (const agent of workers) {
    const prev = latestByPosition.get(agent.position)

    if (!prev || agent.attempt >= prev.attempt) {
      latestByPosition.set(agent.position, agent)
    }
  }

  const totalWorkers = latestByPosition.size
  const runningWorkers = [...latestByPosition.values()].filter((a) => a.status === 'running').length

  let phaseText: string

  switch (teamRun.phase) {
    case 'split':
      phaseText = 'Dividing the work'
      break
    case 'workers':
      phaseText = totalWorkers > 0 ? `${runningWorkers} of ${totalWorkers} workers running` : 'Workers running'
      break
    case 'integrate':
      phaseText = 'Merging'
      break
    case 'finish':
      phaseText = 'Finishing'
      break
    case 'review':
      phaseText = 'Reviewing'
      break
    case 'combine':
      phaseText = 'Combining'
      break
    default:
      phaseText = 'Working'
      break
  }

  const workersText = teamRun.maxWorkers > 0 ? `Workers ${totalWorkers}/${teamRun.maxWorkers}` : null
  return { phaseText, workersText }
}

export function formatTokensCompact(tokens: number): string {
  const safe = Math.max(0, Math.round(tokens))

  if (safe >= 1_000_000) {
    return `${(safe / 1_000_000).toFixed(safe >= 10_000_000 ? 0 : 1)}M`
  }

  if (safe >= 1_000) {
    return `${(safe / 1_000).toFixed(safe >= 100_000 ? 0 : 1)}k`
  }

  return String(safe)
}

export function formatEstimatedCost(usd: number | null | undefined): string {
  if (usd === null || usd === undefined || !Number.isFinite(usd)) {
    return '—'
  }

  if (usd === 0) {
    return '$0.00'
  }

  if (usd < 0.01) {
    return '<$0.01'
  }

  return `$${usd.toFixed(2)}`
}

export function formatElapsed(startedAt: number, endedAt: number | null, now: number): string {
  const end = endedAt ?? now
  const seconds = Math.max(0, Math.floor((end - startedAt) / 1000))

  if (seconds < 60) {
    return `${seconds}s`
  }

  const minutes = Math.floor(seconds / 60)
  const rem = seconds % 60

  if (minutes < 60) {
    return `${minutes}m ${String(rem).padStart(2, '0')}s`
  }

  const hours = Math.floor(minutes / 60)
  return `${hours}h ${minutes % 60}m`
}

export function formatEffort(effort: string | null | undefined): string | null {
  if (!effort) {
    return null
  }

  const normalized = effort.trim().toLowerCase()

  if (!normalized) {
    return null
  }

  if (normalized === 'xhigh') {
    return 'Extra High'
  }

  return normalized.charAt(0).toUpperCase() + normalized.slice(1)
}

export function formatAgentChoice(choice: Pick<AgentChoice, 'provider' | 'model' | 'effort'>): string {
  const parts = [
    formatProviderScope(null, choice.provider),
    formatShortModel(choice.model),
    formatEffort(choice.effort),
  ].filter((part): part is string => Boolean(part))

  return parts.join(' · ')
}
