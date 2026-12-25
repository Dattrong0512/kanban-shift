import { useEffect, useRef, useState } from 'react'
import { api } from '../../lib/api'
import type { Realtime } from '../../lib/realtime'
import { getSession, type SessionEvent } from './sessionApi'

export type ActivityKind = 'thinking' | 'read' | 'edit' | 'command' | 'search' | 'web' | 'plan' | 'browser' | 'tool' | 'answer' | 'notice'

/** One thing that the agent thought or did. */
export interface ActivityItem {
  /** The number of the event that started it. */
  id: number
  kind: ActivityKind
  label: string
  /** The file, command, search or address, in full. */
  detail: string | null
  state: 'running' | 'done' | 'failed'
  at: number
  callId: string | null
}

export type ActivityEvent = Pick<SessionEvent, 'seq' | 'type' | 'data'> & { at?: number }

const MAX_EVENTS = 4000
const text = (value: unknown): string | null => (typeof value === 'string' && value.trim() !== '' ? value : null)

const BROWSER: Record<string, string> = {
  switch: 'Changes the window',
  open: 'Opens a page',
  back: 'Goes back',
  snapshot: 'Reads the page',
  click: 'Clicks',
  hover: 'Points at an element',
  fill: 'Types text',
  fill_password: 'Types the password',
  select: 'Chooses an option',
  check: 'Ticks a box',
  press: 'Presses a key',
  dialog: 'Answers a dialog',
  resize: 'Changes the window size',
  screenshot: 'Takes a screenshot',
  console: 'Reads the console',
  requests: 'Reads the network requests',
  report_bug: 'Reports a bug',
  finish: 'Finishes the test',
}

/** What the browser tools got, without the text of a whole bug report. */
function browserDetail(input: unknown): string | null {
  if (!input || typeof input !== 'object') {
    return null
  }

  const data = input as Record<string, unknown>
  return text(data.path) ?? text(data.title) ?? text(data.label) ?? text(data.text) ?? text(data.value) ?? text(data.key) ?? text(data.window) ?? text(data.ref)
}

function describe(data: Record<string, unknown>): Pick<ActivityItem, 'kind' | 'label' | 'detail'> {
  const action = (data.actionType && typeof data.actionType === 'object' ? data.actionType : {}) as Record<string, unknown>
  const name = text(data.name) ?? 'a tool'
  const browser = /(?:^|_)qa_([a-z_]+)$/.exec(text(action.tool) ?? name)?.[1]

  if (browser && BROWSER[browser]) {
    return { kind: 'browser', label: BROWSER[browser], detail: browserDetail(data.input) }
  }

  switch (action.kind) {
    case 'fileRead':
      return { kind: 'read', label: 'Reads', detail: text(action.path) }
    case 'fileEdit':
      return { kind: 'edit', label: 'Edits', detail: text(action.path) ?? text(action.summary) }
    case 'commandRun':
      return { kind: 'command', label: 'Runs', detail: text(action.command) }
    case 'search':
      return { kind: 'search', label: 'Searches for', detail: text(action.query) ?? text(action.path) }
    case 'webFetch':
      return { kind: 'web', label: 'Opens', detail: text(action.url) ?? text(action.query) }
    case 'todoManagement':
      return { kind: 'plan', label: 'Updates its to-do list', detail: text(action.summary) }
    default: {
      const tool = (text(action.tool) ?? name).replace(/^(?:mcp__)?kanbanshift_+/, '').replaceAll('_', ' ')
      return { kind: 'tool', label: 'Uses', detail: tool }
    }
  }
}

