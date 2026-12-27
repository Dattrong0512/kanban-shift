import { api, ApiError } from '../../lib/api'
import type { FileDiff } from '../git/gitApi'
import type { ProviderKind } from '../providers/providerApi'
import type { ApprovalMode } from '../agents/approvals'
import type { TerminalPermissionMode } from '../agents/terminalApi'

export type Column = 'backlog' | 'explain' | 'plan' | 'implement' | 'testing' | 'codeReview' | 'done'
export type Substate = 'idle' | 'running' | 'awaitingUser' | 'blocked' | 'interrupted'
export type WorkflowReason =
  | 'confirmAc' | 'manualChanges' | 'invalidStructuredOutput' | 'retryBudgetExhausted'
  | 'stepFailed' | 'providerUnavailable' | 'authExpired' | 'rateLimited' | 'providerPolicy'
  | 'ticketBusy' | 'noVerificationCommands' | 'verificationError' | 'verificationStale'
  | 'testsFailed' | 'testEvidenceStale' | 'reviewInvalid' | 'reviewQuestion' | 'ticketChanged'
  | 'cancelled' | 'appRestarted' | 'approveImplementation' | 'branch_changed' | 'hookFailed'
  | 'testProtection' | 'testOutdated' | 'testCauseUnknown' | 'testEnvironment' | 'reviewerFailed'
  | 'formalRunning' | 'formalDecision' | 'pausedForChat'
export type WorkspaceMode = 'worktree' | 'localBranch'
export type WorkflowAction = 'start' | 'startPlan' | 'cancel' | 'retry' | 'approveImplementation' | 'continue' | 'confirmAc' | 'runStep' | 'runTests' | 'changeCode' | 'changeScope' | 'answer' | 'approveTestChanges' | 'fixTests' | 'waiveFormal' | 'resume'

export const COLUMNS: { id: Column; label: string }[] = [
  { id: 'backlog', label: 'Backlog' },
  { id: 'explain', label: 'Explain' },
  { id: 'plan', label: 'Plan' },
  { id: 'implement', label: 'Implement' },
  { id: 'testing', label: 'Testing' },
  { id: 'codeReview', label: 'Code Review' },
  { id: 'done', label: 'Done' },
]

/** Maps legacy saved or stale column values (such as removed `planReview`) onto a valid column. */
export function normalizeColumn(column: string | null | undefined): Column {
  if (column === 'planReview') {
    return 'plan'
  }

  if (column && COLUMNS.some((entry) => entry.id === column)) {
    return column as Column
  }

  return 'backlog'
}

export const columnLabel = (c: Column | string) => {
  const normalized = normalizeColumn(c)
  return COLUMNS.find((x) => x.id === normalized)?.label ?? c
}

export interface StepRun {
  id: string
  step: Column
  attempt: number
  revision: number
  ticketVersion: number
  planVersion: number | null
  status: string
  sessionId: string | null
  note: string | null
  outcomeCode: string | null
  outcomeDetail: string | null
  startedAt: number
  endedAt: number | null
  /** Plan/Implement: findings to answer. Reviews: findings re-checked, with the producer's response. */
  openFindings: FindingThread[]
  findingResponses: FindingResponse[]
}

/** The user's own text that started a step. */
export interface UserRequest {
  stepRunId: string
  action: 'changeCode' | 'changeScope' | 'drag'
  text: string
  at: number
}

/** D11 review dialogue: the producer's answer to one finding. */
interface FindingResponse {
  id: string
  status: 'fixed' | 'wont_fix'
  note: string
}

export interface FindingThread {
  finding: ReviewFinding
  response: FindingResponse | null
}

/** The reviewer's re-check of an earlier finding. */
export interface FindingFollowup {
  id: string
  status: 'resolved' | 'still_open' | 'accepted'
  note: string
  severity: ReviewFinding['severity']
  title: string
  detail: string
  file: string | null
  line: number | null
}

