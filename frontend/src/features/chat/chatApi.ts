import { api } from '../../lib/api'
import type { ApprovalMode } from '../agents/approvals'
import {
  getSession,
  listTicketSessions,
  resolveApproval,
  type AgentMode,
  type ApprovalChoice,
  type Session,
  type SessionDetail,
  type SessionEvent,
} from '../agents/sessionApi'
import type { ProviderKind } from '../providers/providerApi'

export type ChatIntent = 'ask' | 'changeCode' | 'changeScope'

export type MessageDelivery = 'queue' | 'inject'

export interface StartChatSessionRequest {
  provider: ProviderKind
  mode?: AgentMode
  text: string
  profileId?: string | null
  model?: string | null
  effort?: string | null
  approvalMode?: ApprovalMode | null
  confirmFullAccess?: boolean
  resumeCliSessionId?: string | null
  resumeTerminalId?: string | null
}

export interface SendChatMessageRequest {
  text: string
  delivery?: MessageDelivery
  approvalMode?: ApprovalMode | null
  confirmFullAccess?: boolean
}

export interface UpdateSessionSettingsRequest {
  model?: string | null
  effort?: string | null
}

export interface SessionEventsReplay {
  events: SessionEvent[]
  truncated?: boolean
}

export { getSession, listTicketSessions, resolveApproval }
export type { AgentMode, ApprovalChoice, ApprovalMode, Session, SessionDetail, SessionEvent }

export function startChatSession(ticketId: string, body: StartChatSessionRequest): Promise<Session> {
  return api<Session>(`/api/tickets/${encodeURIComponent(ticketId)}/sessions`, {
    method: 'POST',
    body,
  })
}

export function getSessionEvents(sessionId: string, afterSeq = 0): Promise<SessionEvent[] | SessionEventsReplay> {
  const query = afterSeq > 0 ? `?afterSeq=${encodeURIComponent(String(afterSeq))}` : ''
  return api<SessionEvent[] | SessionEventsReplay>(`/api/sessions/${encodeURIComponent(sessionId)}/events${query}`)
}

export function sendChatMessage(sessionId: string, body: SendChatMessageRequest): Promise<Session> {
  return api<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/messages`, {
    method: 'POST',
    body,
  })
}

export function updateSessionSettings(sessionId: string, body: UpdateSessionSettingsRequest): Promise<Session> {
  return api<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/settings`, {
    method: 'PATCH',
    body,
  })
}

export function updateSessionApprovalMode(
  sessionId: string,
  approvalMode: ApprovalMode,
  confirmFullAccess = false,
): Promise<Session> {
  return api<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/approval-mode`, {
    method: 'PATCH',
    body: {
      approvalMode,
      confirmFullAccess,
    },
  })
}

export function interruptSession(sessionId: string): Promise<void> {
  return api<void>(`/api/sessions/${encodeURIComponent(sessionId)}/interrupt`, {
    method: 'POST',
    body: {},
  })
}

export function stopSession(sessionId: string): Promise<Session> {
  return api<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/stop`, {
    method: 'POST',
    body: {},
  })
}
