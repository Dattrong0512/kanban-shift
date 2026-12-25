import { api } from '../../lib/api'
import type { ProviderKind } from '../providers/providerApi'

export type QaStatus = 'running' | 'completed' | 'failed' | 'cancelled' | 'interrupted'
export type QaSeverity = 'critical' | 'high' | 'medium' | 'low'

export interface QaBug {
  id: string
  number: number
  title: string
  severity: QaSeverity
  criterion?: string | null
  steps: string[]
  expected: string
  actual: string
  screenshotId?: string | null
  /** The application and account that showed the bug. */
  place?: string | null
}

export interface QaFile {
  id: string
  kind: 'screenshot' | 'log'
  name: string
  label: string
  sizeBytes: number
  deleted: boolean
}

export interface QaCriterion {
  key: string
  text: string
  result: 'passed' | 'failed' | 'notTested'
  note?: string | null
}

export interface QaRun {
  id: string
  number: number
  status: QaStatus
  phase: string
  code?: string | null
  detail?: string | null
  summary?: string | null
  criteria: QaCriterion[]
  bugs: QaBug[]
  files: QaFile[]
  actions: number
  workspaceChanged: boolean
  revision: number
  startedAt: number
  endedAt?: number | null
  scope?: QaScope[]
  instructions?: string | null
  /** The agent that tested. */
  provider?: ProviderKind
  /** Its session, to follow it live. */
  sessionId?: string
}

/** What a run covered. No account means a guest. */
export interface QaScope {
  application: string
  account?: string | null
}

export interface QaAccount {
  id: string
  name: string
  username: string
  role: string
  hasPassword: boolean
}

export interface QaParameter {
  id: string
  key: string
  /** Missing for a secret: it never leaves the host. */
  value?: string | null
  secret: boolean
}

export interface QaApplication {
  id: string
  name: string
  workingDirectory: string
  startCommand: string
  url: string
  loginPath?: string | null
  timeLimitMinutes: number
  approvedAt: number
  accounts: QaAccount[]
  parameters: QaParameter[]
}

export interface SaveQaApplication {
  name: string
  workingDirectory: string
  startCommand: string
  url: string
  loginPath: string
  timeLimitMinutes: number
  approved: boolean
  /** A null password keeps the stored one. */
  accounts: { id: string | null; name: string; username: string; password: string | null; role: string }[]
  /** A null value of a secret keeps the stored one. */
  parameters: { id: string | null; key: string; value: string | null; secret: boolean }[]
}

export interface QaSuggestion {
  name: string
  workingDirectory: string
  startCommand: string
  url: string
  loginPath?: string | null
  reason?: string | null
}

export interface QaConnection {
  ok: boolean
  message: string
  output?: string | null
}

export interface QaSetup {
  cliFound: boolean
  cliVersion?: string | null
  cliPackage: string
  nodeFound: boolean
  browser?: string | null
  providers: { kind: ProviderKind; name: string; available: boolean; reason?: string | null }[]
}

export interface QaProject {
  setup: QaSetup
  applications: QaApplication[]
}

export interface BrowserQa extends QaProject {
  run?: QaRun | null
}

export interface QaSelection {
  id: string
  accountIds: string[]
  guest: boolean
}

export const getQa = (ticketId: string, signal?: AbortSignal) => api<BrowserQa>(`/api/tickets/${ticketId}/qa`, { signal })

export const runQa = (ticketId: string, body: { applications: QaSelection[]; instructions: string; provider?: ProviderKind }) =>
  api<BrowserQa>(`/api/tickets/${ticketId}/qa/run`, { method: 'POST', body })

export const cancelQa = (ticketId: string) => api<BrowserQa>(`/api/tickets/${ticketId}/qa/cancel`, { method: 'POST' })

export const getQaProject = (projectId: string, signal?: AbortSignal) => api<QaProject>(`/api/projects/${projectId}/qa`, { signal })

/** Installs the Playwright CLI into KanbanShift's own folder. */
export const installQa = () => api<QaSetup>('/api/qa/setup', { method: 'POST' })

/** An agent reads the repository and proposes applications. Nothing is saved. */
export const detectQaApplications = (projectId: string, signal?: AbortSignal) =>
  api<QaSuggestion[]>(`/api/projects/${projectId}/qa/detect`, { method: 'POST', signal })

export const saveQaApplication = (projectId: string, id: string | null, body: SaveQaApplication) =>
  id
    ? api<QaApplication>(`/api/qa/applications/${id}`, { method: 'PUT', body })
    : api<QaApplication>(`/api/projects/${projectId}/qa/applications`, { method: 'POST', body })

export const deleteQaApplication = (id: string) => api<unknown>(`/api/qa/applications/${id}`, { method: 'DELETE' })

export const testQaApplication = (id: string) => api<QaConnection>(`/api/qa/applications/${id}/test`, { method: 'POST' })

export const qaFileUrl = (id: string) => `/api/qa/files/${id}`

/** The text the coding agent gets for one bug. */
export function bugReport(bug: QaBug): string {
  return [
    `Fix this bug found by browser QA: ${bug.title}`,
    bug.criterion ? `Acceptance criterion: ${bug.criterion}` : null,
    bug.place ? `Seen in: ${bug.place}` : null,
    'Steps:',
    ...bug.steps.map((step, index) => `${index + 1}. ${step}`),
    `Expected: ${bug.expected}`,
    `Actual: ${bug.actual}`,
  ]
    .filter((line) => line !== null)
    .join('\n')
}
