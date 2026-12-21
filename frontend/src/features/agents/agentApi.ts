import { api } from '../../lib/api'
import type { ProviderKind } from '../providers/providerApi'
import type { WorkflowCard } from '../workflow/workflowApi'

export type AgentSummaryStatus =
  | 'running'
  | 'waiting'
  | 'needs_user'
  | 'paused_terminal'
  | 'completed'
  | 'failed'
  | 'cancelled'
  | 'interrupted'

export interface AgentTokenUsage {
  inputTokens?: number | null
  outputTokens?: number | null
  cacheReadInputTokens?: number | null
  cacheCreationInputTokens?: number | null
  totalTokens?: number | null
  contextWindow?: number | null
  reportedCostUsd?: number | null
}

export interface AgentSummary {
  ticketId: string
  projectId: string
  status: AgentSummaryStatus
  provider: ProviderKind | null
  model: string | null
  effort: string | null
  lastLine: string | null
  contextPercent: number | null
  needsUser: boolean
  needsUserReason: string | null
  updatedAt: number
  codeProvider?: ProviderKind | null
  codeModel?: string | null
  codeEffort?: string | null
  reviewProvider?: ProviderKind | null
  reviewModel?: string | null
  reviewEffort?: string | null
  activeRole?: 'code' | 'review' | null
  isTerminalPaused?: boolean
  source?: 'terminal' | 'session' | null
  sessionId?: string | null
  terminalId?: string | null
  tokenUsage?: AgentTokenUsage | null
}

const PROVIDER_DISPLAY: Record<string, string> = {
  claudeCode: 'Claude Code',
  codex: 'Codex',
  geminiCli: 'Gemini CLI',
}

export function listAgentSummaries(projectId: string): Promise<AgentSummary[]> {
  return api<AgentSummary[]>(`/api/projects/${encodeURIComponent(projectId)}/agents`)
}

function providerDisplayName(provider: ProviderKind | string | null | undefined): string | null {
  if (!provider) {
    return null
  }

  return PROVIDER_DISPLAY[provider] ?? provider
}

export function formatShortModel(model: string | null | undefined): string | null {
  if (!model) {
    return null
  }

  const trimmed = model.trim()
  if (!trimmed) {
    return null
  }

  // Turn e.g. "claude-sonnet-5-5" or "claude-opus-4-6-20260101" into concise "Sonnet 5.5" / "Opus 4.6".
  const claudeMatch = /^claude-(opus|sonnet|haiku)(?:-(\d+)(?:-(\d+))?)?(?:-\d{8})?(?:\[1m\])?$/i.exec(trimmed)
  if (claudeMatch) {
    const family = capitalize(claudeMatch[1] ?? '')
    const major = claudeMatch[2]
    const minor = claudeMatch[3]
    if (major && minor) {
      return `${family} ${major}.${minor}`
    }

    if (major) {
      return `${family} ${major}`
    }

    return family
  }

  if (/^(opus|sonnet|haiku)$/i.test(trimmed)) {
    return capitalize(trimmed)
  }

  return trimmed
}

function formatEffortLabel(effort: string | null | undefined): string | null {
  if (!effort) {
    return null
  }

  const trimmed = effort.trim()
  if (!trimmed) {
    return null
  }

  return capitalize(trimmed)
}

/**
 * Formats the card footer agent label:
 * - Single agent: `Claude Code · Opus 5.5 · High`
 * - Dual agent (when code agent and review agent differ): `Claude Code · Sonnet → Codex review`
 */
export function formatAgentFooter(summary: AgentSummary, workflow?: WorkflowCard | null): string | null {
  const codeProvider = summary.codeProvider ?? workflow?.codeProvider ?? (summary.activeRole !== 'review' ? summary.provider : null)
  const reviewProvider = summary.reviewProvider ?? workflow?.reviewProvider ?? (summary.activeRole === 'review' ? summary.provider : null)
  const codeModel = summary.codeModel ?? workflow?.codeModel ?? (summary.activeRole !== 'review' ? summary.model : null)
  const codeEffort = summary.codeEffort ?? workflow?.codeEffort ?? (summary.activeRole !== 'review' ? summary.effort : null)
  const reviewModel = summary.reviewModel ?? workflow?.reviewModel ?? (summary.activeRole === 'review' ? summary.model : null)
  const reviewEffort = summary.reviewEffort ?? workflow?.reviewEffort ?? (summary.activeRole === 'review' ? summary.effort : null)

  const providersDiffer = Boolean(codeProvider && reviewProvider && codeProvider !== reviewProvider)
  const modelsDifferOnSameProvider = Boolean(
    codeProvider &&
      reviewProvider &&
      codeProvider === reviewProvider &&
      codeModel &&
      reviewModel &&
      codeModel.toLowerCase() !== reviewModel.toLowerCase(),
  )

  if (providersDiffer) {
    const leftParts = [providerDisplayName(codeProvider), formatShortModel(codeModel)].filter((v): v is string => Boolean(v))
    const reviewLabel = providerDisplayName(reviewProvider)
    if (leftParts.length > 0 && reviewLabel) {
      return `${leftParts.join(' · ')} → ${reviewLabel} review`
    }
  }

  if (modelsDifferOnSameProvider) {
    const leftParts = [providerDisplayName(codeProvider), formatShortModel(codeModel)].filter((v): v is string => Boolean(v))
    const reviewShort = formatShortModel(reviewModel)
    if (leftParts.length > 0 && reviewShort) {
      return `${leftParts.join(' · ')} → ${reviewShort} review`
    }
  }

  const activeProvider = summary.provider ?? codeProvider ?? reviewProvider
  const activeModel = summary.model ?? (summary.activeRole === 'review' ? reviewModel : codeModel)
  const activeEffort = summary.effort ?? (summary.activeRole === 'review' ? reviewEffort : codeEffort)
  const parts = [providerDisplayName(activeProvider), formatShortModel(activeModel), formatEffortLabel(activeEffort)].filter(
    (v): v is string => Boolean(v),
  )

  if (parts.length === 0) {
    return null
  }

  if (summary.activeRole === 'review' && !providersDiffer) {
    return `${parts.join(' · ')} review`
  }

  return parts.join(' · ')
}

function capitalize(value: string): string {
  if (!value) {
    return value
  }

  return value.charAt(0).toUpperCase() + value.slice(1).toLowerCase()
}
