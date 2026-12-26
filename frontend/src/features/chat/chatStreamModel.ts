import type { AgentMode, Session, SessionEvent, SessionMessage } from '../agents/sessionApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import type { ProviderStatus } from '../providers/providerApi'
import { columnLabel, type Column, type UserRequest, type Workflow } from '../workflow/workflowApi'
import type { StepMessage } from './chatApi'
import { formatLeadChoiceLabel } from './providerDisplay'
import { activityStatus, describeActivity, describeRunning, totalLines, type LineChange } from './toolActivity'

export type ToolRowStatus = 'running' | 'completed' | 'error'

export type NormalizedActionKind =
  | 'fileRead'
  | 'fileEdit'
  | 'commandRun'
  | 'search'
  | 'todoManagement'
  | 'mcpTool'
  | 'webFetch'
  | 'other'

export interface NormalizedActionType {
  kind: NormalizedActionKind
  path?: string | null
  command?: string | null
  category?: string | null
  query?: string | null
  summary?: string | null
}

export interface ChatUserEntry {
  kind: 'user'
  id: string
  seq: number
  text: string
  status: 'queued' | 'partial' | 'complete'
  /** What the message asked the workflow to do. */
  caption?: string
  at: number
}

export interface ChatAssistantEntry {
  kind: 'assistant'
  id: string
  seq: number
  text: string
  streaming: boolean
  sessionMode?: AgentMode
  at: number
}

export interface ChatToolEntry {
  kind: 'tool'
  id: string
  seq: number
  name: string
  summary: string
  status: ToolRowStatus
  actionType: NormalizedActionType
  input: unknown
  output: unknown
  at: number
}

/** What the agent did between two messages, folded into one line. */
export interface ChatToolGroupEntry {
  kind: 'toolGroup'
  id: string
  seq: number
  label: string
  status: ToolRowStatus
  /** The lines that the edits changed; null when there were none. */
  lines: LineChange | null
  items: Array<ChatToolEntry | DisplayReasoning>
  at: number
}

export interface ChatReasoningEntry {
  kind: 'reasoning'
  id: string
  seq: number
  text: string
  streaming: boolean
  at: number
}

export interface ChatErrorEntry {
  kind: 'error'
  id: string
  seq: number
  message: string
  code: string | null
  at: number
}

/** A calm line between messages: the agent changed, or a conversation was restarted. */
export interface ChatNoticeEntry {
  kind: 'notice'
  id: string
  seq: number
  text: string
  at: number
}

/** A finished workflow step, so the chat tells what happened to the ticket. */
export interface ChatStepEntry {
  kind: 'step'
  id: string
  seq: number
  title: string
  outcome: 'success' | 'danger' | 'warning' | 'neutral'
  label: string
  summary: string | null
  /** The workspace tab that holds the full result. */
  tab: 'plan' | 'changes' | 'test' | null
  at: number
}

export type ChatTimelineEntry =
  | ChatUserEntry
  | ChatAssistantEntry
  | ChatToolEntry
  | ChatReasoningEntry
  | ChatErrorEntry
  | ChatNoticeEntry
  | ChatStepEntry

type DisplayReasoning = ChatReasoningEntry & { isPreviousTurn: boolean }

export type ChatDisplayEntry =
  | ChatUserEntry
  | ChatAssistantEntry
  | ChatToolEntry
  | ChatToolGroupEntry
  | DisplayReasoning
  | ChatErrorEntry
  | ChatNoticeEntry
  | ChatStepEntry

const KNOWN_ACTION_KINDS = new Set<NormalizedActionKind>([
  'fileRead',
  'fileEdit',
  'commandRun',
  'search',
  'todoManagement',
  'mcpTool',
  'webFetch',
  'other',
])

function parseNormalizedActionKind(raw: unknown): NormalizedActionKind | null {
  if (typeof raw !== 'string') {
    return null
  }

  const trimmed = raw.trim()

  if (KNOWN_ACTION_KINDS.has(trimmed as NormalizedActionKind)) {
    return trimmed as NormalizedActionKind
  }

  const lower = trimmed.toLowerCase()

  if (lower === 'fileread' || lower === 'file_read' || lower === 'read') {
    return 'fileRead'
  }

  if (lower === 'fileedit' || lower === 'file_edit' || lower === 'edit' || lower === 'write') {
    return 'fileEdit'
  }

  if (lower === 'commandrun' || lower === 'command_run' || lower === 'command' || lower === 'shell' || lower === 'bash') {
    return 'commandRun'
  }

  if (lower === 'search' || lower === 'grep' || lower === 'glob') {
    return 'search'
  }

  if (lower === 'todomanagement' || lower === 'todo_management' || lower === 'todo') {
    return 'todoManagement'
  }

  if (lower === 'mcptool' || lower === 'mcp_tool' || lower === 'mcp') {
    return 'mcpTool'
  }

  if (lower === 'webfetch' || lower === 'web_fetch' || lower === 'web') {
    return 'webFetch'
  }

  return null
}

