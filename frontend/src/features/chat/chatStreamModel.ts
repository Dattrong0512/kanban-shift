import type { SessionEvent, SessionMessage } from '../agents/sessionApi'

export type ToolRowStatus = 'running' | 'completed' | 'error'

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
  input: unknown
  output: unknown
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
      const entry: ChatToolEntry = {
        kind: 'tool',
        id: callId ? `tool-${callId}-${event.seq}` : `tool-${event.seq}`,
        seq: event.seq,
        name,
        summary: formatToolSummary(name, data),
        status: 'running',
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
      } else {
        const name = readString(data.name) ?? readString(data.toolName) ?? readString(data.tool) ?? 'Tool'
        timeline.push({
          kind: 'tool',
          id: `tool-done-${event.seq}`,
          seq: event.seq,
          name,
          summary: formatToolSummary(name, data),
          status: isError ? 'error' : 'completed',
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
