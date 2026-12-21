import type { SessionEvent, SessionMessage } from '../agents/sessionApi'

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

export type AggregatableActionKind = 'fileRead' | 'search' | 'commandRun'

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
  at: number
}

export interface ChatAssistantEntry {
  kind: 'assistant'
  id: string
  seq: number
  text: string
  streaming: boolean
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

export interface ChatToolGroupEntry {
  kind: 'toolGroup'
  id: string
  seq: number
  actionKind: AggregatableActionKind
  label: string
  status: ToolRowStatus
  items: ChatToolEntry[]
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

export type ChatTimelineEntry =
  | ChatUserEntry
  | ChatAssistantEntry
  | ChatToolEntry
  | ChatReasoningEntry
  | ChatErrorEntry

export type ChatDisplayEntry =
  | ChatUserEntry
  | ChatAssistantEntry
  | ChatToolEntry
  | ChatToolGroupEntry
  | (ChatReasoningEntry & { isPreviousTurn: boolean })
  | ChatErrorEntry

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

const AGGREGATABLE_KINDS = new Set<NormalizedActionKind>(['fileRead', 'search', 'commandRun'])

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

function formatGroupLabel(actionKind: AggregatableActionKind, count: number): string {
  if (actionKind === 'fileRead') {
    return `Read · ${count} files`
  }

  if (actionKind === 'search') {
    return `Searched · ${count} queries`
  }

  return `Ran · ${count} commands`
}

function aggregateGroupStatus(items: readonly ChatToolEntry[]): ToolRowStatus {
  if (items.some((item) => item.status === 'running')) {
    return 'running'
  }

  if (items.some((item) => item.status === 'error')) {
    return 'error'
  }

  return 'completed'
}

/**
 * Collapses >= 2 consecutive fileRead / search / commandRun tool rows into a single expandable summary row
 * (`Read · 4 files`) and annotates reasoning rows from prior turns so older thinking stays collapsed cleanly.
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

    if (current.kind === 'tool' && AGGREGATABLE_KINDS.has(current.actionType.kind)) {
      const groupKind = current.actionType.kind as AggregatableActionKind
      const batch: ChatToolEntry[] = [current]
      let cursor = idx + 1

      while (cursor < timeline.length) {
        const next = timeline[cursor]!

        if (next.kind === 'tool' && next.actionType.kind === groupKind) {
          batch.push(next)
          cursor += 1
        } else {
          break
        }
      }

      if (batch.length >= 2) {
        result.push({
          kind: 'toolGroup',
          id: `tool-group-${groupKind}-${batch[0]!.id}`,
          seq: batch[0]!.seq,
          actionKind: groupKind,
          label: formatGroupLabel(groupKind, batch.length),
          status: aggregateGroupStatus(batch),
          items: batch,
          at: batch[0]!.at,
        })
        idx = cursor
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

/**
 * Derives a clean chronological Claude-style timeline from persisted session messages + monotonic D18 session events.
 * Combines persisted history with live streaming deltas, reasoning blocks, and compact 1-line tool rows without duplicates.
 */
export function buildChatTimeline(
  messages: readonly SessionMessage[],
  events: readonly SessionEvent[],
  sessionRunning: boolean,
): ChatTimelineEntry[] {
  const orderedMessages = [...messages].sort((a, b) => a.seq - b.seq)
  const orderedEvents = [...events].sort((a, b) => a.seq - b.seq)

  const timeline: ChatTimelineEntry[] = []
  const coveredAssistantRanges: Array<{ seq: number; seqLast: number; entry: ChatAssistantEntry }> = []

  for (const msg of orderedMessages) {
    if (msg.role === 'user') {
      timeline.push({
        kind: 'user',
        id: `msg-user-${msg.id}`,
        seq: msg.seq,
        text: msg.content,
        status: msg.status,
        at: msg.createdAt,
      })
    } else if (msg.role === 'assistant') {
      const entry: ChatAssistantEntry = {
        kind: 'assistant',
        id: `msg-assistant-${msg.id}`,
        seq: msg.seq,
        text: msg.content,
        streaming: msg.status === 'partial' && sessionRunning,
        at: msg.createdAt,
      }
      timeline.push(entry)
      coveredAssistantRanges.push({
        seq: msg.seq,
        seqLast: Math.max(msg.seq, msg.seqLast),
        entry,
      })
    }
  }

  const toolsByCallId = new Map<string, ChatToolEntry>()
  const openAnonymousTools: ChatToolEntry[] = []
  let activeReasoning: ChatReasoningEntry | null = null
  let liveAssistant: ChatAssistantEntry | null = null

  const findCoveringAssistant = (seq: number): ChatAssistantEntry | null => {
    for (const range of coveredAssistantRanges) {
      if (seq >= range.seq && seq <= range.seqLast) {
        return range.entry
      }
    }

    return null
  }

  const maxPersistedAssistantSeq = coveredAssistantRanges.reduce((acc, r) => Math.max(acc, r.seqLast), 0)

  for (const event of orderedEvents) {
    const data = event.data ?? {}

    if (event.type === 'userMessage') {
      const text = readString(data.text) ?? readString(data.content)
      const alreadyPersisted = timeline.some(
        (item) => item.kind === 'user' && (item.seq === event.seq || (text !== null && item.text.trim() === text && Math.abs(item.seq - event.seq) <= 3)),
      )

      if (text && !alreadyPersisted) {
        timeline.push({
          kind: 'user',
          id: `ev-user-${event.seq}`,
          seq: event.seq,
          text,
          status: 'complete',
          at: event.at,
        })
      }

      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      if (liveAssistant) {
        liveAssistant.streaming = false
        liveAssistant = null
      }

      continue
    }

    const reasoningChunk = extractReasoningTextFromEvent(event)

    if (reasoningChunk !== null) {
      if (!activeReasoning) {
        activeReasoning = {
          kind: 'reasoning',
          id: `ev-reason-${event.seq}`,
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

      const name = readString(data.name) ?? readString(data.toolName) ?? readString(data.tool) ?? 'Tool'
      const callId = extractToolCallId(data)
      const actionType = inferActionType(name, data)
      const entry: ChatToolEntry = {
        kind: 'tool',
        id: callId ? `tool-${callId}-${event.seq}` : `tool-${event.seq}`,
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
          id: `tool-done-${event.seq}`,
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

      continue
    }

    if (event.type === 'error') {
      const message = readString(data.message) ?? readString(data.detail) ?? readString(data.error) ?? 'The agent encountered an error.'
      timeline.push({
        kind: 'error',
        id: `ev-error-${event.seq}`,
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

      continue
    }

    const chunk = extractAssistantTextFromEvent(event)

    if (chunk !== null) {
      if (activeReasoning) {
        activeReasoning.streaming = false
        activeReasoning = null
      }

      // Skip deltas already folded into a persisted SessionMessage range so we never double-render text.
      if (findCoveringAssistant(event.seq)) {
        continue
      }

      // If this delta continues a partial persisted assistant message right after its flushed seqLast, append to it.
      const lastPersistedRange = coveredAssistantRanges[coveredAssistantRanges.length - 1]
      const canAppendToPartialPersisted =
        (event.type === 'delta' || event.type === 'textDelta') &&
        lastPersistedRange &&
        lastPersistedRange.entry.streaming &&
        event.seq > maxPersistedAssistantSeq &&
        !liveAssistant

      if (canAppendToPartialPersisted && lastPersistedRange) {
        lastPersistedRange.entry.text += chunk
        lastPersistedRange.seqLast = event.seq
        continue
      }

      if (event.type === 'message') {
        if (liveAssistant) {
          liveAssistant.text = chunk
          liveAssistant.streaming = false
          liveAssistant = null
        } else {
          timeline.push({
            kind: 'assistant',
            id: `ev-msg-${event.seq}`,
            seq: event.seq,
            text: chunk,
            streaming: false,
            at: event.at,
          })
        }
      } else {
        if (!liveAssistant) {
          liveAssistant = {
            kind: 'assistant',
            id: `ev-delta-${event.seq}`,
            seq: event.seq,
            text: chunk,
            streaming: sessionRunning,
            at: event.at,
          }
          timeline.push(liveAssistant)
        } else {
          liveAssistant.text += chunk
        }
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