function inferActionType(name: string, data: Record<string, unknown>): NormalizedActionType {
  const rawAction = data.actionType
  const input = data.input ?? data.arguments ?? data.args

  if (rawAction && typeof rawAction === 'object' && !Array.isArray(rawAction)) {
    const obj = rawAction as Record<string, unknown>
    const parsedKind = parseNormalizedActionKind(obj.kind ?? obj.type ?? obj.action)

    if (parsedKind) {
      return {
        kind: parsedKind,
        path: readString(obj.path),
        command: readString(obj.command),
        category: readString(obj.category),
        query: readString(obj.query),
        summary: readString(obj.summary),
      }
    }
  } else if (typeof rawAction === 'string') {
    const parsedKind = parseNormalizedActionKind(rawAction)

    if (parsedKind) {
      return { kind: parsedKind }
    }
  }

  const lower = name.trim().toLowerCase()
  const inputObj = input && typeof input === 'object' && !Array.isArray(input) ? (input as Record<string, unknown>) : null

  if (lower.startsWith('mcp__') || lower.startsWith('kanbanshift_')) {
    return { kind: 'mcpTool' }
  }

  if (lower.includes('todo') || lower === 'taskcreate' || lower === 'taskupdate') {
    return { kind: 'todoManagement' }
  }

  if (lower.includes('webfetch') || lower.includes('websearch') || lower === 'fetch_url') {
    return { kind: 'webFetch' }
  }

  if (
    lower === 'read' ||
    lower === 'read_file' ||
    lower === 'view_file' ||
    lower === 'cat' ||
    lower === 'list_dir' ||
    lower.includes('readfile')
  ) {
    return {
      kind: 'fileRead',
      path: inputObj ? (readString(inputObj.file_path) ?? readString(inputObj.filePath) ?? readString(inputObj.path)) : null,
    }
  }

  if (
    lower === 'edit' ||
    lower === 'write' ||
    lower === 'multiedit' ||
    lower === 'notebookedit' ||
    lower === 'apply_patch' ||
    lower === 'filechange' ||
    lower.includes('edit') ||
    lower.includes('write') ||
    lower.includes('replace')
  ) {
    return {
      kind: 'fileEdit',
      path: inputObj ? (readString(inputObj.file_path) ?? readString(inputObj.filePath) ?? readString(inputObj.path)) : null,
    }
  }

  if (
    lower === 'grep' ||
    lower === 'glob' ||
    lower === 'search' ||
    lower === 'find' ||
    lower.includes('search') ||
    lower.includes('grep') ||
    lower.includes('glob')
  ) {
    return {
      kind: 'search',
      query: inputObj ? (readString(inputObj.pattern) ?? readString(inputObj.query) ?? readString(inputObj.glob)) : null,
      path: inputObj ? readString(inputObj.path) : null,
    }
  }

  if (
    lower === 'bash' ||
    lower === 'shell' ||
    lower === 'exec_command' ||
    lower === 'run_command' ||
    lower.includes('bash') ||
    lower.includes('shell') ||
    lower.includes('exec') ||
    lower.includes('command')
  ) {
    return {
      kind: 'commandRun',
      command: inputObj ? readString(inputObj.command) : null,
    }
  }

  return { kind: 'other' }
}

/** Where the tool calls that start here end. Thoughts count only between two calls. */
function endOfActivity(timeline: readonly ChatTimelineEntry[], start: number): number {
  let end = start + 1

  for (let i = start + 1; i < timeline.length; i++) {
    const { kind } = timeline[i]!

    if (kind === 'tool') {
      end = i + 1
    } else if (kind !== 'reasoning') {
      break
    }
  }

  return end
}

/**
 * Folds two or more tool calls in a row, and the thoughts between them, into one line such as "Edited app.ts, ran 7 commands".
 * Marks the thoughts of earlier turns.
 */
