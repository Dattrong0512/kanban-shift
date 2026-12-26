import { ChevronsUp, ChevronUp, type LucideIcon } from 'lucide-react'
import type { ChipTone } from '../../shared/ui/Chip'
import type { AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { COLUMNS, columnLabel, notVerified, type Column, type DeliveryStatus, type ReviewResult, type Substate, type WorkflowCard, type WorkflowReason } from '../workflow/workflowApi'

export interface CardStatus {
  tone: ChipTone
  label: string
  /** The agent is working on it now. */
  live?: boolean
}

const PROVIDER_LABEL: Record<string, string> = {
  claudeCode: 'Claude',
  codex: 'Codex',
  geminiCli: 'Gemini CLI',
}

const REASON_LABEL: Record<WorkflowReason, string> = {
  approveImplementation: 'Approve plan',
  branch_changed: 'Branch changed',
  hookFailed: 'Hook failed',
  confirmAc: 'Confirm AC',
  manualChanges: 'Manual changes',
  invalidStructuredOutput: 'Invalid agent output',
  retryBudgetExhausted: 'Retry limit reached',
  stepFailed: 'Step failed',
  providerUnavailable: 'Agent unavailable',
  authExpired: 'Sign-in expired',
  rateLimited: 'Usage limit',
  providerPolicy: 'Provider refused',
  ticketBusy: 'Session busy',
  noVerificationCommands: 'No test commands',
  verificationError: 'Tests could not run',
  verificationStale: 'Tests stale',
  testsFailed: 'Tests failed',
  testEvidenceStale: 'Tests out of date',
  reviewInvalid: 'Review invalid',
  reviewerFailed: 'Reviewer failed',
  reviewQuestion: 'Question for you',
  ticketChanged: 'Requirement changed',
  cancelled: 'Stopped',
  appRestarted: 'App restarted',
  testProtection: 'Tests changed',
  testOutdated: 'Test outdated',
  testCauseUnknown: 'Test cause unclear',
  testEnvironment: 'Test setup problem',
  pausedForChat: 'Paused for chat',
  formalRunning: 'Checking rules',
  formalDecision: 'Formal verification',
}

const DELIVERY_STATUS: Record<DeliveryStatus, CardStatus> = {
  uncommitted: { tone: 'warning', label: 'Uncommitted' },
  committed: { tone: 'neutral', label: 'Committed' },
  pushed: { tone: 'success', label: 'Pushed' },
}

const REVIEW_LABEL: Record<ReviewResult['effective'], string> = {
  passed: 'passed',
  rejected: 'changes requested',
  invalid: 'invalid',
  stale: 'stale',
}

const SUBSTATE_ACCESSIBLE: Record<Substate, string> = {
  idle: 'idle',
  running: 'running',
  awaitingUser: 'needs you',
  blocked: 'blocked',
  interrupted: 'interrupted',
}

const SUBSTATE_TITLE: Record<Substate, string> = {
  idle: 'Idle',
  running: 'Running',
  awaitingUser: 'Needs you',
  blocked: 'Blocked',
  interrupted: 'Interrupted',
}

export function providerLabel(provider: string | null | undefined): string | null {
  return provider ? (PROVIDER_LABEL[provider] ?? provider) : null
}

export function resolveReason(reason: WorkflowReason | null | undefined, signInRestored = false): string | null {
  if (!reason) {
    return null
  }

  return reason === 'authExpired' && signInRestored ? 'Signed in · Retry' : REASON_LABEL[reason] ?? null
}

/** Warm Paper board cards only surface High and Highest priorities visually. */
export function priorityIcon(priority: string | null): { icon: LucideIcon; tone: string } | null {
  switch ((priority ?? '').toLowerCase()) {
    case 'highest':
    case 'blocker':
    case 'critical':
      return { icon: ChevronsUp, tone: 'text-danger' }
    case 'high':
    case 'major':
      return { icon: ChevronUp, tone: 'text-warning' }
    default:
      return null
  }
}

/** The one status a card shows. Error details stay in the ticket, not on the board. */
export function resolveCardStatus(
  column: Column,
  substate: Substate,
  workflow: WorkflowCard | null,
  reasonLabel: string | null,
  agent: AgentSummary | null,
): CardStatus | null {
  if (agent?.needsUser || agent?.status === 'needs_user') {
    return { tone: 'warning', label: agent.needsUserReason || 'Needs you' }
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    return { tone: 'warning', label: 'Terminal open · workflow paused' }
  }

  if (substate === 'running') {
    return workflow?.waiting ? { tone: 'neutral', label: 'Waiting' } : { tone: 'running', label: 'Running', live: true }
  }

  if (substate === 'blocked') {
    return { tone: 'danger', label: reasonLabel ?? 'Blocked' }
  }

  if (substate === 'awaitingUser') {
    return { tone: 'warning', label: reasonLabel ?? 'Needs you' }
  }

  if (substate === 'interrupted') {
    return { tone: 'warning', label: reasonLabel ?? 'Interrupted' }
  }

  if (agent?.status === 'running') {
    return { tone: 'running', label: 'Running', live: true }
  }

  if (column === 'done') {
    if (notVerified(workflow?.skippedSteps)) {
      return { tone: 'warning', label: 'Not verified' }
    }

    return workflow?.delivery ? DELIVERY_STATUS[workflow.delivery] : null
  }

  if (column === 'codeReview' && substate === 'idle' && workflow?.reason === 'formalRunning') {
    return { tone: 'running', label: reasonLabel ?? 'Checking rules', live: true }
  }

  if (reasonLabel) {
    return { tone: 'neutral', label: reasonLabel }
  }

  if (agent?.status === 'failed') {
    return { tone: 'danger', label: 'Failed' }
  }

  // A Backlog ticket that nobody set up yet has no status to show.
  return column !== 'backlog' || agent || workflow?.codeProvider ? { tone: 'neutral', label: 'Idle' } : null
}

export function relativeTime(at: number, now = Date.now()): string {
  const s = Math.max(0, Math.round((now - at) / 1000))
  if (s < 60) {
    return 'just now'
  }

  const m = Math.round(s / 60)
  if (m < 60) {
    return `${m}m ago`
  }

  const h = Math.round(m / 60)
  if (h < 48) {
    return `${h}h ago`
  }

  return `${Math.round(h / 24)}d ago`
}

/** Full screen-reader context kept off the calm card surface. */
export function buildCardAriaLabel(
  ticket: TicketCard,
  workflow: WorkflowCard | null,
  column: Column,
  substate: Substate,
  reasonLabel: string | null,
  agent?: AgentSummary | null,
): string {
  const parts: string[] = [`${ticket.issueKey} ${ticket.title}`, columnLabel(column)]

  if (substate !== 'idle') {
    const statusText = workflow?.waiting && substate === 'running' ? 'waiting' : SUBSTATE_ACCESSIBLE[substate]
    parts.push(statusText)
  }

  if (substate === 'running' && workflow?.waitingDetail) {
    parts.push(workflow.waitingDetail)
  }

  if (reasonLabel) {
    parts.push(reasonLabel)
  }

  if (agent?.needsUser) {
    parts.push(agent.needsUserReason ?? 'Needs you')
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    parts.push('Terminal open · workflow paused')
  }

  if (agent?.contextPercent !== null && agent?.contextPercent !== undefined) {
    parts.push(`context ${agent.contextPercent}%`)
  }

  const provider = providerLabel(workflow?.codeProvider ?? agent?.provider)
  if (provider) {
    parts.push(`agent ${provider}`)
  }

  if (workflow?.branch) {
    parts.push(`branch ${workflow.branch}`)
  }

  if (workflow?.lastTest) {
    parts.push(`tests ${workflow.lastTest}`)
  }

  if (workflow?.lastCodeReview) {
    parts.push(`code review ${REVIEW_LABEL[workflow.lastCodeReview]}`)
  }

  if (workflow?.skippedSteps?.length) {
    parts.push(`skipped ${workflow.skippedSteps.map(columnLabel).join(' and ')}`)
  }

  if (column === 'done' && workflow?.delivery) {
    parts.push(`delivery ${workflow.delivery}`)
  }

  if (ticket.version > 1) {
    parts.push(`version ${ticket.version}`)
  }

  parts.push(ticket.acFound ? `${ticket.acCount} AC` : 'No AC')

  if (!workflow && ticket.jiraStatus) {
    parts.push(`Jira ${ticket.jiraStatus}`)
  }

  return parts.join(', ')
}

/** Secondary metadata moved out of the card visual body into its native tooltip. */
export function buildCardTooltip(
  ticket: TicketCard,
  workflow: WorkflowCard | null,
  column: Column,
  substate: Substate,
  reasonLabel: string | null,
  now = Date.now(),
  agent?: AgentSummary | null,
): string {
  const versionSuffix = ticket.version > 1 ? ` (v${ticket.version})` : ''
  const lines: string[] = [`${ticket.issueKey} — ${ticket.title}${versionSuffix}`]

  const statusText = substate === 'running' && workflow?.waiting ? 'Waiting' : SUBSTATE_TITLE[substate]
  const statusDetail = substate === 'running' && workflow?.waitingDetail ? workflow.waitingDetail : reasonLabel
  if (substate !== 'idle' || statusDetail) {
    const detailPart = statusDetail ? ` — ${statusDetail}` : ''
    lines.push(`Column: ${columnLabel(column)} (${statusText}${detailPart})`)
  } else {
    lines.push(`Column: ${columnLabel(column)}`)
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    lines.push('Terminal open · workflow paused')
  }

  if (agent?.lastLine) {
    lines.push(`Agent: ${agent.lastLine}`)
  }

  if (agent?.contextPercent !== null && agent?.contextPercent !== undefined) {
    lines.push(`Context: ${agent.contextPercent}%`)
  }

  const stepIndex = COLUMNS.findIndex((c) => c.id === column)
  if (stepIndex > 0) {
    lines.push(`Progress: Step ${stepIndex} of ${COLUMNS.length - 1}`)
  }

  if (ticket.priority) {
    lines.push(`Priority: ${ticket.priority}`)
  }

  const provider = providerLabel(workflow?.codeProvider)
  if (provider) {
    lines.push(`Agent: ${provider}`)
  }

  if (workflow?.branch) {
    lines.push(`Branch: ${workflow.branch}`)
  }

  if (ticket.jiraStatus) {
    lines.push(`Jira status: ${ticket.jiraStatus}`)
  }

  lines.push(`Acceptance criteria: ${ticket.acFound ? `${ticket.acCount} AC` : 'No AC'}`)

  if (workflow?.lastTest) {
    lines.push(`Tests: ${workflow.lastTest}`)
  }

  if (workflow?.lastCodeReview) {
    lines.push(`Code review: ${REVIEW_LABEL[workflow.lastCodeReview]}`)
  }

  if (workflow?.skippedSteps?.length) {
    lines.push(`Skipped: ${workflow.skippedSteps.map(columnLabel).join(', ')}`)
  }

  if (column === 'done' && workflow?.delivery) {
    lines.push(`Delivery: ${DELIVERY_STATUS[workflow.delivery].label}`)
  }

  lines.push(`Updated: ${relativeTime(workflow?.updatedAt ?? ticket.lastActivityAt, now)}`)

  return lines.join('\n')
}
