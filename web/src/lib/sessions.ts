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

export interface PendingApproval {
  requestId: string
  toolName: string | null
  description: string | null
  input: unknown
  reason: string | null
  canRemember: boolean
  createdAt: number
}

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
  pendingApproval?: PendingApproval | null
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

/** Returns the pending approval for an Ask-mode session awaiting user input, falling back to session events when needed. */
export function extractPendingApproval(session: Session, events?: readonly SessionEvent[]): PendingApproval | null {
  if (session.status !== 'awaitingApproval') {
    return null
  }

  if (session.pendingApproval) {
    return session.pendingApproval
  }

  if (!events || events.length === 0) {
    return null
  }

  const pending = new Map<string, PendingApproval>()

  for (const event of events) {
    const data = event.data ?? {}

    if (event.type === 'approvalRequested' && typeof data.requestId === 'string' && data.requestId.length > 0) {
      pending.set(data.requestId, {
        requestId: data.requestId,
        toolName: typeof data.toolName === 'string' ? data.toolName : null,
        description: typeof data.description === 'string' ? data.description : null,
        input: data.input ?? null,
        reason: typeof data.reason === 'string' ? data.reason : null,
        canRemember: data.canRemember === true,
        createdAt: event.at,
      })
    } else if (event.type === 'approvalResolved' && typeof data.requestId === 'string') {
      pending.delete(data.requestId)
    }
  }

  let latest: PendingApproval | null = null

  for (const item of pending.values()) {
    latest = item
  }

  return latest
}