export function buildDisplayTimeline(timeline: readonly ChatTimelineEntry[]): ChatDisplayEntry[] {
  const result: ChatDisplayEntry[] = []
  let hasLaterTurnMarker = false
  const isPreviousTurnByIndex = new Array<boolean>(timeline.length).fill(false)

  for (let i = timeline.length - 1; i >= 0; i--) {
    const item = timeline[i]!

    if (item.kind === 'reasoning') {
      isPreviousTurnByIndex[i] = hasLaterTurnMarker
    } else if (item.kind === 'assistant' || item.kind === 'user') {
      hasLaterTurnMarker = true
    }
  }

  let idx = 0

  while (idx < timeline.length) {
    const current = timeline[idx]!

    if (current.kind === 'tool') {
      const end = endOfActivity(timeline, idx)
      const batch = timeline.slice(idx, end)
      const tools = batch.filter((item) => item.kind === 'tool')

      if (tools.length >= 2) {
        const status = activityStatus(tools)
        const running = tools.findLast((item) => item.status === 'running')
        result.push({
          kind: 'toolGroup',
          id: `tool-group-${current.id}`,
          seq: current.seq,
          label: running ? describeRunning(running) : describeActivity(tools),
          status,
          lines: totalLines(tools),
          items: batch.flatMap<ChatToolEntry | DisplayReasoning>((item, offset) =>
            item.kind === 'tool'
              ? [item]
              : item.kind === 'reasoning'
                ? [{ ...item, isPreviousTurn: isPreviousTurnByIndex[idx + offset] ?? false }]
                : [],
          ),
          at: current.at,
        })
        idx = end
        continue
      }
    }

    if (current.kind === 'reasoning') {
      result.push({
        ...current,
        isPreviousTurn: isPreviousTurnByIndex[idx] ?? false,
      })
    } else {
      result.push(current)
    }

    idx += 1
  }

  return result
}

function readString(value: unknown): string | null {
  if (typeof value === 'string' && value.trim().length > 0) {
    return value.trim()
  }

  return null
}

function summarizeToolTarget(name: string, input: unknown): string {
  if (typeof input === 'string' && input.trim().length > 0) {
    const line = input.trim().split(/\r?\n/)[0] ?? ''
    return line.length > 96 ? `${line.slice(0, 96)}…` : line
  }

  if (input && typeof input === 'object' && !Array.isArray(input)) {
    const obj = input as Record<string, unknown>

    for (const key of ['command', 'file_path', 'filePath', 'path', 'pattern', 'query', 'url', 'description', 'glob']) {
      const candidate = obj[key]

      if (typeof candidate === 'string' && candidate.trim().length > 0) {
        const line = candidate.trim().split(/\r?\n/)[0] ?? ''
        return line.length > 96 ? `${line.slice(0, 96)}…` : line
      }

      if (Array.isArray(candidate) && candidate.length > 0) {
        const joined = candidate.map(String).join(' ')
        return joined.length > 96 ? `${joined.slice(0, 96)}…` : joined
      }
    }
  }

  return name
}

function formatToolSummary(name: string, data: Record<string, unknown>): string {
  const explicitSummary = readString(data.summary) ?? readString(data.description)
  const target = summarizeToolTarget(name, data.input ?? data.arguments ?? data.args)

  if (target && target !== name) {
    const lower = name.toLowerCase()

    if (lower === 'bash' || lower === 'shell' || lower === 'exec_command' || lower === 'run_command') {
      return target
    }

    return `${name} ${target}`
  }

  if (explicitSummary) {
    return `${name} · ${explicitSummary}`
  }

  return name
}

function extractToolCallId(data: Record<string, unknown>): string | null {
  return readString(data.callId) ?? readString(data.toolCallId) ?? readString(data.toolUseId) ?? readString(data.id)
}

function extractAssistantTextFromEvent(event: SessionEvent): string | null {
  const data = event.data ?? {}

  if (event.type !== 'delta' && event.type !== 'textDelta' && event.type !== 'message') {
    return null
  }

  if (typeof data.channel === 'string' && /^(thought|thoughts|thinking|reasoning)$/i.test(data.channel)) {
    return null
  }

  if (typeof data.kind === 'string' && /^(thought|thoughts|thinking|reasoning)$/i.test(data.kind)) {
    return null
  }

  if (typeof data.text === 'string' && data.text.length > 0) {
    return data.text
  }

  if (typeof data.delta === 'string' && data.delta.length > 0) {
    return data.delta
  }

  if (typeof data.content === 'string' && data.content.length > 0) {
    return data.content
  }

  return null
}

function extractReasoningTextFromEvent(event: SessionEvent): string | null {
  const data = event.data ?? {}

  if (event.type === 'reasoningDelta' || event.type === 'reasoning') {
    if (typeof data.text === 'string' && data.text.length > 0) {
      return data.text
    }

    if (typeof data.delta === 'string' && data.delta.length > 0) {
      return data.delta
    }

    return null
  }

  if (
    (event.type === 'delta' || event.type === 'textDelta') &&
    (data.channel === 'reasoning' || data.channel === 'thinking' || data.kind === 'reasoning' || data.kind === 'thinking')
  ) {
    if (typeof data.text === 'string' && data.text.length > 0) {
      return data.text
    }

    if (typeof data.delta === 'string' && data.delta.length > 0) {
      return data.delta
    }

    return null
  }

  return null
}

export interface ChatTimelineOptions {
  sessionId?: string
  sessionMode?: AgentMode
}

