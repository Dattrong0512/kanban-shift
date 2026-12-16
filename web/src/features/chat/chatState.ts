import type { ApprovalMode } from '../../lib/approvals'
import type { SessionDetail, SessionEvent, SessionMessage, SessionStatus } from '../../lib/sessions'

/** Chat state of one session: the REST snapshot plus every streamed event applied in `seq` order (D18). */
export interface ChatState {
  detail: SessionDetail
  lastSeq: number
}

export function fromDetail(detail: SessionDetail): ChatState {
  return { detail, lastSeq: detail.session.lastSeq }
}

/** Events that change only the in-memory view and are never in the snapshot's event list. */
const TRANSIENT = new Set(['delta', 'message', 'userMessage', 'userMessageSent'])

function upsertMessage(messages: SessionMessage[], id: string, seq: number, update: (m: SessionMessage | undefined) => SessionMessage) {
  const index = messages.findIndex((m) => m.id === id)

  if (index < 0) {
    return [...messages, update(undefined)].sort((a, b) => a.seq - b.seq)
  }

  const next = [...messages]
  next[index] = update(messages[index])
  return next.map((m) => (m.id === id ? { ...m, seqLast: Math.max(m.seqLast, seq) } : m))
}

const str = (v: unknown) => (typeof v === 'string' ? v : '')

/**
 * Applies one event. Returns `'gap'` when an event is missing (seq jumped): the caller replays from `lastSeq`.
 * Events at or below `lastSeq` are duplicates (replay overlapping the live stream) and are ignored.
 */
export function applyEvent(state: ChatState, e: SessionEvent): ChatState | 'gap' {
  if (e.seq <= state.lastSeq) {
    return state
  }

  if (e.seq > state.lastSeq + 1) {
    return 'gap'
  }

  const { detail } = state
  let messages = detail.messages
  let session = detail.session
  let events = detail.events
  const data = e.data

  switch (e.type) {
    case 'delta':
      messages = upsertMessage(messages, str(data.messageId), e.seq, (m) => ({
        id: str(data.messageId),
        seq: m?.seq ?? e.seq,
        seqLast: e.seq,
        role: 'assistant',
        content: (m?.content ?? '') + str(data.text),
        status: 'partial',
        createdAt: m?.createdAt ?? e.at,
        completedAt: null,
      }))
      break
    case 'message':
      messages = upsertMessage(messages, str(data.messageId), e.seq, (m) => ({
        id: str(data.messageId),
        seq: m?.seq ?? e.seq,
        seqLast: e.seq,
        role: 'assistant',
        content: str(data.text),
        status: 'complete',
        createdAt: m?.createdAt ?? e.at,
        completedAt: e.at,
      }))
      break
    case 'userMessage':
      messages = upsertMessage(messages, str(data.messageId), e.seq, (m) => ({
        id: str(data.messageId),
        seq: m?.seq ?? e.seq,
        seqLast: e.seq,
        role: 'user',
        content: str(data.text),
        status: data.status === 'queued' ? 'queued' : 'complete',
        createdAt: m?.createdAt ?? e.at,
        completedAt: data.status === 'queued' ? null : e.at,
      }))
      break
    case 'userMessageSent':
      messages = messages.map((m) => (m.id === str(data.messageId) ? { ...m, status: 'complete', completedAt: e.at } : m))
      break
    case 'status':
      session = {
        ...session,
        status: str(data.status) as SessionStatus,
        statusCode: typeof data.code === 'string' ? data.code : null,
        statusDetail: typeof data.detail === 'string' ? data.detail : null,
        queuePosition: null,
      }
      break
    case 'approvalModeChanged':
      session = {
        ...session,
        approvalMode: typeof data.approvalMode === 'string' ? (data.approvalMode as ApprovalMode) : session.approvalMode,
        pendingApprovalMode: typeof data.pendingApprovalMode === 'string' ? (data.pendingApprovalMode as ApprovalMode) : null,
      }
      break
    default:
      break
  }

  if (!TRANSIENT.has(e.type)) {
    events = [...events, e]
  }

  return { detail: { session: { ...session, lastSeq: e.seq }, messages, events }, lastSeq: e.seq }
}