/** Something only the user can decide: a reviewer question, or the agents disagreeing on a finding. */
export interface ReviewQuestion {
  id: string
  kind: 'question' | 'disagreement'
  text: string
  /** Missing on reviews from servers before 0.10: free text. */
  format?: 'text' | 'yesNo' | 'single' | 'multiple' | 'select'
  options?: QuestionOption[]
  /** The user may write their own answer instead of, or next to, the options. */
  allowOther?: boolean
  minChoices?: number
  maxChoices?: number | null
  rationale?: string | null
}

export interface QuestionOption {
  id: string
  label: string
  detail?: string | null
  recommended?: boolean
  /** Cannot be combined with another option. */
  exclusive?: boolean
}

export interface ReviewAnswer {
  findingId: string
  /** The user's own text; may be empty when options were picked. */
  answer: string
  optionIds?: string[]
}

/** What the user was looking at when answering. The server refuses a stale one. */
export interface AnswerTarget {
  ticketVersion: number
  revision: number
  planVersion: number
  reviewId: string
}

interface AcItem {
  key: string
  text: string
}

export interface WorkflowAc {
  ticketVersion: number
  source: 'jira' | 'kanbanshift'
  status: 'proposed' | 'confirmed'
  items: AcItem[]
}

export interface Plan {
  id: string
  version: number
  ticketVersion: number
  markdown: string
  acMapping: { criterionId: string; approach: string }[]
  hash: string
  status: 'draft' | 'approved'
  createdBy: 'agent' | 'user'
  createdAt: number
  approvedAt: number | null
  /** When the user approved this version; null while only the AI review passed. */
  userApprovedAt?: number | null
}

/** The AI review and the user's approval are separate steps, so the label never mixes them. */
export function planStatusLabel(plan: Plan): string {
  if (plan.status !== 'approved') {
    return 'Draft'
  }

  return plan.userApprovedAt ? 'Approved by you' : 'Reviewed by AI'
}

/** The Explain result that waits for the user to move the ticket to Plan (D16), or null. */
export function readyExplain(workflow: Workflow | null): ExplainResult | null {
  const isReady = workflow?.column === 'explain' && workflow.substate === 'idle' && workflow.allowedActions.includes('startPlan')
  return isReady ? workflow.explain ?? null : null
}

/** Reviews of the current plan, newest first. A review of the plan before it stays stored until the next one replaces it. */
export function currentPlanReviews(workflow: Workflow | null): ReviewResult[] {
  const version = workflow?.plan?.version
  return workflow?.reviews.filter((r) => r.kind === 'plan' && (version === undefined || r.planVersion === version)) ?? []
}

export interface ReviewFinding {
  id: string
  severity: 'blocker' | 'major' | 'minor' | 'nit' | 'question'
  file: string | null
  line: number | null
  title: string
  detail: string
  /** D38: who reported it, when several reviewers reviewed the same code. */
  reviewers?: string[] | null
}

export interface ReviewResult {
  id: string
  kind: 'plan' | 'code'
  revision: number
  ticketVersion: number
  planVersion: number | null
  aiVerdict: 'approved' | 'changes_requested' | null
  effective: 'passed' | 'rejected' | 'invalid' | 'stale'
  summary: string | null
  findings: ReviewFinding[]
  acceptanceCriteria: { criterionId: string; status: 'met' | 'not_met' | 'unclear'; evidence: string }[]
  gateProblems: string[]
  createdAt: number
  resolved: string[]
  followups: FindingFollowup[]
  questions: ReviewQuestion[]
  answers: ReviewAnswer[] | null
  stepRunId: string | null
}

export interface TestCommandResult {
  name: string
  command: string
  required: boolean
  exitCode: number | null
  timedOut: boolean
  durationMs: number
  output: string
  /** What the command's report said. Missing without a report. */
  tests?: TestSummary | null
  /** Set when the failed command left no single tests. */
  cause?: TestCause | null
  causeDetail?: string | null
  causeSource?: CauseSource | null
}

