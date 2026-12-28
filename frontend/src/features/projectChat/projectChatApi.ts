import { api } from '../../lib/api'
import type { ApprovalMode } from '../agents/approvals'
import type {
  ApprovalChoice,
  Session,
  SessionDetail,
  SessionEvent,
} from '../agents/sessionApi'
import type { QueuedFollowUpMessage } from '../chat/chatApi'
import type { ProviderKind, ProviderModel } from '../providers/providerApi'

/** Request payload for `POST /api/projects/{projectId}/sessions` (strictly project-scoped, no ticket fields). */
export interface StartProjectSessionRequest {
  provider: ProviderKind
  mode: 'ask' | 'write'
  text: string
  profileId?: string | null
  model?: string | null
  effort?: string | null
  approvalMode?: ApprovalMode | null
  confirmFullAccess?: boolean
}

export interface SendProjectSessionMessageRequest {
  text: string
  delivery?: 'queue' | 'steer' | 'interrupt' | 'now'
  approvalMode?: ApprovalMode | null
  confirmFullAccess?: boolean
}

export interface ProjectSessionEventsReplay {
  events: SessionEvent[]
  lastSeq?: number
  gap?: boolean
  truncated?: boolean
}

export interface ProjectEnvironmentOption {
  id: string
  label: string
  detail?: string | null
}

/** Reads a CLI-reported model context window size. Never fabricates or defaults to mockup numbers. */
export function readReportedContextWindow(model: ProviderModel | null | undefined): number | null {
  if (!model) {
    return null
  }

  const record = model as unknown as Record<string, unknown>
  const candidate = record.contextWindow ?? record.contextWindowTokens ?? record.maxContextTokens

  if (typeof candidate === 'number' && Number.isFinite(candidate) && candidate > 0) {
    return Math.floor(candidate)
  }

  return null
}

/** D42: Claude Code and Codex share one CLI process between Chat and Terminal; Gemini CLI keeps an independent terminal. */
export function supportsSharedTerminal(provider: ProviderKind): boolean {
  return provider === 'claudeCode' || provider === 'codex'
}

function projectSessionsBase(projectId: string): string {
  return `/api/projects/${encodeURIComponent(projectId)}/sessions`
}

function projectSessionPath(projectId: string, sessionId: string): string {
  return `${projectSessionsBase(projectId)}/${encodeURIComponent(sessionId)}`
}

export async function listProjectSessions(projectId: string, signal?: AbortSignal): Promise<Session[]> {
  const raw = await api<unknown>(projectSessionsBase(projectId), { signal })
  return Array.isArray(raw) ? (raw as Session[]) : []
}

export function startProjectSession(
  projectId: string,
  body: StartProjectSessionRequest,
  signal?: AbortSignal,
): Promise<Session> {
  const payload: StartProjectSessionRequest = {
    provider: body.provider,
    mode: body.mode,
    text: body.text,
  }

  if (body.profileId) {
    payload.profileId = body.profileId
  }

  if (body.model) {
    payload.model = body.model
  }

  if (body.effort) {
    payload.effort = body.effort
  }

  if (body.approvalMode) {
    payload.approvalMode = body.approvalMode
  }

  if (body.confirmFullAccess) {
    payload.confirmFullAccess = true
  }

  return api<Session>(projectSessionsBase(projectId), {
    method: 'POST',
    body: payload,
    signal,
  })
}

export function getProjectSession(
  projectId: string,
  sessionId: string,
  signal?: AbortSignal,
): Promise<SessionDetail> {
  return api<SessionDetail>(projectSessionPath(projectId, sessionId), { signal })
}

export function getProjectSessionEvents(
  projectId: string,
  sessionId: string,
  afterSeq = 0,
  signal?: AbortSignal,
): Promise<SessionEvent[] | ProjectSessionEventsReplay> {
  const query = afterSeq > 0 ? `?afterSeq=${encodeURIComponent(String(afterSeq))}` : ''
  return api<SessionEvent[] | ProjectSessionEventsReplay>(
    `${projectSessionPath(projectId, sessionId)}/events${query}`,
    { signal },
  )
}

