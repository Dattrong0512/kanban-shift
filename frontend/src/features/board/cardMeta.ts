import { ChevronsUp, ChevronUp, type LucideIcon } from 'lucide-react'
import { t as defaultT, type TranslationKey } from '../../lib/i18n'
import type { TranslateFn } from '../../lib/useLanguage'
import type { ChipTone } from '../../shared/ui/Chip'
import type { AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import {
  COLUMNS,
  normalizeColumn,
  notVerified,
  type Column,
  type DeliveryStatus,
  type ReviewResult,
  type Substate,
  type TestResult,
  type WorkflowCard,
  type WorkflowReason,
} from '../workflow/workflowApi'

export interface CardStatus {
  tone: ChipTone
  label: string
  /** The agent is working on it now. */
  live?: boolean
  icon: StatusIconKind
}

export type StatusIconKind =
  | 'running'
  | 'waiting'
  | 'needsUser'
  | 'blocked'
  | 'interrupted'
  | 'success'
  | 'idle'
  | 'committed'
  | 'pushed'
  | 'uncommitted'

export type PreferredTab = 'plan' | 'test' | 'changes' | 'ticket'

const PROVIDER_LABEL: Record<string, string> = {
  claudeCode: 'Claude',
  codex: 'Codex',
  geminiCli: 'Gemini CLI',
}

const COLUMN_LABEL_KEYS: Record<Column, TranslationKey> = {
  backlog: 'board.column.backlog',
  explain: 'board.column.explain',
  plan: 'board.column.plan',
  implement: 'board.column.implement',
  testing: 'board.column.testing',
  codeReview: 'board.column.codeReview',
  done: 'board.column.done',
}

const REASON_LABEL_KEYS: Record<WorkflowReason, TranslationKey> = {
  approveImplementation: 'board.reason.approveImplementation',
  branch_changed: 'board.reason.branch_changed',
  hookFailed: 'board.reason.hookFailed',
  confirmAc: 'board.reason.confirmAc',
  manualChanges: 'board.reason.manualChanges',
  invalidStructuredOutput: 'board.reason.invalidStructuredOutput',
  retryBudgetExhausted: 'board.reason.retryBudgetExhausted',
  stepFailed: 'board.reason.stepFailed',
  providerUnavailable: 'board.reason.providerUnavailable',
  authExpired: 'board.reason.authExpired',
  rateLimited: 'board.reason.rateLimited',
  providerPolicy: 'board.reason.providerPolicy',
  ticketBusy: 'board.reason.ticketBusy',
  noVerificationCommands: 'board.reason.noVerificationCommands',
  verificationError: 'board.reason.verificationError',
  verificationStale: 'board.reason.verificationStale',
  testsFailed: 'board.reason.testsFailed',
  testEvidenceStale: 'board.reason.testEvidenceStale',
  reviewInvalid: 'board.reason.reviewInvalid',
  reviewerFailed: 'board.reason.reviewerFailed',
  reviewQuestion: 'board.reason.reviewQuestion',
  ticketChanged: 'board.reason.ticketChanged',
  cancelled: 'board.reason.cancelled',
  appRestarted: 'board.reason.appRestarted',
  testProtection: 'board.reason.testProtection',
  testOutdated: 'board.reason.testOutdated',
  testCauseUnknown: 'board.reason.testCauseUnknown',
  testEnvironment: 'board.reason.testEnvironment',
  pausedForChat: 'board.reason.pausedForChat',
  formalRunning: 'board.reason.formalRunning',
  formalDecision: 'board.reason.formalDecision',
}

const DELIVERY_META: Record<DeliveryStatus, { tone: ChipTone; key: TranslationKey; icon: StatusIconKind }> = {
  uncommitted: { tone: 'warning', key: 'board.delivery.uncommitted', icon: 'uncommitted' },
  committed: { tone: 'neutral', key: 'board.delivery.committed', icon: 'committed' },
  pushed: { tone: 'success', key: 'board.delivery.pushed', icon: 'pushed' },
}

const REVIEW_LABEL_KEYS: Record<ReviewResult['effective'], TranslationKey> = {
  passed: 'board.review.passed',
  rejected: 'board.review.rejected',
  invalid: 'board.review.invalid',
  stale: 'board.review.stale',
}

const TEST_LABEL_KEYS: Record<TestResult['status'], TranslationKey> = {
  running: 'board.test.running',
  passed: 'board.test.passed',
  failed: 'board.test.failed',
  blocked: 'board.test.blocked',
  aborted: 'board.test.aborted',
  stale: 'board.test.stale',
}

const SUBSTATE_ACCESSIBLE_KEYS: Record<Substate, TranslationKey> = {
  idle: 'board.substateAccessible.idle',
  running: 'board.substateAccessible.running',
  awaitingUser: 'board.substateAccessible.awaitingUser',
  blocked: 'board.substateAccessible.blocked',
  interrupted: 'board.substateAccessible.interrupted',
}

const SUBSTATE_TITLE_KEYS: Record<Substate, TranslationKey> = {
  idle: 'board.status.idle',
  running: 'board.status.running',
  awaitingUser: 'board.status.needsYou',
  blocked: 'board.status.blocked',
  interrupted: 'board.status.interrupted',
}

const RAW_STATE_LABEL_KEYS: Record<string, TranslationKey> = {
  needs_user: 'board.status.needsYou',
  awaitingUser: 'board.status.needsYou',
  paused_terminal: 'board.status.pausedTerminal',
  blocked: 'board.status.blocked',
  interrupted: 'board.status.interrupted',
  running: 'board.status.running',
  waiting: 'board.status.waiting',
  failed: 'board.status.failed',
}

export function localizedColumnLabel(column: Column | string, t: TranslateFn = defaultT): string {
  const normalized = normalizeColumn(column)
  return t(COLUMN_LABEL_KEYS[normalized])
}

export function localizedReviewLabel(status: ReviewResult['effective'], t: TranslateFn = defaultT): string {
  const key = REVIEW_LABEL_KEYS[status]
  return key ? t(key) : status
}

export function localizedTestLabel(status: TestResult['status'], t: TranslateFn = defaultT): string {
  const key = TEST_LABEL_KEYS[status]
  return key ? t(key) : status
}

export function providerLabel(provider: string | null | undefined): string | null {
  return provider ? (PROVIDER_LABEL[provider] ?? provider) : null
}

function isWorkflowReason(value: string): value is WorkflowReason {
  return Object.prototype.hasOwnProperty.call(REASON_LABEL_KEYS, value)
}

export function resolveReason(
  reason: WorkflowReason | null | undefined,
  signInRestored = false,
  t: TranslateFn = defaultT,
): string | null {
  if (!reason) {
    return null
  }

  if (reason === 'authExpired' && signInRestored) {
    return t('board.status.signedInRetry')
  }

  const key = REASON_LABEL_KEYS[reason]
  return key ? t(key) : null
}

/** Maps raw enum values that can arrive on agentSummary.needsUserReason to readable localized text. */
export function resolveNeedsUserReason(
  rawReason: string | null | undefined,
  signInRestored = false,
  t: TranslateFn = defaultT,
): string | null {
  if (!rawReason) {
    return null
  }

  const trimmed = rawReason.trim()
  if (!trimmed) {
    return null
  }

  if (isWorkflowReason(trimmed)) {
    return resolveReason(trimmed, signInRestored, t)
  }

  const stateKey = RAW_STATE_LABEL_KEYS[trimmed]
  if (stateKey) {
    return t(stateKey)
  }

  return trimmed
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

/** Single predicate for tickets currently waiting on a user decision or recovery. */
export function isNeedsYou(substate: string | null | undefined, agent: AgentSummary | null | undefined): boolean {
  return (
    substate === 'awaitingUser' ||
    substate === 'blocked' ||
    substate === 'interrupted' ||
    Boolean(agent?.needsUser || agent?.status === 'needs_user')
  )
}

/** Picks the most helpful workspace tab to open for a ticket's current state. */
export function resolvePreferredTab(
  column: Column,
  substate: Substate,
  reason: WorkflowReason | null | undefined,
): PreferredTab {
  if (
    reason === 'approveImplementation' ||
    reason === 'confirmAc' ||
    reason === 'reviewQuestion' ||
    column === 'explain' ||
    column === 'plan'
  ) {
    return 'plan'
  }

  if (
    reason === 'testsFailed' ||
    reason === 'testEvidenceStale' ||
    reason === 'verificationStale' ||
    reason === 'verificationError' ||
    reason === 'noVerificationCommands' ||
    reason === 'testProtection' ||
    reason === 'testOutdated' ||
    reason === 'testCauseUnknown' ||
    reason === 'testEnvironment' ||
    reason === 'formalDecision' ||
    reason === 'formalRunning' ||
    column === 'testing'
  ) {
    return 'test'
  }

  if (column === 'implement' || column === 'codeReview' || column === 'done') {
    return 'changes'
  }

  return substate === 'awaitingUser' ? 'plan' : 'ticket'
}

/** Concise actionable next step shown on compact board cards and quick view. */
export function resolveNextStep(
  column: Column,
  substate: Substate,
  workflow: WorkflowCard | null,
  agent: AgentSummary | null,
  t: TranslateFn = defaultT,
): string {
  const effectiveReason =
    workflow?.reason ??
    (agent?.needsUserReason && isWorkflowReason(agent.needsUserReason) ? agent.needsUserReason : null)

  if (agent?.needsUser || agent?.status === 'needs_user') {
    if (effectiveReason === 'approveImplementation') {
      return t('board.next.approvePlan')
    }

    if (effectiveReason === 'reviewQuestion') {
      return t('board.next.answerQuestion')
    }

    return t('board.next.reviewReply')
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    return t('board.next.returnFromTerminal')
  }

  const reason = effectiveReason

  if (substate === 'awaitingUser') {
    switch (reason) {
      case 'approveImplementation':
        return t('board.next.approvePlan')
      case 'confirmAc':
        return t('board.next.confirmAc')
      case 'reviewQuestion':
        return t('board.next.answerQuestion')
      case 'formalDecision':
        return t('board.next.decideRules')
      case 'testProtection':
        return t('board.next.reviewTestDiff')
      case 'ticketChanged':
        return t('board.next.checkTicketUpdate')
      default:
        return t('board.next.reviewReply')
    }
  }

  if (substate === 'blocked') {
    if (reason === 'authExpired') {
      return workflow?.signInRestored ? t('board.next.retryStep') : t('board.next.signInAgain')
    }

    if (reason === 'testsFailed' || reason === 'testEvidenceStale' || reason === 'verificationStale') {
      return t('board.next.rerunTests')
    }

    if (reason === 'noVerificationCommands' || reason === 'testEnvironment') {
      return t('board.next.checkTestSetup')
    }

    if (reason === 'manualChanges' || reason === 'branch_changed') {
      return t('board.next.checkChanges')
    }

    if (reason === 'rateLimited') {
      return t('board.next.waitOrSwitchModel')
    }

    return t('board.next.unblockStep')
  }

  if (substate === 'interrupted') {
    return t('board.next.resumeStep')
  }

  if (substate === 'running') {
    return workflow?.waiting ? t('board.next.waitForWorkspace') : t('board.next.monitorProgress')
  }

  if (agent?.status === 'failed') {
    return t('board.next.inspectFailure')
  }

  if (column === 'done') {
    if (notVerified(workflow?.skippedSteps)) {
      return t('board.next.verifyTests')
    }

    if (workflow?.delivery === 'uncommitted') {
      return t('board.next.commitChanges')
    }

    if (workflow?.delivery === 'committed') {
      return t('board.next.pushBranch')
    }

    return t('board.next.ready')
  }

  switch (column) {
    case 'backlog':
      return workflow?.codeProvider ? t('board.next.startExplain') : t('board.next.startTicket')
    case 'explain':
      return t('board.next.runExplain')
    case 'plan':
      return t('board.next.openPlan')
    case 'implement':
      return t('board.next.runImplement')
    case 'testing':
      return t('board.next.runTests')
    case 'codeReview':
      return reason === 'formalRunning' ? t('board.next.checkingRules') : t('board.next.runReview')
  }
}

/** The one status a card shows. Error details stay in the ticket, not on the board. */
export function resolveCardStatus(
  column: Column,
  substate: Substate,
  workflow: WorkflowCard | null,
  reasonLabel: string | null,
  agent: AgentSummary | null,
  t: TranslateFn = defaultT,
): CardStatus | null {
  if (agent?.needsUser || agent?.status === 'needs_user') {
    const resolvedNeeds = resolveNeedsUserReason(agent.needsUserReason, Boolean(workflow?.signInRestored), t)
    return { tone: 'warning', label: resolvedNeeds || reasonLabel || t('board.status.needsYou'), icon: 'needsUser' }
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    return { tone: 'warning', label: t('board.status.pausedTerminal'), icon: 'interrupted' }
  }

  if (substate === 'running') {
    return workflow?.waiting
      ? { tone: 'neutral', label: t('board.status.waiting'), icon: 'waiting' }
      : { tone: 'running', label: t('board.status.running'), live: true, icon: 'running' }
  }

  if (substate === 'blocked') {
    return { tone: 'danger', label: reasonLabel ?? t('board.status.blocked'), icon: 'blocked' }
  }

  if (substate === 'awaitingUser') {
    return { tone: 'warning', label: reasonLabel ?? t('board.status.needsYou'), icon: 'needsUser' }
  }

  if (substate === 'interrupted') {
    return { tone: 'warning', label: reasonLabel ?? t('board.status.interrupted'), icon: 'interrupted' }
  }

  if (agent?.status === 'running') {
    return { tone: 'running', label: t('board.status.running'), live: true, icon: 'running' }
  }

  if (column === 'done') {
    if (notVerified(workflow?.skippedSteps)) {
      return { tone: 'warning', label: t('board.status.notVerified'), icon: 'blocked' }
    }

    if (!workflow?.delivery) {
      return null
    }

    const delivery = DELIVERY_META[workflow.delivery]
    return { tone: delivery.tone, label: t(delivery.key), icon: delivery.icon }
  }

  if (column === 'codeReview' && substate === 'idle' && workflow?.reason === 'formalRunning') {
    return { tone: 'running', label: reasonLabel ?? t('board.reason.formalRunning'), live: true, icon: 'running' }
  }

  if (reasonLabel) {
    return { tone: 'neutral', label: reasonLabel, icon: 'idle' }
  }

  if (agent?.status === 'failed') {
    return { tone: 'danger', label: t('board.status.failed'), icon: 'blocked' }
  }

  // A Backlog ticket that nobody set up yet has no status to show.
  return column !== 'backlog' || agent || workflow?.codeProvider
    ? { tone: 'neutral', label: t('board.status.idle'), icon: 'idle' }
    : null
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

export function relativeTimeCompact(at: number, now = Date.now(), t: TranslateFn = defaultT): string {
  if (!Number.isFinite(at) || at <= 0) {
    return ''
  }

  const s = Math.max(0, Math.round((now - at) / 1000))
  if (s < 60) {
    return t('board.age.now')
  }

  const m = Math.round(s / 60)
  if (m < 60) {
    return t('board.age.minutes', { count: m })
  }

  const h = Math.round(m / 60)
  if (h < 48) {
    return t('board.age.hours', { count: h })
  }

  return t('board.age.days', { count: Math.round(h / 24) })
}

/** Full screen-reader context kept off the calm card surface. */
export function buildCardAriaLabel(
  ticket: TicketCard,
  workflow: WorkflowCard | null,
  column: Column,
  substate: Substate,
  reasonLabel: string | null,
  agent?: AgentSummary | null,
  t: TranslateFn = defaultT,
): string {
  const parts: string[] = [`${ticket.issueKey} ${ticket.title}`, localizedColumnLabel(column, t)]

  if (substate !== 'idle') {
    const statusText = workflow?.waiting && substate === 'running'
      ? t('board.status.waiting').toLowerCase()
      : t(SUBSTATE_ACCESSIBLE_KEYS[substate])
    parts.push(statusText)
  }

  if (substate === 'running' && workflow?.waitingDetail) {
    parts.push(workflow.waitingDetail)
  }

  if (reasonLabel) {
    parts.push(reasonLabel)
  }

  if (agent?.needsUser) {
    const needsText = resolveNeedsUserReason(agent.needsUserReason, Boolean(workflow?.signInRestored), t)
    if (needsText && needsText !== reasonLabel) {
      parts.push(needsText)
    } else if (!reasonLabel) {
      parts.push(t('board.status.needsYou'))
    }
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    parts.push(t('board.status.pausedTerminal'))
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
    parts.push(`code review ${localizedReviewLabel(workflow.lastCodeReview, t)}`)
  }

  if (workflow?.skippedSteps?.length) {
    parts.push(`skipped ${workflow.skippedSteps.map((col) => localizedColumnLabel(col, t)).join(' and ')}`)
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
  t: TranslateFn = defaultT,
): string {
  const versionSuffix = ticket.version > 1 ? ` (v${ticket.version})` : ''
  const lines: string[] = [`${ticket.issueKey} — ${ticket.title}${versionSuffix}`]

  const statusText = substate === 'running' && workflow?.waiting ? t('board.status.waiting') : t(SUBSTATE_TITLE_KEYS[substate])
  const statusDetail = substate === 'running' && workflow?.waitingDetail ? workflow.waitingDetail : reasonLabel
  if (substate !== 'idle' || statusDetail) {
    const detailPart = statusDetail ? ` — ${statusDetail}` : ''
    lines.push(`Column: ${localizedColumnLabel(column, t)} (${statusText}${detailPart})`)
  } else {
    lines.push(`Column: ${localizedColumnLabel(column, t)}`)
  }

  if (agent?.isTerminalPaused || agent?.status === 'paused_terminal') {
    lines.push(t('board.status.pausedTerminal'))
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
    lines.push(`Code review: ${localizedReviewLabel(workflow.lastCodeReview, t)}`)
  }

  if (workflow?.skippedSteps?.length) {
    lines.push(`Skipped: ${workflow.skippedSteps.map((col) => localizedColumnLabel(col, t)).join(', ')}`)
  }

  if (column === 'done' && workflow?.delivery) {
    const delivery = DELIVERY_META[workflow.delivery]
    lines.push(`Delivery: ${t(delivery.key)}`)
  }

  lines.push(`Updated: ${relativeTime(workflow?.updatedAt ?? ticket.lastActivityAt, now)}`)

  return lines.join('\n')
}