/** The totals count every test of the report, also those that were not stored. */
export interface TestSummary {
  passed: number
  failed: number
  flaky: number
  skipped: number
  stored: number
  browsers: string[]
  notes: string[]
}

export interface TestResult {
  id: string
  revision: number
  status: 'running' | 'passed' | 'failed' | 'blocked' | 'aborted' | 'stale'
  detail: string | null
  fingerprintStart: string | null
  fingerprintEnd: string | null
  startedAt: number
  endedAt: number | null
  commands: TestCommandResult[]
  /** Missing on servers before 0.13. */
  runNumber?: number
  /** At most 200 tests of the latest finished run, failed first, with long text cut. The Verification tab loads the rest. */
  cases?: TestCase[]
  evidence?: TestEvidence[]
  cause?: TestCause | null
  causeDetail?: string | null
  causeSource?: CauseSource | null
}

/** Why a test failed (D34). The cause decides what happens next; it never turns a failure into a pass. */
export type TestCause = 'codeBug' | 'regression' | 'testOutdated' | 'environment' | 'testProtection' | 'flaky' | 'unknown'

/** Who named the cause: KanbanShift from the output, the AI, or the user. */
export type CauseSource = 'rule' | 'agent' | 'user'

export interface TestCase {
  id: string
  key: string
  title: string
  suite: string | null
  file: string | null
  line: number | null
  browser: string | null
  status: 'passed' | 'failed' | 'flaky' | 'skipped'
  regression: boolean
  durationMs: number
  retries: number
  expected: string | null
  actual: string | null
  error: string | null
  steps: string[]
  criterionIds: string[]
  commandName: string
  cause?: TestCause | null
  causeDetail?: string | null
  causeSource?: CauseSource | null
}

export interface TestEvidence {
  id: string
  testCaseId: string | null
  kind: 'screenshot' | 'video' | 'trace' | 'log' | 'report' | 'other'
  label: string
  contentType: string
  sizeBytes: number
  /** Set when the user deleted the file; the result stays. */
  deletedAt: number | null
}

export interface VerificationCommand {
  id: string
  name: string
  command: string
  cwd: string
  timeoutSeconds: number
  required: boolean
  /** JUnit XML or TRX file or pattern below the command's folder. */
  reportPath?: string | null
  source: 'detected' | 'user' | 'agent'
  status: 'proposed' | 'approved'
}

export interface ExplainResult {
  id: string
  stepRunId: string
  ticketVersion: number
  revision: number
  summary: string
  questions: string[]
  notes: string[]
  createdAt: number
}

export interface Workflow {
  pendingTicketVersion?: number | null
  implementAfterReview?: string | null
  ticketId: string
  projectId: string
  column: Column
  substate: Substate
  reason: WorkflowReason | null
  signInRestored?: boolean
  detail: string | null
  revision: number
  budget: {
    testingUsed: number
    codeReviewUsed: number
    implementationUsed: number
    limits: { testing: number; codeReview: number; implementation: number }
  }
  workspacePath: string | null
  workspaceMode: WorkspaceMode | null
  branch: string | null
  codeProvider: ProviderKind | null
  reviewProvider: ProviderKind | null
  /** The latest run of each step, newest first. */
  steps: StepRun[]
  /** Newest first. */
  requests?: UserRequest[]
  acceptanceCriteria: WorkflowAc | null
  explain?: ExplainResult | null
  plan: Plan | null
  reviews: ReviewResult[]
  tests: TestResult[]
  allowedActions: WorkflowAction[]
  /** D26: earlier steps that the user chose to skip. */
  skippedSteps?: Column[]
  /** D17: why the running step has not started yet; null while it runs. */
  waiting?: WorkflowWaiting | null
  waitingDetail?: string | null
  /** Persisted base branch and commit SHA resolved when the ticket started. */
  baseBranch?: string | null
  baseSha?: string | null
  codeModel?: string | null
  codeEffort?: string | null
  reviewModel?: string | null
  reviewEffort?: string | null
  /** D38: the ticket's team, or the project's default team before the ticket starts. Null for a single agent. */
  team?: Team | null
  /** Null before the ticket is set up. */
  lead?: Lead | null
  /** D38: the latest run of this revision that used several agents. */
  teamRun?: TeamRun | null
}

