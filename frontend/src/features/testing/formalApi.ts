import { api } from '../../lib/api'

export type FormalResult = 'holds' | 'violated' | 'unknown' | 'invalid'

export interface FormalCheck {
  number: number
  title: string
  criterion?: string | null
  rule: string
  /** The code that the model describes, as path:line. */
  source: string
  result: FormalResult
  counterexample: { name: string; value: string }[]
  explanation?: string | null
  note?: string | null
  /** What Z3 got. */
  script: string
}

export interface FormalRun {
  id: string
  status: 'running' | 'completed' | 'failed' | 'cancelled' | 'interrupted'
  phase: 'installing' | 'modelling' | 'solving'
  detail?: string | null
  summary?: string | null
  checks: FormalCheck[]
  revision: number
  /** The code changed since. */
  stale: boolean
  startedAt: number
  endedAt?: number | null
}

export type FormalStateValue = 'missing' | 'running' | 'passed' | 'counterexample' | 'unchecked' | 'noRules' | 'waived'

export interface FormalWaiver {
  reason: string
  approvedAt: number
}

export interface FormalVerification {
  solverFound: boolean
  solverVersion: string
  /** It starts with every Testing step of the project. */
  automatic: boolean
  run?: FormalRun | null
  /** What the verification says about the current code. */
  state?: FormalStateValue
  /** The user's reason why the verification does not apply to this code, or null. */
  waiver?: FormalWaiver | null
}

export const getFormal = (ticketId: string) => api<FormalVerification>(`/api/tickets/${ticketId}/formal`)

export const runFormal = (ticketId: string) => api<FormalVerification>(`/api/tickets/${ticketId}/formal/run`, { method: 'POST' })

export const cancelFormal = (ticketId: string) => api<FormalVerification>(`/api/tickets/${ticketId}/formal/cancel`, { method: 'POST' })

export const saveFormalSettings = (projectId: string, automatic: boolean) =>
  api<{ automatic: boolean }>(`/api/projects/${projectId}/formal/settings`, { method: 'PUT', body: { automatic } })

export const caseText = (check: FormalCheck) => check.counterexample.map((v) => `${v.name} = ${v.value}`).join(', ')

/** The text the coding agent gets for one broken rule. */
export function violationReport(check: FormalCheck): string {
  return [
    `The Z3 solver found a case that breaks a rule: ${check.title}`,
    check.criterion ? `Acceptance criterion: ${check.criterion}` : null,
    `Rule: ${check.rule}`,
    `Code: ${check.source}`,
    `Case: ${caseText(check)}`,
    check.explanation ?? null,
    'Check in the code that this case is possible. If it is, fix it and add a test for it. If the model is wrong, say why and change nothing.',
  ]
    .filter((line) => line !== null)
    .join('\n')
}
