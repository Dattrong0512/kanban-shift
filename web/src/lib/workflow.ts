import { api } from './api'
import type { ProviderKind } from './providers'

export type Column = 'backlog' | 'explain' | 'plan' | 'planReview' | 'implement' | 'testing' | 'codeReview' | 'done'
export type Substate = 'idle' | 'running' | 'awaitingUser' | 'blocked' | 'interrupted'
export type WorkspaceMode = 'worktree' | 'localBranch'
export type WorkflowAction = 'start' | 'cancel' | 'retry' | 'confirmAc' | 'runTests' | 'changeCode' | 'changeScope'

export const COLUMNS: { id: Column; label: string }[] = [
  { id: 'backlog', label: 'Backlog' },
  { id: 'explain', label: 'Explain' },
  { id: 'plan', label: 'Plan' },
  { id: 'planReview', label: 'Plan Review' },
  { id: 'implement', label: 'Implement' },
  { id: 'testing', label: 'Testing' },
  { id: 'codeReview', label: 'Code Review' },
  { id: 'done', label: 'Done' },
]

export const columnLabel = (c: Column) => COLUMNS.find((x) => x.id === c)?.label ?? c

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
}

export interface AcItem {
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
  status: 'draft' | 'approved' | 'superseded'
  createdBy: 'agent' | 'user'
  createdAt: number
  approvedAt: number | null
}

export interface ReviewFinding {
  id: string
  severity: 'blocker' | 'major' | 'minor' | 'nit'
  file: string | null
  line: number | null
  title: string
  detail: string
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
}

export interface Workflow {
  ticketId: string
  projectId: string
  column: Column
  substate: Substate
  reason: string | null
  detail: string | null
  revision: number
  budget: {
    planReviewUsed: number
    testingUsed: number
    codeReviewUsed: number
    implementationUsed: number
    limits: { planReview: number; testing: number; codeReview: number; implementation: number }
  }
  workspacePath: string | null
  workspaceMode: WorkspaceMode | null
  branch: string | null
  codeProvider: ProviderKind | null
  reviewProvider: ProviderKind | null
  steps: StepRun[]
  acceptanceCriteria: WorkflowAc | null
  plan: Plan | null
  reviews: ReviewResult[]
  allowedActions: WorkflowAction[]
}

export interface StartTicketBody {
  workspaceMode: WorkspaceMode
  baseBranch?: string
  reuseExisting: boolean
  codeProvider: ProviderKind
  codeProfileId?: string
  reviewProvider?: ProviderKind
  reviewProfileId?: string
}

const base = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/workflow`

export const getWorkflow = (ticketId: string) => api<Workflow>(base(ticketId))

export const startTicket = (ticketId: string, body: StartTicketBody) => api<Workflow>(`${base(ticketId)}/start`, { method: 'POST', body })

export const confirmAc = (ticketId: string, items: string[]) => api<Workflow>(`${base(ticketId)}/confirm-ac`, { method: 'POST', body: { items } })

export const workflowAction = (ticketId: string, action: 'cancel' | 'retry' | 'runTests' | 'changeCode' | 'changeScope', text?: string) =>
  api<Workflow>(`${base(ticketId)}/${action}`, { method: 'POST', body: text === undefined ? {} : { text } })

export const dragTicket = (ticketId: string, column: Column) => api<Workflow>(`${base(ticketId)}/drag`, { method: 'POST', body: { column } })