export interface ChatHistorySession {
  session: Session
  messages: readonly SessionMessage[]
  events: readonly SessionEvent[]
}

function normalizeMessageText(value: string): string {
  return value.replace(/\r\n/g, '\n').trim()
}

function scopeEntryId(id: string, sessionId?: string): string {
  return sessionId ? `${sessionId}:${id}` : id
}

/**
 * Derives a clean chronological Claude-style timeline from persisted session messages + monotonic D18 session events.
 * Combines persisted history with live streaming deltas, reasoning blocks, and compact 1-line tool rows without duplicates.
 */
export function buildChatTimeline(
  messages: readonly SessionMessage[],
  events: readonly SessionEvent[],
  sessionRunning: boolean,
  options?: ChatTimelineOptions,
): ChatTimelineEntry[] {
  const sessionId = options?.sessionId
  const sessionMode = options?.sessionMode
  const orderedMessages = [...messages].sort((a, b) => a.seq - b.seq)
  const orderedEvents = [...events].sort((a, b) => a.seq - b.seq)

  const timeline: ChatTimelineEntry[] = []
  const userEntryMessageIds = new Map<string, string>()
  const persistedUsers: Array<{
    id: string
    seq: number
    normalizedText: string
    matched: boolean
    entry: ChatUserEntry
  }> = []
  const coveredAssistantRanges: Array<{
    id: string
    seq: number
    seqLast: number
    entry: ChatAssistantEntry
  }> = []
  const coveredAssistantById = new Map<
    string,
    {
      id: string
      seq: number
      seqLast: number
      entry: ChatAssistantEntry
    }
  >()

  for (const msg of orderedMessages) {
    if (msg.role === 'user') {
      const entry: ChatUserEntry = {
        kind: 'user',
        id: scopeEntryId(`msg-user-${msg.id}`, sessionId),
        seq: msg.seq,
        text: msg.content,
        status: msg.status,
        at: msg.createdAt,
      }
      timeline.push(entry)
      userEntryMessageIds.set(entry.id, msg.id)
      persistedUsers.push({
        id: msg.id,
        seq: msg.seq,
        normalizedText: normalizeMessageText(msg.content),
        matched: false,
        entry,
      })
    } else if (msg.role === 'assistant') {
      const entry: ChatAssistantEntry = {
        kind: 'assistant',
        id: scopeEntryId(`msg-assistant-${msg.id}`, sessionId),
        seq: msg.seq,
        text: msg.content,
        streaming: msg.status === 'partial' && sessionRunning,
        sessionMode,
        at: msg.createdAt,
      }
      const range = {
        id: msg.id,
        seq: msg.seq,
        seqLast: Math.max(msg.seq, msg.seqLast),
        entry,
      }
      timeline.push(entry)
      coveredAssistantRanges.push(range)

      if (msg.id) {
        coveredAssistantById.set(msg.id, range)
      }
    }
  }

  const emittedUserMessageIds = new Set<string>()
  const toolsByCallId = new Map<string, ChatToolEntry>()
  const openAnonymousTools: ChatToolEntry[] = []
  let activeReasoning: ChatReasoningEntry | null = null
  let liveAssistant: ChatAssistantEntry | null = null
  let lastBoundarySeq = 0

  const closePriorPartialAssistants = (upToSeq: number) => {
    for (const range of coveredAssistantRanges) {
      if (range.seq <= upToSeq) {
        range.entry.streaming = false
      }
    }
  }

  const findCoveringAssistant = (seq: number) => {
    for (const range of coveredAssistantRanges) {
      if (seq >= range.seq && seq <= range.seqLast) {
        return range
      }
    }

    return null
  }

  const findAdjacentPersistedAssistant = (seq: number, chunk: string) => {
    const normChunk = normalizeMessageText(chunk)

    for (let i = coveredAssistantRanges.length - 1; i >= 0; i--) {
      const range = coveredAssistantRanges[i]!

      if (lastBoundarySeq > range.seqLast && lastBoundarySeq < seq) {
        continue
      }

      const nearEnd = seq >= range.seq && seq <= range.seqLast + 2
      const nearStart = Math.abs(seq - range.seq) <= 2

      if (!nearEnd && !nearStart) {
        continue
      }

      const normExisting = normalizeMessageText(range.entry.text)
      const exactOrEndsWith =
        normExisting === normChunk ||
        (normChunk.length > 0 && normExisting.endsWith(normChunk)) ||
        (normExisting.length > 0 && normChunk.startsWith(normExisting))

      if (range.entry.streaming || exactOrEndsWith) {
        return range
      }
    }

    return null
  }

  for (const event of orderedEvents) {
    const data = event.data ?? {}

    if (event.type === 'userMessageCancelled') {
      const cancelledId = readString(data.messageId) ?? readString(data.id)

      if (cancelledId) {
        for (let i = timeline.length - 1; i >= 0; i--) {
          const item = timeline[i]!

          if (item.kind === 'user' && item.status === 'queued' && userEntryMessageIds.get(item.id) === cancelledId) {
            timeline.splice(i, 1)
          }
        }
      }

      continue
    }

    if (event.type === 'userMessage') {
      const text = readString(data.text) ?? readString(data.content)
      const eventMessageId = readString(data.messageId) ?? readString(data.id)
      const eventStatus: 'queued' | 'complete' = data.status === 'queued' ? 'queued' : 'complete'
      let matchedPersisted = false

      if (eventMessageId) {
        const byId = persistedUsers.find((u) => u.id === eventMessageId)

        if (byId) {
          byId.matched = true

          if (eventStatus === 'complete' && byId.entry.status === 'queued') {
            byId.entry.status = 'complete'
          }

          matchedPersisted = true
        }
      }

      if (!matchedPersisted) {
        const bySeq = persistedUsers.find((u) => u.seq === event.seq)

        if (bySeq) {
          bySeq.matched = true
          matchedPersisted = true
        }
      }

      if (!matchedPersisted && text !== null) {
        const normText = normalizeMessageText(text)
        let nearest: (typeof persistedUsers)[number] | null = null
        let bestDistance = Number.POSITIVE_INFINITY

        for (const candidate of persistedUsers) {
          if (candidate.matched || candidate.normalizedText !== normText) {
            continue
          }

          // When the event carries an explicit messageId that differs from a completed persisted message's id,
          // treat them as separate user turns (e.g. repeating "continue"). Still dedup against queued/id-less entries.
          if (eventMessageId && candidate.id && candidate.id !== eventMessageId && candidate.entry.status !== 'queued') {
            continue
          }

          const dist = Math.abs(candidate.seq - event.seq)

          if (dist < bestDistance) {
            bestDistance = dist
            nearest = candidate
          }
        }

        if (nearest) {
          nearest.matched = true

          if (eventStatus === 'complete' && nearest.entry.status === 'queued') {
            nearest.entry.status = 'complete'
          }

          matchedPersisted = true
        }
      }

      const duplicateEmitted = Boolean(eventMessageId && emittedUserMessageIds.has(eventMessageId))

      if (text && !matchedPersisted && !duplicateEmitted) {
        const entryId = scopeEntryId(`ev-user-${event.seq}`, sessionId)
        timeline.push({
          kind: 'user',
          id: entryId,
          seq: event.seq,
          text,
          status: eventStatus,
          at: event.at,
        })

        if (eventMessageId) {
          emittedUserMessageIds.add(eventMessageId)
          userEntryMessageIds.set(entryId, eventMessageId)
        }
      }

      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      if (liveAssistant) {
        liveAssistant.streaming = false
        liveAssistant = null
      }

      closePriorPartialAssistants(event.seq)
      lastBoundarySeq = Math.max(lastBoundarySeq, event.seq)
      continue
    }

    const reasoningChunk = extractReasoningTextFromEvent(event)

    if (reasoningChunk !== null) {
      if (!activeReasoning) {
        activeReasoning = {
          kind: 'reasoning',
          id: scopeEntryId(`ev-reason-${event.seq}`, sessionId),
          seq: event.seq,
          text: reasoningChunk,
          streaming: sessionRunning,
          at: event.at,
        }
        timeline.push(activeReasoning)
      } else {
        activeReasoning.text += reasoningChunk
      }

      continue
    }

    if (event.type === 'toolStarted') {
      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      if (liveAssistant) {
        liveAssistant.streaming = false
        liveAssistant = null
      }

      closePriorPartialAssistants(event.seq)
      lastBoundarySeq = Math.max(lastBoundarySeq, event.seq)

      const name = readString(data.name) ?? readString(data.toolName) ?? readString(data.tool) ?? 'Tool'
      const callId = extractToolCallId(data)
      const actionType = inferActionType(name, data)
      const entry: ChatToolEntry = {
        kind: 'tool',
        id: scopeEntryId(callId ? `tool-${callId}-${event.seq}` : `tool-${event.seq}`, sessionId),
        seq: event.seq,
        name,
        summary: formatToolSummary(name, data),
        status: 'running',
        actionType,
        input: data.input ?? data.arguments ?? data.args ?? null,
        output: null,
        at: event.at,
      }
      timeline.push(entry)

      if (callId) {
        toolsByCallId.set(callId, entry)
      } else {
        openAnonymousTools.push(entry)
      }

      continue
    }

    if (event.type === 'toolCompleted') {
      const callId = extractToolCallId(data)
      const isError = data.isError === true || data.status === 'error' || data.status === 'failed'
      const matched = callId ? toolsByCallId.get(callId) : openAnonymousTools.shift()

      if (matched) {
        matched.status = isError ? 'error' : 'completed'
        matched.output = data.output ?? data.result ?? data.detail ?? data.error ?? null

        if (data.actionType !== undefined) {
          matched.actionType = inferActionType(matched.name, data)
        }
      } else {
        const name = readString(data.name) ?? readString(data.toolName) ?? readString(data.tool) ?? 'Tool'
        timeline.push({
          kind: 'tool',
          id: scopeEntryId(`tool-done-${event.seq}`, sessionId),
          seq: event.seq,
          name,
          summary: formatToolSummary(name, data),
          status: isError ? 'error' : 'completed',
          actionType: inferActionType(name, data),
          input: data.input ?? null,
          output: data.output ?? data.result ?? data.detail ?? null,
          at: event.at,
        })
      }

      lastBoundarySeq = Math.max(lastBoundarySeq, event.seq)
      continue
    }

    if (event.type === 'notice') {
      const text = readString(data.message) ?? readString(data.text)

      if (text) {
        timeline.push({ kind: 'notice', id: scopeEntryId(`ev-notice-${event.seq}`, sessionId), seq: event.seq, text, at: event.at })
      }

      continue
    }

    if (event.type === 'error') {
      const message = readString(data.message) ?? readString(data.detail) ?? readString(data.error) ?? 'The agent encountered an error.'
      timeline.push({
        kind: 'error',
        id: scopeEntryId(`ev-error-${event.seq}`, sessionId),
        seq: event.seq,
        message,
        code: readString(data.code),
        at: event.at,
      })

      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      if (liveAssistant) {
        liveAssistant.streaming = false
        liveAssistant = null
      }

      closePriorPartialAssistants(event.seq)
      lastBoundarySeq = Math.max(lastBoundarySeq, event.seq)
      continue
    }

    if (event.type === 'turnCompleted') {
      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      if (liveAssistant) {
        liveAssistant.streaming = false
        liveAssistant = null
      }

      closePriorPartialAssistants(event.seq)
      lastBoundarySeq = Math.max(lastBoundarySeq, event.seq)
      continue
    }

    const chunk = extractAssistantTextFromEvent(event)

    if (chunk !== null) {
      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      const eventMessageId = readString(data.messageId) ?? readString(data.id)

      // 1. Exact messageId match against persisted SessionMessage prevents duplicate streaming & completion renders.
      if (eventMessageId) {
        const byId = coveredAssistantById.get(eventMessageId)

        if (byId) {
          if (event.type === 'message') {
            byId.entry.text = chunk
            byId.entry.streaming = false
            byId.seqLast = Math.max(byId.seqLast, event.seq)
            continue
          }

          if (event.seq <= byId.seqLast) {
            continue
          }

          if (byId.entry.streaming) {
            byId.entry.text += chunk
            byId.seqLast = event.seq
          }

          continue
        }
      }

      // 2. Skip deltas/messages already folded into a persisted SessionMessage seq range.
      const coveredBySeq = findCoveringAssistant(event.seq)

      if (coveredBySeq) {
        if (event.type === 'message') {
          if (
            coveredBySeq.entry.streaming ||
            normalizeMessageText(chunk).length >= normalizeMessageText(coveredBySeq.entry.text).length
          ) {
            coveredBySeq.entry.text = chunk
          }

          coveredBySeq.entry.streaming = false
        }

        continue
      }

      // 3. Handle MessageCompleted (`message`) arriving right after a flushed SessionMessage (`seqLast + 1`).
      if (event.type === 'message') {
        if (liveAssistant) {
          liveAssistant.text = chunk
          liveAssistant.streaming = false
          liveAssistant = null
          continue
        }

        const adjacentPersisted = findAdjacentPersistedAssistant(event.seq, chunk)

        if (adjacentPersisted) {
          if (
            adjacentPersisted.entry.streaming ||
            normalizeMessageText(chunk).length >= normalizeMessageText(adjacentPersisted.entry.text).length
          ) {
            adjacentPersisted.entry.text = chunk
          }

          adjacentPersisted.entry.streaming = false
          adjacentPersisted.seqLast = Math.max(adjacentPersisted.seqLast, event.seq)
          continue
        }

        timeline.push({
          kind: 'assistant',
          id: scopeEntryId(`ev-msg-${event.seq}`, sessionId),
          seq: event.seq,
          text: chunk,
          streaming: false,
          sessionMode,
          at: event.at,
        })
        continue
      }

      // 4. Streaming delta continuing a partial persisted assistant message right after its flushed seqLast.
      const lastPersistedRange = coveredAssistantRanges[coveredAssistantRanges.length - 1]
      const canAppendToPartialPersisted =
        lastPersistedRange &&
        lastPersistedRange.entry.streaming &&
        event.seq > lastPersistedRange.seqLast &&
        lastBoundarySeq <= lastPersistedRange.seqLast &&
        !liveAssistant

      if (canAppendToPartialPersisted && lastPersistedRange) {
        lastPersistedRange.entry.text += chunk
        lastPersistedRange.seqLast = event.seq
        continue
      }

      if (!liveAssistant) {
        liveAssistant = {
          kind: 'assistant',
          id: scopeEntryId(`ev-delta-${event.seq}`, sessionId),
          seq: event.seq,
          text: chunk,
          streaming: sessionRunning,
          sessionMode,
          at: event.at,
        }
        timeline.push(liveAssistant)
      } else {
        liveAssistant.text += chunk
      }
    }
  }

  if (!sessionRunning) {
    for (const item of timeline) {
      if (item.kind === 'assistant' || item.kind === 'reasoning') {
        item.streaming = false
      } else if (item.kind === 'tool' && item.status === 'running') {
        item.status = 'completed'
      }
    }
  }

  timeline.sort((a, b) => a.seq - b.seq)
  return timeline
}