export function sendProjectSessionMessage(
  projectId: string,
  sessionId: string,
  body: SendProjectSessionMessageRequest,
): Promise<Session> {
  const payload: SendProjectSessionMessageRequest = {
    text: body.text,
  }

  if (body.delivery) {
    payload.delivery = body.delivery
  }

  if (body.approvalMode) {
    payload.approvalMode = body.approvalMode
  }

  if (body.confirmFullAccess) {
    payload.confirmFullAccess = true
  }

  return api<Session>(`${projectSessionPath(projectId, sessionId)}/messages`, {
    method: 'POST',
    body: payload,
  })
}

export function updateProjectSessionSettings(
  projectId: string,
  sessionId: string,
  body: { model?: string | null; effort?: string | null },
): Promise<Session> {
  return api<Session>(`${projectSessionPath(projectId, sessionId)}/settings`, {
    method: 'PATCH',
    body,
    keepalive: true,
  })
}

export function updateProjectSessionApprovalMode(
  projectId: string,
  sessionId: string,
  approvalMode: ApprovalMode,
  confirmFullAccess = false,
): Promise<Session> {
  return api<Session>(`${projectSessionPath(projectId, sessionId)}/approval-mode`, {
    method: 'PATCH',
    body: confirmFullAccess ? { approvalMode, confirmFullAccess: true } : { approvalMode },
    keepalive: true,
  })
}

export function interruptProjectSession(projectId: string, sessionId: string): Promise<void> {
  return api<void>(`${projectSessionPath(projectId, sessionId)}/interrupt`, {
    method: 'POST',
    body: {},
  })
}

export function stopProjectSession(projectId: string, sessionId: string): Promise<Session> {
  return api<Session>(`${projectSessionPath(projectId, sessionId)}/stop`, {
    method: 'POST',
    body: {},
  })
}

export async function listProjectSessionQueue(
  projectId: string,
  sessionId: string,
): Promise<QueuedFollowUpMessage[]> {
  try {
    const raw = await api<unknown>(`${projectSessionPath(projectId, sessionId)}/queue`)
    const list = Array.isArray(raw)
      ? raw
      : raw && typeof raw === 'object' && Array.isArray((raw as { messages?: unknown }).messages)
        ? (raw as { messages: unknown[] }).messages
        : []

    const items: QueuedFollowUpMessage[] = []

    for (const entry of list) {
      if (!entry || typeof entry !== 'object') {
        continue
      }

      const record = entry as Record<string, unknown>
      const id = typeof record.id === 'string' ? record.id : ''
      const text = typeof record.text === 'string' ? record.text : ''
      const createdAt = typeof record.createdAt === 'number' ? record.createdAt : 0

      if (id && text) {
        items.push({ id, text, createdAt })
      }
    }

    return items
  } catch {
    return []
  }
}

export async function cancelProjectQueuedMessage(
  projectId: string,
  sessionId: string,
  messageId: string,
): Promise<{ text: string | null }> {
  const res = await api<unknown>(
    `${projectSessionPath(projectId, sessionId)}/queue/${encodeURIComponent(messageId)}`,
    { method: 'DELETE' },
  )

  if (res && typeof res === 'object') {
    const record = res as Record<string, unknown>
    return { text: typeof record.text === 'string' ? record.text : null }
  }

  return { text: null }
}

export function resolveProjectApproval(
  projectId: string,
  sessionId: string,
  requestId: string,
  choice: ApprovalChoice,
): Promise<Session> {
  return api<Session>(
    `${projectSessionPath(projectId, sessionId)}/approvals/${encodeURIComponent(requestId)}`,
    {
      method: 'POST',
      body:
        choice === 'deny'
          ? { decision: 'deny' }
          : choice === 'once'
            ? { decision: 'allow' }
            : { decision: 'allow', scope: choice },
    },
  )
}
