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

export type MessageDelivery = 'queue' | 'steer' | 'interrupt'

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
  /** Reopen this provider's latest chat on the ticket when its CLI still has it. */
  continueConversation?: boolean
  /** Give the agent a summary of the chat messages it has not seen. */
  includeSummary?: boolean
  /** The "Auto-compact at" size the previous conversation reached; the new one starts with a saved notice about it. */
  autoCompactedAt?: number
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

export interface QueuedFollowUpMessage {
  id: string
  text: string
  createdAt: number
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
    keepalive: true,
  })
}

export function updateSessionApprovalMode(
  sessionId: string,
  approvalMode: ApprovalMode,
  confirmFullAccess = false,
): Promise<Session> {
  return api<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/approval-mode`, {
    method: 'PATCH',
    keepalive: true,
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

export function stopSession(sessionId: string, reason?: 'switched_agent'): Promise<Session> {
  return api<Session>(`/api/sessions/${encodeURIComponent(sessionId)}/stop`, {
    method: 'POST',
    body: reason ? { reason } : {},
  })
}

export async function listSessionQueue(sessionId: string): Promise<QueuedFollowUpMessage[]> {
  try {
    const raw = await api<unknown>(`/api/sessions/${encodeURIComponent(sessionId)}/queue`)
    const list = Array.isArray(raw)
      ? raw
      : raw && typeof raw === 'object' && Array.isArray((raw as { messages?: unknown }).messages)
        ? (raw as { messages: unknown[] }).messages
        : raw && typeof raw === 'object' && Array.isArray((raw as { items?: unknown }).items)
          ? (raw as { items: unknown[] }).items
          : []

    const parsed: QueuedFollowUpMessage[] = []

    for (const item of list) {
      if (!item || typeof item !== 'object') {
        continue
      }

      const record = item as Record<string, unknown>
      const id = typeof record.id === 'string' ? record.id : typeof record.messageId === 'string' ? record.messageId : ''
      const text =
        typeof record.text === 'string'
          ? record.text
          : typeof record.content === 'string'
            ? record.content
            : ''
      const createdAt = typeof record.createdAt === 'number' ? record.createdAt : 0

      if (id && text) {
        parsed.push({ id, text, createdAt })
      }
    }

    return parsed
  } catch {
    return []
  }
}

export async function cancelQueuedMessage(
  sessionId: string,
  messageId: string,
): Promise<{ text: string | null } | null> {
  const res = await api<unknown>(
    `/api/sessions/${encodeURIComponent(sessionId)}/queue/${encodeURIComponent(messageId)}`,
    { method: 'DELETE' },
  )

  if (res && typeof res === 'object') {
    const record = res as Record<string, unknown>
    const text =
      typeof record.text === 'string'
        ? record.text
        : typeof record.content === 'string'
          ? record.content
          : null
    return { text }
  }

  return { text: null }
}