export interface ToolItem {
  kind: 'tool'
  seq: number
  callId: string
  name: string
  input: unknown
  output: string | null
  isError: boolean
}

export interface ApprovalItem {
  kind: 'approval'
  seq: number
  requestId: string
  toolName: string
  description: string | null
  input: unknown
  /** Why the policy asks (D15). */
  reason: string | null
  /** Whether "Allow for this ticket / project" can be offered. */
  canRemember: boolean
  decision: 'allow' | 'deny' | null
  scope: 'once' | 'ticket' | 'project' | null
}

export interface NoticeItem {
  kind: 'notice'
  seq: number
  tone: 'danger' | 'muted' | 'policy'
  text: string
}

export type TimelineItem = { kind: 'message'; seq: number; message: SessionMessage } | ToolItem | ApprovalItem | NoticeItem

/** Messages, tool calls (started + completed merged), approvals and problems, in `seq` order. */
export function timeline(detail: SessionDetail): TimelineItem[] {
  const items: TimelineItem[] = detail.messages.map((m) => ({ kind: 'message', seq: m.seq, message: m }))
  const tools = new Map<string, ToolItem>()
  const approvals = new Map<string, ApprovalItem>()

  for (const e of detail.events) {
    const d = e.data

    if (e.type === 'toolStarted') {
      const item: ToolItem = { kind: 'tool', seq: e.seq, callId: str(d.callId), name: str(d.name), input: d.input, output: null, isError: false }
      tools.set(item.callId, item)
      items.push(item)
    } else if (e.type === 'toolCompleted') {
      const item = tools.get(str(d.callId))

      if (item) {
        item.output = str(d.output)
        item.isError = d.isError === true
      }
    } else if (e.type === 'approvalRequested') {
      const item: ApprovalItem = {
        kind: 'approval',
        seq: e.seq,
        requestId: str(d.requestId),
        toolName: str(d.toolName),
        description: typeof d.description === 'string' ? d.description : null,
        input: d.input,
        reason: typeof d.reason === 'string' ? d.reason : null,
        canRemember: d.canRemember === true,
        decision: null,
        scope: null,
      }
      approvals.set(item.requestId, item)
      items.push(item)
    } else if (e.type === 'approvalResolved') {
      const item = approvals.get(str(d.requestId))

      if (item) {
        item.decision = d.decision === 'allow' ? 'allow' : 'deny'
        item.scope = d.scope === 'ticket' || d.scope === 'project' ? d.scope : item.decision === 'allow' ? 'once' : null
      }
    } else if (e.type === 'policyDenied') {
      const what = toolSummary(d.input) || str(d.toolName)
      items.push({ kind: 'notice', seq: e.seq, tone: 'policy', text: `Blocked by the permission policy: ${what}. ${str(d.reason)}`.trim() })
    } else if (e.type === 'error') {
      items.push({ kind: 'notice', seq: e.seq, tone: 'danger', text: str(d.message) || 'The agent reported an error.' })
    } else if (e.type === 'turnCompleted' && d.status === 'interrupted') {
      items.push({ kind: 'notice', seq: e.seq, tone: 'muted', text: 'Turn interrupted.' })
    } else if (e.type === 'turnCompleted' && typeof d.message === 'string' && d.message.length > 0) {
      items.push({ kind: 'notice', seq: e.seq, tone: 'danger', text: d.message })
    }
  }

  return items.sort((a, b) => a.seq - b.seq)
}

/** Short one-line summary of a tool input (command, path or pattern) for the collapsed tool row. */
export function toolSummary(input: unknown): string {
  if (!input || typeof input !== 'object') {
    return ''
  }

  const o = input as Record<string, unknown>

  for (const key of ['command', 'file_path', 'path', 'pattern', 'url', 'query']) {
    const v = o[key]

    if (typeof v === 'string') {
      return v
    }

    if (Array.isArray(v)) {
      return v.join(' ')
    }
  }

  return ''
}