/** The agent of one role. A missing profile, model or effort means the default of that CLI. */
export interface AgentChoice {
  provider: ProviderKind
  profileId?: string | null
  model?: string | null
  effort?: string | null
}

/** D38: how many agents work in one step besides its Lead. A choice that does not count now is kept, so switching back brings it back. */
export interface StepTeam {
  mode: 'single' | 'multi'
  selection: 'auto' | 'manual'
  /** 1 to 10. The most workers the Lead may use with "auto". */
  maxWorkers: number
  /** The workers of "manual", 1 to 10. Several may use the same model. */
  workers: AgentChoice[]
}

/** Implement and Code Review are independent. The Lead and the lead reviewer are the ticket's code and review agents. */
export interface Team {
  implementation: StepTeam
  codeReview: StepTeam
}

/** A change of the Lead's provider, model or effort. */
export interface LeadSwitch {
  id: string
  from: AgentChoice
  to: AgentChoice
  status: 'pending' | 'applied' | 'failed' | 'replaced'
  detail: string | null
  createdAt: number
  settledAt: number | null
}

/** D39: the one agent that explains, plans, implements, reworks and answers in the chat. */
export interface Lead {
  /** What the next turn uses. While a change is pending, a turn that runs still uses the agent it changed from. */
  selected: AgentChoice
  /** Newest first. */
  switches: LeadSwitch[]
}

/** One try of one agent of a team run. */
export interface TeamAgent {
  id: string
  role: 'split' | 'worker' | 'reviewer' | 'clarify'
  position: number
  /** 1 for the first try. */
  attempt: number
  label: string
  agent: AgentChoice
  status: 'running' | 'succeeded' | 'failed' | 'cancelled' | 'interrupted'
  sessionId: string | null
  title: string | null
  summary: string | null
  /** Why it failed or stopped. */
  detail: string | null
  startedAt: number
  endedAt: number | null
}

export interface TeamRun {
  stepRunId: string
  step: Column
  phase: 'split' | 'workers' | 'integrate' | 'finish' | 'review' | 'combine' | null
  /** Every try of every agent: the split, then workers or reviewers by position and attempt. */
  agents: TeamAgent[]
  /** Files in which the work of two agents conflicted. */
  conflicts: string[]
  /** The limit when the run started. */
  maxWorkers: number
  /** Why the Lead works alone. */
  note: string | null
}

type WorkflowWaiting = 'verificationSlot' | 'workspaceBusy' | 'subscriptionLimit' | 'agentSlot' | 'chat'

export interface StartTicketBody {
  workspaceMode: WorkspaceMode
  baseBranch?: string
  branchName?: string
  reuseExisting: boolean
  codeProvider: ProviderKind
  codeProfileId?: string
  reviewProvider?: ProviderKind
  reviewProfileId?: string
  /** Model and reasoning effort from the CLI's own list; missing = the CLI's default. */
  codeModel?: string
  codeEffort?: string
  reviewModel?: string
  reviewEffort?: string
  openTerminal?: boolean
  permissionMode?: TerminalPermissionMode
  /** D15: the approval level of the ticket. The setup dialog saves it before the first step starts. */
  approvalMode?: ApprovalMode
  targetColumn?: Column
  /** D26: the user confirmed that the steps before targetColumn are skipped. */
  skip?: boolean
  /** D38: missing = the project's default team. */
  team?: Team
}