/**
 * Combines prior standalone chat sessions chronologically (oldest-first by createdAt) above the active live session,
 * preserving each session's internal seq order and scoping entry IDs so switching providers/intents or recovering from
 * errors never wipes prior conversation history.
 */
export function buildMultiSessionTimeline(
  priorSessions: readonly ChatHistorySession[],
  activeSession: ChatHistorySession | null,
  activeRunning: boolean,
  options?: { suppressProviderSwitchNotices?: boolean },
): ChatTimelineEntry[] {
  const activeId = activeSession?.session.id ?? null
  const orderedPrior = priorSessions
    .filter((item) => item.session.id !== activeId)
    .sort((a, b) => (a.session.createdAt - b.session.createdAt) || a.session.id.localeCompare(b.session.id))

  const combined: ChatTimelineEntry[] = []
  let previous: Session | null = null

  const append = (session: Session, entries: ChatTimelineEntry[]) => {
    const unanswered = previous?.status === 'failed' ? unansweredPrompt(combined) : null
    const firstUser = entries.find((entry) => entry.kind === 'user')
    // A prompt that failed and was sent again is one message to the user, not two.
    const visible =
      unanswered !== null && firstUser && normalizeMessageText(firstUser.text) === normalizeMessageText(unanswered)
        ? entries.filter((entry) => entry !== firstUser)
        : entries

    if (!options?.suppressProviderSwitchNotices && previous && previous.provider !== session.provider && entries.length > 0) {
      combined.push({
        kind: 'notice',
        id: `switch-${session.id}`,
        seq: 0,
        text: `Switched from ${terminalProviderLabel(previous.provider)} to ${terminalProviderLabel(session.provider)}`,
        at: session.createdAt,
      })
    }

    for (const entry of visible) {
      combined.push(entry)
    }

    previous = session
  }

  for (const prior of orderedPrior) {
    const entries = buildChatTimeline(prior.messages, prior.events, false, {
      sessionId: prior.session.id,
      sessionMode: prior.session.mode,
    })

    if (prior.session.status === 'failed' && prior.session.statusDetail && !entries.some((entry) => entry.kind === 'error')) {
      entries.push({
        kind: 'error',
        id: `failed-${prior.session.id}`,
        seq: Number.MAX_SAFE_INTEGER,
        message: prior.session.statusDetail,
        code: prior.session.statusCode,
        at: prior.session.endedAt ?? prior.session.createdAt,
      })
    }

    append(prior.session, entries)
  }

  if (activeSession) {
    const activeEntries = buildChatTimeline(activeSession.messages, activeSession.events, activeRunning, {
      sessionId: orderedPrior.length > 0 ? activeSession.session.id : undefined,
      sessionMode: activeSession.session.mode,
    })

    append(activeSession.session, activeEntries)
  }

  return combined
}