/** Turns the numbered events of an agent into a readable list, oldest first. */
export function buildActivity(events: Iterable<ActivityEvent>): ActivityItem[] {
  const items: ActivityItem[] = []
  const last = () => items[items.length - 1]

  const closeText = () => {
    const item = last()

    if (item && (item.kind === 'thinking' || item.kind === 'answer')) {
      item.state = 'done'
    }
  }

  for (const { seq, type, data, at = 0 } of events) {
    const add = (item: Pick<ActivityItem, 'kind' | 'label' | 'detail'>, state: ActivityItem['state'] = 'running') => {
      closeText()
      items.push({ ...item, id: seq, state, at, callId: text(data.callId) })
    }

    if (type === 'reasoningDelta') {
      const chunk = typeof data.text === 'string' ? data.text : ''
      const open = last()

      if (open?.kind === 'thinking' && open.state === 'running') {
        open.detail = (open.detail ?? '') + chunk
      } else if (chunk.trim() !== '') {
        add({ kind: 'thinking', label: 'Thinks', detail: chunk })
      }
    } else if (type === 'delta' || type === 'answering') {
      const open = last()

      if (open?.kind !== 'answer' || open.state !== 'running') {
        add({ kind: 'answer', label: 'Writes the answer', detail: null })
      }
    } else if (type === 'toolStarted') {
      add(describe(data))
    } else if (type === 'toolCompleted') {
      const id = text(data.callId)
      const item = items.findLast((i) => i.state === 'running' && (id ? i.callId === id : i.callId !== null || i.kind !== 'thinking'))

      if (item) {
        item.state = data.isError === true ? 'failed' : 'done'
      }
    } else if (type === 'notice') {
      const message = text(data.text)

      if (message) {
        add({ kind: 'notice', label: message, detail: null }, 'done')
      }
    } else if (type === 'message' || type === 'turnCompleted') {
      closeText()
    }
  }

  return items
}

export interface AgentActivity {
  items: ActivityItem[]
  /** The model that the agent reported. */
  model: string | null
  /** When the last event arrived, by the clock of this browser. */
  lastAt: number | null
}

interface Source {
  realtime: Realtime | null
  /** A session, or the run of an agent outside a session. Null while there is none. */
  id: string | null
  kind: 'session' | 'activity'
  projectId: string
  ticketId?: string | null
}

const EMPTY: AgentActivity = { items: [], model: null, lastAt: null }

/** Follows one agent live. A page that opens late gets the earlier events first. */
export function useAgentActivity({ realtime, id, kind, projectId, ticketId = null }: Source): AgentActivity {
  const [state, setState] = useState<{ id: string; activity: AgentActivity } | null>(null)
  const eventsRef = useRef(new Map<number, ActivityEvent>())

  useEffect(() => {
    if (!id) {
      return undefined
    }

    const events = new Map<number, ActivityEvent>()
    eventsRef.current = events
    let active = true

    const show = () => {
      const ordered = [...events.values()].sort((a, b) => a.seq - b.seq)

      for (const event of ordered.slice(0, Math.max(0, ordered.length - MAX_EVENTS))) {
        events.delete(event.seq)
      }

      const started = ordered.findLast((e) => e.type === 'started')
      setState({ id, activity: { items: buildActivity(ordered), model: text(started?.data.model), lastAt: Date.now() } })
    }

    const add = (event: ActivityEvent) => {
      if (event.seq > 0 && !events.has(event.seq)) {
        events.set(event.seq, { ...event, data: event.data && typeof event.data === 'object' ? event.data : {} })
        return true
      }

      return false
    }

    const load = () => {
      const earlier = kind === 'session' ? getSession(id).then((d) => d.events) : api<SessionEvent[]>(`/api/agent-activity/${encodeURIComponent(id)}`)
      earlier
        .then((list) => {
          if (active && list.map(add).some(Boolean)) {
            show()
          }
        })
        .catch(() => undefined) // The live events still arrive.
    }

    const type = kind === 'session' ? 'SessionEvent' : 'AgentActivity'
    const leave = ticketId ? realtime?.subscribeTicket(ticketId) : realtime?.subscribeProject(projectId)
    const unsubscribe = realtime?.subscribe((batch) => {
      const fresh = batch.filter((e) => e.type === type && e.sessionId === id).map((e) => add(e.payload as SessionEvent))

      if (fresh.some(Boolean)) {
        show()
      }
    })
    const offReconnected = realtime?.onReconnected?.(load)
    load()

    return () => {
      active = false
      offReconnected?.()
      unsubscribe?.()
      leave?.()
    }
  }, [realtime, id, kind, projectId, ticketId])

  return state && state.id === id ? state.activity : EMPTY
}