/** BeforeTicketStart preview: what Start would create and every reason it would be refused. Nothing is created. */
export interface StartPreview {
  branch: string
  path: string
  mode: WorkspaceMode
  baseBranch: string | null
  baseSha?: string | null
  unborn?: boolean
  branchExists: boolean
  pathExists: boolean
  branchCheckedOutAt: string | null
  canReuse: boolean
  mainTreeDirty: boolean
  commands: string[]
  problems: string[]
}

const base = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/workflow`

export const previewStart = (
  ticketId: string,
  body: Pick<StartTicketBody, 'workspaceMode' | 'baseBranch' | 'branchName' | 'reuseExisting'>,
  signal?: AbortSignal,
) => api<StartPreview>(`${base(ticketId)}/start/preview`, { method: 'POST', body, signal })

export const getWorkflow = (ticketId: string) => api<Workflow>(base(ticketId))

export const startTicket = (ticketId: string, body: StartTicketBody) => api<Workflow>(`${base(ticketId)}/start`, { method: 'POST', body })

/**
 * D11: answer every open review question; the producing step runs again with the answers.
 * With implementTarget, the revised plan is implemented once its review passes, without a second approval.
 */
export const answerReview = (ticketId: string, answers: ReviewAnswer[], implementTarget?: AnswerTarget) =>
  api<Workflow>(`${base(ticketId)}/answer`, {
    method: 'POST',
    body: implementTarget ? { answers, implement: true, target: implementTarget } : { answers },
  })

export const confirmAc = (ticketId: string, items: string[]) => api<Workflow>(`${base(ticketId)}/confirm-ac`, { method: 'POST', body: { items } })

export const workflowAction = (ticketId: string, action: Exclude<WorkflowAction, 'start' | 'answer' | 'confirmAc' | 'approveTestChanges' | 'fixTests' | 'waiveFormal'>, text?: string) =>
  api<Workflow>(`${base(ticketId)}/${action}`, { method: 'POST', body: text === undefined ? {} : { text } })

/** D37: records why formal verification does not apply to this ticket's current code (1 to 1000 characters). */
export const waiveFormal = (ticketId: string, reason: string) =>
  api<Workflow>(`${base(ticketId)}/waiveFormal`, { method: 'POST', body: { reason } })

/** An existing test, or a test runner setting, that differs from the code the ticket started from. */
export interface TestFileChange {
  path: string
  oldPath: string | null
  status: 'modified' | 'renamed' | 'deleted'
  /** Null when the change is too large to show. */
  patch: string | null
}

export interface TestChanges {
  /** unknown: the ticket's start is not recorded, so nobody can say whether existing tests changed. */
  status: 'off' | 'clean' | 'needsApproval' | 'approved' | 'unknown'
  baseSha: string | null
  /** Identifies exactly these changes. The server refuses a decision about older ones. */
  hash: string | null
  files: TestFileChange[]
  approvedSource: 'user' | 'testUpdate' | null
}

export const getTestChanges = (ticketId: string) => api<TestChanges>(`${base(ticketId)}/test-changes`)

export const approveTestChanges = (ticketId: string, hash: string) =>
  api<Workflow>(`${base(ticketId)}/test-changes/approve`, { method: 'POST', body: { hash } })

export const rejectTestChanges = (ticketId: string, hash: string) =>
  api<Workflow>(`${base(ticketId)}/test-changes/reject`, { method: 'POST', body: { hash } })

/** resultId: the run the user looked at. The server refuses a decision about an older run. */
export const decideTests = (ticketId: string, action: 'fixCode' | 'updateTest', resultId: string) =>
  api<Workflow>(`${base(ticketId)}/test-decision`, { method: 'POST', body: { action, resultId } })

export type UserTestCause = Exclude<TestCause, 'testProtection' | 'flaky'>

/** Sets the cause of one failed test, or of a failed command that left no single tests. */
export const setTestCause = (ticketId: string, resultId: string, target: { caseId: string } | { commandName: string }, cause: UserTestCause) =>
  api<Workflow>(`${base(ticketId)}/test-cause`, { method: 'PUT', body: { resultId, ...target, cause } })

export interface CriterionConfirmation {
  criterionId: string
  ticketVersion: number
  confirmedAt: number
  /** False once the code or the ticket changed after the user confirmed. */
  current: boolean
}

export interface AcceptanceState {
  /** The code as it is now; null without a workspace. */
  fingerprint: string | null
  ticketVersion: number
  confirmations: CriterionConfirmation[]
}

export const getAcceptance = (ticketId: string) => api<AcceptanceState>(`${base(ticketId)}/acceptance`)

export const confirmCriterion = (ticketId: string, criterionId: string, confirmed: boolean, seen: AcceptanceState) =>
  api<AcceptanceState>(`${base(ticketId)}/acceptance/${encodeURIComponent(criterionId)}`, {
    method: 'PUT',
    body: { confirmed, fingerprint: seen.fingerprint, ticketVersion: seen.ticketVersion },
  })

const verification = (projectId: string) => `/api/projects/${encodeURIComponent(projectId)}/verification`

export const listVerification = (projectId: string) =>
  api<{ commands: VerificationCommand[]; configHash: string }>(verification(projectId))

export const detectVerification = (projectId: string) => api<VerificationCommand[]>(`${verification(projectId)}/detect`, { method: 'POST' })

export const addVerification = (
  projectId: string,
  body: { name: string; command: string; cwd?: string; timeoutSeconds?: number; required?: boolean; reportPath?: string },
) => api<VerificationCommand>(verification(projectId), { method: 'POST', body })

export const approveVerification = (id: string) =>
  api<void>(`/api/verification-commands/${encodeURIComponent(id)}/approve`, { method: 'POST' })

export const removeVerification = (id: string) => api<void>(`/api/verification-commands/${encodeURIComponent(id)}`, { method: 'DELETE' })


export const editPlan = (ticketId: string, markdown: string, baseVersion?: number) => api<Workflow>(`${base(ticketId)}/plan`, { method: 'PUT', body: { markdown, baseVersion } })

/** Changes the Lead from its next turn on. Also while it works. */
export const switchLead = (ticketId: string, choice: AgentChoice) => api<Workflow>(`${base(ticketId)}/lead`, { method: 'PUT', body: choice, keepalive: true })

export const changeReviewer = (ticketId: string, choice: AgentChoice) => api<Workflow>(`${base(ticketId)}/reviewer`, { method: 'PUT', body: choice })

export const exportPlan = (ticketId: string) => api<{ path: string }>(`${base(ticketId)}/plan/export`, { method: 'POST' })

/** text: the user's answers to the Explain questions, sent along with Move to Plan. */
export const dragTicket = (ticketId: string, column: Column, text?: string, skip = false) =>
  api<Workflow>(`${base(ticketId)}/drag`, {
    method: 'POST',
    body: { column, ...(text === undefined ? {} : { text }), ...(skip ? { skip } : {}) },
  })

/** The server refused a move forward that the user may confirm: the steps in between did not pass. */
export const canConfirmSkip = (e: unknown) => e instanceof ApiError && (e.code === 'forward_drag' || e.code === 'explain_required')

/** The steps that a move from one column to a later one passes over, including a current step that did not pass. */
export function stepsBetween(from: Column, to: Column): Column[] {
  const ids = COLUMNS.map((c) => c.id)
  return ids.slice(Math.max(ids.indexOf(from), 1), Math.max(ids.indexOf(to), 1))
}

/** Later columns the user may skip to. */
export const skipTargets = (column: Column): Column[] =>
  COLUMNS.slice(COLUMNS.findIndex((c) => c.id === column) + 1)
    .map((c) => c.id)
    .filter((c) => !(column === 'backlog' && (c === 'explain' || c === 'done')))

/** D26: Done means verified, unless the user skipped Testing or Code Review. */
export const notVerified = (skipped: readonly Column[] | undefined) =>
  skipped !== undefined && (skipped.includes('testing') || skipped.includes('codeReview'))

/** UI guidelines: the workflow part of a board card. */
export interface WorkflowCard {
  ticketId: string
  column: Column
  substate: Substate
  reason: WorkflowReason | null
  signInRestored?: boolean
  revision: number
  branch: string | null
  workspaceMode?: WorkspaceMode | null
  codeProvider: ProviderKind | null
  codeModel?: string | null
  codeEffort?: string | null
  reviewProvider?: ProviderKind | null
  reviewModel?: string | null
  reviewEffort?: string | null
  /** D26: earlier steps that the user chose to skip. */
  skippedSteps?: Column[]
  lastTest: TestResult['status'] | null
  lastCodeReview: ReviewResult['effective'] | null
  updatedAt: number
  /** D26 Git delivery status (information only); null = not checked or nothing to deliver. */
  delivery?: DeliveryStatus | null
  /** D17: why the running step has not started yet; null while it runs. */
  waiting?: WorkflowWaiting | null
  waitingDetail?: string | null
}

export type DeliveryStatus = 'uncommitted' | 'committed' | 'pushed'

interface DeliveryFile {
  path: string
  kind: 'staged' | 'unstaged' | 'untracked' | 'conflicted'
  originalPath?: string | null
}

/** D26: commit/push from the ticket's own workspace; the message and PR description are deterministic (no LLM). */
export interface Delivery {
  status: DeliveryStatus | null
  workspacePath: string
  branch: string | null
  files: DeliveryFile[]
  upstream: string | null
  commitsToPush: number
  pushCommand: string | null
  secretWarnings: string[]
  secretScanFailed?: boolean
  previewToken?: string | null
  pushProblem: string | null
  stepRunning: boolean
  commitMessage: string
  prDescription: string
}

export interface DeliveryResult {
  delivery: Delivery
  sha: string | null
  output: string
}

export const getDelivery = (ticketId: string) => api<Delivery>(`${base(ticketId)}/delivery`)

export const commitDelivery = (ticketId: string, message: string, paths?: string[] | null, stagedOnly = false) =>
  api<DeliveryResult>(`${base(ticketId)}/delivery/commit`, {
    method: 'POST',
    body: stagedOnly ? { message, paths: null, stagedOnly: true } : { message, paths: paths ?? [] },
  })

export const pushDelivery = (ticketId: string, acknowledgeSecrets: boolean, previewToken?: string | null) =>
  api<DeliveryResult>(`${base(ticketId)}/delivery/push`, {
    method: 'POST',
    body: previewToken !== undefined ? { acknowledgeSecrets, previewToken } : { acknowledgeSecrets },
  })

export interface ProjectWorkflowSettings {
  /** Stop after Plan until the user approves the plan. */
  requirePlanApproval: boolean
  evidenceMode?: 'all' | 'failures'
  protectTests?: boolean
  autoFix?: boolean
}

export const getProjectWorkflowSettings = (projectId: string) =>
  api<ProjectWorkflowSettings>(`/api/projects/${encodeURIComponent(projectId)}/workflow-settings`)

export const saveProjectWorkflowSettings = (projectId: string, settings: ProjectWorkflowSettings) =>
  api<ProjectWorkflowSettings>(`/api/projects/${encodeURIComponent(projectId)}/workflow-settings`, { method: 'PUT', body: settings })

/** D38: the team that new tickets of a project start with. Everything is empty for a single agent. */
export const getProjectTeam = (projectId: string) => api<Team>(`/api/projects/${encodeURIComponent(projectId)}/workflow-team`)

export const saveProjectTeam = (projectId: string, team: Team) =>
  api<Team>(`/api/projects/${encodeURIComponent(projectId)}/workflow-team`, { method: 'PUT', body: team })

/** D38: changes the agents of a ticket for its next steps. 409 step_running while a step runs. */
export const saveTicketTeam = (ticketId: string, team: Team) => api<Workflow>(`${base(ticketId)}/team`, { method: 'PUT', body: team })

export interface ProjectWorkflowDefaults {
  codeProvider: ProviderKind
  codeProfileId?: string | null
  reviewProvider?: ProviderKind | null
  reviewProfileId?: string | null
  codeModel?: string | null
  codeEffort?: string | null
  reviewModel?: string | null
  reviewEffort?: string | null
}

/** The agents of new tickets. After this, the choices of a ticket no longer change them. */
export const saveProjectWorkflowDefaults = (projectId: string, defaults: ProjectWorkflowDefaults) =>
  api<ProjectWorkflowDefaults>(`/api/projects/${encodeURIComponent(projectId)}/workflow-defaults`, { method: 'PUT', body: defaults })

const textOrNull = (value: unknown) => (typeof value === 'string' && value.length > 0 ? value : null)

export async function getProjectWorkflowDefaults(projectId: string): Promise<ProjectWorkflowDefaults | null> {
  const data = await api<unknown>(`/api/projects/${encodeURIComponent(projectId)}/workflow-defaults`)

  if (!data || typeof data !== 'object' || Array.isArray(data)) {
    return null
  }

  const candidate = data as Partial<ProjectWorkflowDefaults>

  if (
    candidate.codeProvider !== 'claudeCode' &&
    candidate.codeProvider !== 'codex' &&
    candidate.codeProvider !== 'geminiCli'
  ) {
    return null
  }

  const reviewProvider =
    candidate.reviewProvider === 'claudeCode' ||
    candidate.reviewProvider === 'codex' ||
    candidate.reviewProvider === 'geminiCli'
      ? candidate.reviewProvider
      : null

  return {
    codeProvider: candidate.codeProvider,
    codeProfileId: textOrNull(candidate.codeProfileId),
    reviewProvider,
    reviewProfileId: textOrNull(candidate.reviewProfileId),
    codeModel: textOrNull(candidate.codeModel),
    codeEffort: textOrNull(candidate.codeEffort),
    reviewModel: textOrNull(candidate.reviewModel),
    reviewEffort: textOrNull(candidate.reviewEffort),
  }
}

export const listWorkflowCards = (projectId: string) => api<WorkflowCard[]>(`/api/projects/${encodeURIComponent(projectId)}/workflows`)

/** Columns a card may be moved to by hand (the server re-checks): back to an earlier step, or Testing to re-run tests (D7). */
export function moveTargets(column: Column, substate: Substate | null): Column[] {
  const index = COLUMNS.findIndex((c) => c.id === column)
  const back = COLUMNS.slice(0, Math.max(index, 0)).map((c) => c.id)
  const retest = (column === 'testing' || column === 'codeReview' || column === 'done') && substate !== 'running'
  // Code Review only ever follows a fresh test run (D27), so re-checking goes through Testing.
  const backward = back.filter((c) => c !== 'testing' && c !== 'codeReview')
  return retest ? [...backward, 'testing'] : back
}

export const markFinding = (ticketId: string, reviewId: string, findingId: string, resolved: boolean) =>
  api<Workflow>(`${base(ticketId)}/reviews/${encodeURIComponent(reviewId)}/findings/${encodeURIComponent(findingId)}`, {
    method: 'PUT',
    body: { resolved },
  })

/** Uncommitted diff of one file in the ticket's workspace (not the project checkout). */
export const workspaceDiff = (ticketId: string, path: string, options?: { force?: boolean; signal?: AbortSignal }) => {
  const q = new URLSearchParams({ path })

  if (options?.force) {
    q.set('force', 'true')
  }

  return api<FileDiff>(`${base(ticketId)}/diff?${q.toString()}`, { signal: options?.signal })
}
