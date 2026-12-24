import { api } from '../../lib/api'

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
}

export interface QaSettings {
  startCommand: string
  url: string
  timeLimitMinutes: number
  approvedAt: number
}

export interface QaSetup {
  cliFound: boolean
  cliVersion?: string | null
  installCommand: string
  browser?: string | null
  providers: { name: string; available: boolean; reason?: string | null }[]
}

export interface BrowserQa {
  setup: QaSetup
  settings?: QaSettings | null
  run?: QaRun | null
}

export const getQa = (ticketId: string, signal?: AbortSignal) => api<BrowserQa>(`/api/tickets/${ticketId}/qa`, { signal })

export const runQa = (ticketId: string) => api<BrowserQa>(`/api/tickets/${ticketId}/qa/run`, { method: 'POST' })

export const cancelQa = (ticketId: string) => api<BrowserQa>(`/api/tickets/${ticketId}/qa/cancel`, { method: 'POST' })

export const saveQaSettings = (projectId: string, body: { startCommand: string; url: string; timeLimitMinutes: number; approved: boolean }) =>
  api<QaSettings>(`/api/projects/${projectId}/qa/settings`, { method: 'PUT', body })

export const qaFileUrl = (id: string) => `/api/qa/files/${id}`

/** The text the coding agent gets for one bug. */
export function bugReport(bug: QaBug): string {
  return [
    `Fix this bug found by browser QA: ${bug.title}`,
    bug.criterion ? `Acceptance criterion: ${bug.criterion}` : null,
    'Steps:',
    ...bug.steps.map((step, index) => `${index + 1}. ${step}`),
    `Expected: ${bug.expected}`,
    `Actual: ${bug.actual}`,
  ]
    .filter((line) => line !== null)
    .join('\n')
}
