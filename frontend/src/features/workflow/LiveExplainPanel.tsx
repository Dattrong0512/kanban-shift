import { useEffect, useRef, useState } from 'react'
import { Loader2 } from 'lucide-react'
import { Card } from '../../shared/ui/Card'
import { Markdown } from '../../shared/ui/Markdown'
import type { Realtime } from '../../lib/realtime'
import { AgentActivityLog } from '../agents/AgentActivityLog'
import { buildActivity, type AgentActivity } from '../agents/agentActivity'
import { getSession, type SessionEvent } from '../agents/sessionApi'
import { providerLabel } from '../board/cardMeta'
import { TeamPhaseLine } from './TeamPhaseLine'
import { columnLabel, type StepRun, type Workflow } from './workflowApi'
import { appendBoundedStructuredStream, extractVisibleStreamText, formatReadableStepStream } from './explainFormat'

const MAX_STREAM_EVENTS = 4000
const RING_BUFFER_TRUNCATION_THRESHOLD = 2000

interface BufferedEvent {
  seq: number
  type: string
  data: Record<string, unknown>
  at: number
}

interface StreamState {
  text: string
  activity: AgentActivity
}

function buildStreamFromEvents(baseMessage: string, events: Map<number, BufferedEvent>): StreamState {
  const ordered = Array.from(events.values()).sort((a, b) => a.seq - b.seq)
  let text = baseMessage

  for (const ev of ordered) {
    const chunk = extractVisibleStreamText(ev.type, ev.data)
    if (!chunk) {
      continue
    }

    text = ev.type === 'message' ? appendBoundedStructuredStream('', chunk) : appendBoundedStructuredStream(text, chunk)
  }

  const model = ordered.findLast((ev) => ev.type === 'started')?.data.model
  return { text, activity: { items: buildActivity(ordered), model: typeof model === 'string' ? model : null, lastAt: Date.now() } }
}

function pruneEvents(events: Map<number, BufferedEvent>): void {
  if (events.size <= MAX_STREAM_EVENTS) {
    return
  }

  const orderedSeqs = Array.from(events.keys()).sort((a, b) => a - b)
  const removeCount = orderedSeqs.length - MAX_STREAM_EVENTS
  for (let i = 0; i < removeCount; i++) {
    events.delete(orderedSeqs[i]!)
  }
}

interface Props {
  ticketId: string
  workflow: Workflow
  realtime: Realtime | null
}

/**
 * Shows live readable status and output for the currently running structured step (especially Explain).
 * Joins the ticket SignalR group, merges snapshots with incoming seq-ordered deltas without overwriting newer text,
 * and resyncs on reconnect.
 */
export function LiveStepStream({ ticketId, workflow, realtime }: Props) {
  const activeRun: StepRun | null =
    workflow.substate === 'running'
      ? workflow.steps.find((s) => s.step === workflow.column && s.status === 'running') ?? null
      : null
  const sessionId = activeRun?.sessionId ?? null

  if (workflow.substate !== 'running' || workflow.column === 'testing') {
    return null
  }

  return (
    <div className="flex flex-col gap-2">
      {workflow.teamRun && workflow.teamRun.step === workflow.column && (
        <TeamPhaseLine teamRun={workflow.teamRun} running />
      )}
      <ActiveStepStreamCard
        key={sessionId ?? `${workflow.column}:${workflow.revision}:pending`}
        ticketId={ticketId}
        sessionId={sessionId}
        step={activeRun?.step ?? workflow.column}
        startedAt={activeRun?.startedAt ?? null}
        agent={providerLabel(stepProvider(workflow))}
        waitingDetail={workflow.waitingDetail ?? null}
        realtime={realtime}
      />
    </div>
  )
}

/** Reviews run with the review agent. */
const stepProvider = ({ column, codeProvider, reviewProvider }: Workflow) =>
  column === 'codeReview' ? (reviewProvider ?? codeProvider) : codeProvider