/** The last user message when no agent answered it. */
export function unansweredPrompt(entries: readonly ChatTimelineEntry[]): string | null {
  for (let i = entries.length - 1; i >= 0; i--) {
    const entry = entries[i]!

    if (entry.kind === 'user') {
      return entry.text
    }

    if (entry.kind === 'assistant' || entry.kind === 'tool') {
      return null
    }
  }

  return null
}

const REQUEST_CAPTION: Record<UserRequest['action'], string> = {
  changeCode: 'Change code',
  changeScope: 'Change scope',
  drag: 'Answers for the plan',
}

const STEP_OUTCOME: Record<string, Pick<ChatStepEntry, 'outcome' | 'label'>> = {
  succeeded: { outcome: 'success', label: 'Done' },
  rejected: { outcome: 'danger', label: 'Changes requested' },
  failed: { outcome: 'danger', label: 'Failed' },
  blocked: { outcome: 'warning', label: 'Stopped' },
  interrupted: { outcome: 'warning', label: 'Interrupted' },
  cancelled: { outcome: 'neutral', label: 'Stopped' },
  superseded: { outcome: 'neutral', label: 'Replaced' },
}

const REVIEW_OUTCOME: Record<string, Pick<ChatStepEntry, 'outcome' | 'label'>> = {
  passed: { outcome: 'success', label: 'Passed' },
  rejected: { outcome: 'danger', label: 'Changes requested' },
  invalid: { outcome: 'warning', label: 'Invalid' },
  stale: { outcome: 'neutral', label: 'Stale' },
}

