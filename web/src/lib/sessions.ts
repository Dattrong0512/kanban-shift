import { api } from './api'
import type { ApprovalMode } from './approvals'
import type { ProviderKind } from './providers'

export type SessionStatus =
  | 'queued'
  | 'starting'
  | 'running'
  | 'awaitingApproval'
  | 'idle'
  | 'completed'
  | 'failed'
  | 'cancelled'
  | 'interrupted'

export type AgentMode = 'ask' | 'write' | 'review'
type SteeringMode = 'none' | 'queued' | 'inject'
export type MessageDelivery = 'queue' | 'steer' | 'interrupt'

export interface Session {
  id: string
  projectId: string
  ticketId: string | null
  provider: ProviderKind
  profileId: string | null
  model: string | null
  mode: AgentMode
  status: SessionStatus
  statusCode: string | null
  statusDetail: string | null
  lastSeq: number
  steering: SteeringMode
  usage: unknown
  createdAt: number
  startedAt: number | null
  endedAt: number | null
  queuePosition: number | null
  approvalMode?: ApprovalMode
  pendingApprovalMode?: ApprovalMode | null
  effort?: string | null
  cliSessionId?: string | null
  workflowStep?: string | null
}

export interface SessionMessage {
  id: string
  seq: number
  seqLast: number
  role: 'user' | 'assistant'
  content: string
  status: 'queued' | 'partial' | 'complete'
  createdAt: number
  completedAt: number | null
}

/** One numbered session event (D18). `data` depends on `type`. */
export interface SessionEvent {
  seq: number
  type: string
  at: number
  data: Record<string, unknown>
}

export interface SessionDetail {
  session: Session
  messages: SessionMessage[]
  events: SessionEvent[]
}

export interface SessionReplay {
  events: SessionEvent[]
  lastSeq: number
  /** The server no longer has every event after `afterSeq`: reload the snapshot. */
  gap: boolean
}

const ACTIVE_STATUSES: readonly SessionStatus[] = ['queued', 'starting', 'running', 'awaitingApproval', 'idle']

export const isActive = (s: SessionStatus) => ACTIVE_STATUSES.includes(s)

export const listTicketSessions = (ticketId: string) => api<Session[]>(`/api/tickets/${encodeURIComponent(ticketId)}/sessions`)

export const startTicketSession = (
  ticketId: string,
  body: {
    provider: ProviderKind
    mode: AgentMode
    text: string
    model?: string
    effort?: string
    approvalMode?: ApprovalMode
    confirmFullAccess?: boolean
  },
) => api<Session>(`/api/tickets/${encodeURIComponent(ticketId)}/sessions`, { method: 'POST', body })

export const getSession = (id: string) => api<SessionDetail>(`/api/sessions/${encodeURIComponent(id)}`)

export const replaySession = (id: string, afterSeq: number) =>
  api<SessionReplay>(`/api/sessions/${encodeURIComponent(id)}/events?afterSeq=${afterSeq}`)

export const sendSessionMessage = (
  id: string,
  text: string,
  delivery: MessageDelivery,
  options?: { approvalMode?: ApprovalMode; confirmFullAccess?: boolean },
) =>
  api<Session>(`/api/sessions/${encodeURIComponent(id)}/messages`, {
    method: 'POST',
    body: options?.approvalMode ? { text, delivery, approvalMode: options.approvalMode, confirmFullAccess: options.confirmFullAccess } : { text, delivery },
  })

export const setSessionApprovalMode = (id: string, approvalMode: ApprovalMode, confirmFullAccess = false) =>
  api<Session>(`/api/sessions/${encodeURIComponent(id)}/approval-mode`, {
    method: 'PATCH',
    body: { approvalMode, confirmFullAccess },
  })

export const interruptSession = (id: string) => api<void>(`/api/sessions/${encodeURIComponent(id)}/interrupt`, { method: 'POST' })

export const stopSession = (id: string) => api<Session>(`/api/sessions/${encodeURIComponent(id)}/stop`, { method: 'POST' })

/** D17: move a queued session to the front of the queue (limits and workspace leases still apply). */
export const runNextSession = (id: string) => api<Session>(`/api/sessions/${encodeURIComponent(id)}/run-next`, { method: 'POST' })

/** D15: Allow once / for this ticket / for the project (stored as a rule), or Deny. */
export type ApprovalChoice = 'once' | 'ticket' | 'project' | 'deny'

export const resolveApproval = (id: string, requestId: string, choice: ApprovalChoice) =>
  api<Session>(`/api/sessions/${encodeURIComponent(id)}/approvals/${encodeURIComponent(requestId)}`, {
    method: 'POST',
    body: choice === 'deny' ? { decision: 'deny' } : choice === 'once' ? { decision: 'allow' } : { decision: 'allow', scope: choice },
  })