function ActiveStepStreamCard({
  ticketId,
  sessionId,
  step,
  startedAt,
  agent,
  waitingDetail,
  realtime,
}: {
  ticketId: string
  sessionId: string | null
  step: StepRun['step']
  startedAt: number | null
  agent: string | null
  waitingDetail: string | null
  realtime: Realtime | null
}) {
  const [streamState, setStreamState] = useState<StreamState>({ text: '', activity: { items: [], model: null, lastAt: null } })
  const baseMessageRef = useRef<{ seqLast: number; text: string }>({ seqLast: 0, text: '' })
  const eventsRef = useRef<Map<number, BufferedEvent>>(new Map())
  const snapshotReqRef = useRef(0)

  useEffect(() => {
    if (!sessionId) {
      return undefined
    }

    let cancelled = false

    const applyAndRender = () => {
      if (cancelled) {
        return
      }

      pruneEvents(eventsRef.current)
      setStreamState(buildStreamFromEvents(baseMessageRef.current.text, eventsRef.current))
    }

    const loadSnapshot = () => {
      const requestId = ++snapshotReqRef.current

      getSession(sessionId)
        .then((detail) => {
          if (cancelled || requestId !== snapshotReqRef.current) {
            return
          }

          let earliestEventSeq = Number.POSITIVE_INFINITY

          for (const ev of detail.events) {
            if (ev.seq <= 0) {
              continue
            }

            earliestEventSeq = Math.min(earliestEventSeq, ev.seq)
            if (!eventsRef.current.has(ev.seq)) {
              eventsRef.current.set(ev.seq, {
                seq: ev.seq,
                type: ev.type,
                data: ev.data && typeof ev.data === 'object' ? ev.data : {},
                at: ev.at,
              })
            }
          }

          // Use the persisted assistant message when deltas are missing or when the ring buffer truncated earlier events.
          let hasDeltaInSnapshot = false
          for (const ev of detail.events) {
            if (ev.type === 'delta' || ev.type === 'message') {
              hasDeltaInSnapshot = true
              break
            }
          }

          const ringBufferTruncated = detail.events.length >= RING_BUFFER_TRUNCATION_THRESHOLD
          if (eventsRef.current.size === 0 || earliestEventSeq === Number.POSITIVE_INFINITY || !hasDeltaInSnapshot || ringBufferTruncated) {
            for (const msg of detail.messages) {
              if (msg.role === 'assistant' && msg.content.trim().length > 0 && msg.seqLast > baseMessageRef.current.seqLast) {
                baseMessageRef.current = { seqLast: msg.seqLast, text: appendBoundedStructuredStream('', msg.content) }
              }
            }
          }

          // Re-apply only live/snapshot events newer than the persisted base message when a truncated base is active.
          if (ringBufferTruncated && baseMessageRef.current.seqLast > 0) {
            const afterBase = new Map<number, BufferedEvent>()
            for (const [seq, ev] of eventsRef.current) {
              if (seq > baseMessageRef.current.seqLast) {
                afterBase.set(seq, ev)
              }
            }

            pruneEvents(afterBase)
            setStreamState(buildStreamFromEvents(baseMessageRef.current.text, afterBase))
            return
          }

          applyAndRender()
        })
        .catch(() => {
          // Live stream remains attached; retry happens automatically on reconnect.
        })
    }

    const offTicket = realtime ? realtime.subscribeTicket(ticketId) : undefined
    const offEvents = realtime
      ? realtime.subscribe((batch) => {
          let changed = false

          for (const envelope of batch) {
            if (envelope.type !== 'SessionEvent' || envelope.ticketId !== ticketId || envelope.sessionId !== sessionId) {
              continue
            }

            if (!envelope.payload || typeof envelope.payload !== 'object') {
              continue
            }

            const ev = envelope.payload as Partial<SessionEvent>
            const seq = typeof ev.seq === 'number' && ev.seq > 0 ? ev.seq : typeof envelope.seq === 'number' && envelope.seq > 0 ? envelope.seq : 0
            if (seq <= 0 || eventsRef.current.has(seq)) {
              continue
            }

            const evType = typeof ev.type === 'string' ? ev.type : ''
            if (!evType) {
              continue
            }

            const data = ev.data && typeof ev.data === 'object' ? ev.data : {}
            eventsRef.current.set(seq, { seq, type: evType, data, at: typeof ev.at === 'number' ? ev.at : envelope.at })
            changed = true
          }

          if (changed) {
            applyAndRender()
          }
        })
      : undefined
    const offReconnected = realtime?.onReconnected?.(() => {
      loadSnapshot()
    })

    loadSnapshot()

    return () => {
      cancelled = true
      offReconnected?.()
      offEvents?.()
      offTicket?.()
    }
  }, [realtime, sessionId, ticketId])

  const parsed = formatReadableStepStream(streamState.text, step)
  const hasOutput = Boolean(parsed.summary || parsed.questions.length > 0 || parsed.rawFallback)

  return (
    <Card as="section" padding="md" aria-label={`Live ${columnLabel(step)} output`} className="border-running/35">
      <div className="flex flex-col gap-2">
        <div className="flex flex-wrap items-center gap-2">
          <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
          <h3 className="text-ui font-semibold text-foreground">{columnLabel(step)} running</h3>
          {waitingDetail && (
            <span className="ml-auto text-meta text-muted-foreground">{waitingDetail}</span>
          )}
        </div>

        {sessionId && startedAt !== null && <AgentActivityLog activity={streamState.activity} startedAt={startedAt} agent={agent} />}

        {hasOutput && (
          <div className="flex max-h-60 flex-col gap-2 overflow-y-auto text-ui text-foreground">
            {parsed.summary && <Markdown text={parsed.summary} className="text-ui" />}
            {parsed.questions.length > 0 && (
              <div className="flex flex-col gap-1">
                <p className="text-meta font-semibold text-muted-foreground">Open questions</p>
                <ul className="list-disc space-y-0.5 pl-4 text-ui">
                  {parsed.questions.map((q) => (
                    <li key={q}>{q}</li>
                  ))}
                </ul>
              </div>
            )}
            {parsed.rawFallback && <Markdown text={parsed.rawFallback} className="text-ui" />}
          </div>
        )}
      </div>
    </Card>
  )
}