const REVIEW_QUESTION: Pick<ChatStepEntry, 'outcome' | 'label'> = { outcome: 'warning', label: 'Question for you' }

const TEST_OUTCOME: Record<string, Pick<ChatStepEntry, 'outcome' | 'label'>> = {
  passed: { outcome: 'success', label: 'Passed' },
  failed: { outcome: 'danger', label: 'Failed' },
  blocked: { outcome: 'warning', label: 'Blocked' },
  aborted: { outcome: 'neutral', label: 'Stopped' },
  stale: { outcome: 'neutral', label: 'Stale' },
}

function workflowMilestones(workflow: Workflow, providers: readonly ProviderStatus[] = []): ChatTimelineEntry[] {
  const entries: ChatTimelineEntry[] = []

  // The API lists the newest run first; the chat reads the other way, also when two entries share a timestamp.
  for (const request of [...(workflow.requests ?? [])].reverse()) {
    entries.push({
      kind: 'user',
      id: `request-${request.stepRunId}`,
      seq: 0,
      text: request.text,
      status: 'complete',
      caption: REQUEST_CAPTION[request.action],
      at: request.at,
    })
  }

  for (const sw of [...(workflow.lead?.switches ?? [])].reverse()) {
    if (sw.status !== 'applied' && sw.status !== 'pending') {
      continue
    }

    entries.push({
      kind: 'notice',
      id: `lead-switch-${sw.id}`,
      seq: 0,
      text: `Lead changed to ${formatLeadChoiceLabel(sw.to, providers)}`,
      at: sw.createdAt,
    })
  }

  for (const step of [...workflow.steps].reverse()) {
    // Test runs have their own list below.
    if (step.endedAt === null || step.step === 'testing') {
      continue
    }

    const review = workflow.reviews.find((r) => r.stepRunId === step.id)
    const asksUser = Boolean(review && review.questions.length > 0 && !review.answers)
    const outcome = (asksUser ? REVIEW_QUESTION : review && REVIEW_OUTCOME[review.effective]) ?? STEP_OUTCOME[step.status] ?? { outcome: 'neutral', label: step.status }
    entries.push({
      kind: 'step',
      id: `step-${step.id}`,
      seq: 0,
      title: columnLabel(step.step),
      ...outcome,
      summary: review?.summary ?? step.outcomeDetail,
      tab: step.step === 'plan' ? 'plan' : step.step === 'implement' || step.step === 'codeReview' ? 'changes' : null,
      at: step.endedAt,
    })
  }

  for (const test of [...workflow.tests].reverse()) {
    if (test.endedAt !== null) {
      entries.push({
        kind: 'step',
        id: `test-${test.id}`,
        seq: 0,
        title: columnLabel('testing'),
        ...(TEST_OUTCOME[test.status] ?? { outcome: 'neutral', label: test.status }),
        summary: test.detail,
        tab: 'test',
        at: test.endedAt,
      })
    }
  }

  return entries
}

/** Places finished steps, Lead changes and what the user told the workflow between the chat messages, by time. */
export function withWorkflowMilestones(
  timeline: readonly ChatTimelineEntry[],
  workflow: Workflow | null,
  stepMessages: readonly StepMessage[] = [],
  providers: readonly ProviderStatus[] = [],
): ChatTimelineEntry[] {
  const milestones = [
    ...stepMessages.map<ChatTimelineEntry>((message) => ({
      kind: 'user',
      id: `step-message-${message.id}`,
      seq: 0,
      text: message.text,
      status: 'complete',
      caption: `To ${columnLabel(message.step as Column)}`,
      at: message.at,
    })),
    ...(workflow ? workflowMilestones(workflow, providers) : []),
  ].sort((a, b) => a.at - b.at)

  if (milestones.length === 0) {
    return [...timeline]
  }

  const merged: ChatTimelineEntry[] = []
  let next = 0

  for (const entry of timeline) {
    while (next < milestones.length && milestones[next]!.at < entry.at) {
      merged.push(milestones[next]!)
      next += 1
    }

    merged.push(entry)
  }

  return [...merged, ...milestones.slice(next)]
}
