import { useCallback, useEffect, useState } from 'react'
import { Clock, Hourglass, Loader2, PauseCircle, Play, X } from 'lucide-react'
import { api, apiErrorMessage } from '../../lib/api'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'

export type WriterHolder = 'none' | 'workflow' | 'chat'
export type WriterPhase = 'idle' | 'pausing' | 'paused' | 'waitingForChat'
export type WriterDecisionChoice = 'afterWorkflow' | 'takeOver' | 'cancel'

export interface WriterQueuedMessage {
  id: string
  text: string
  createdAt: number
}

export interface WriterState {
  holder: WriterHolder
  phase: WriterPhase
  waitingFor: string | null
  request: WriterQueuedMessage | null
  queued: WriterQueuedMessage[]
}

const writerBase = (ticketId: string) => `/api/tickets/${encodeURIComponent(ticketId)}/writer`

export const getWriterState = (ticketId: string, signal?: AbortSignal) =>
  api<WriterState>(writerBase(ticketId), { signal })

export const requestWriterTurn = (ticketId: string, text: string) =>
  api<{ outcome: string }>(`${writerBase(ticketId)}/request`, { method: 'POST', body: { text } })

export const decideWriterRequest = (ticketId: string, requestId: string, choice: WriterDecisionChoice) =>
  api<WriterState>(`${writerBase(ticketId)}/decide`, { method: 'POST', body: { requestId, choice } })

export const cancelWriterTakeover = (ticketId: string) =>
  api<WriterState>(`${writerBase(ticketId)}/cancel-takeover`, { method: 'POST', body: {} })

export const resumeWorkflowWriter = (ticketId: string) =>
  api<WriterState>(`${writerBase(ticketId)}/resume`, { method: 'POST', body: {} })

export const cancelWorkflowWait = (ticketId: string) =>
  api<WriterState>(`${writerBase(ticketId)}/cancel-wait`, { method: 'POST', body: {} })

export const removeQueuedWriterMessage = (ticketId: string, id: string) =>
  api<void>(`${writerBase(ticketId)}/queue/${encodeURIComponent(id)}`, { method: 'DELETE' })

export interface WriterBarProps {
  projectId: string
  ticketId: string
  className?: string
}

export function WriterBar({ projectId, ticketId, className }: WriterBarProps) {
  const realtime = useRealtime()
  const [state, setState] = useState<WriterState | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [keepingWaiting, setKeepingWaiting] = useState(false)

  const refresh = useCallback(async () => {
    try {
      const next = await getWriterState(ticketId)
      setState(next)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load workspace writer state.'))
    }
  }, [ticketId])

  useEffect(() => {
    const controller = new AbortController()

    void getWriterState(ticketId, controller.signal)
      .then((next) => {
        if (!controller.signal.aborted) {
          setState(next)
          setError(null)
        }
      })
      .catch(() => undefined)

    return () => controller.abort()
  }, [ticketId])

  useRealtimeEvents(
    realtime,
    ['writerChanged'],
    projectId,
    useCallback(
      (events) => {
        const match = events?.find((event) => !event.ticketId || event.ticketId === ticketId)

        if (match?.payload && typeof match.payload === 'object' && 'holder' in match.payload && 'phase' in match.payload) {
          setState(match.payload as WriterState)
          setKeepingWaiting(false)
          return
        }

        if (!events || match) {
          void refresh()
        }
      },
      [refresh, ticketId],
    ),
  )

  const runAction = async (fn: () => Promise<WriterState | void>) => {
    setBusy(true)
    setError(null)

    try {
      const next = await fn()

      if (next) {
        setState(next)
      } else {
        await refresh()
      }
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not update workspace writer.'))
    } finally {
      setBusy(false)
    }
  }

  if (!state) {
    return error ? <CalmError message={error} /> : null
  }

  const showDecision = state.holder === 'workflow' && state.request !== null && state.phase === 'idle'
  const showPausing = state.phase === 'pausing'
  const showPaused = state.phase === 'paused'
  const showWaitingForChat = state.phase === 'waitingForChat'
  const showQueued = state.queued.length > 0

  if (!showDecision && !showPausing && !showPaused && !showWaitingForChat && !showQueued && !error) {
    return null
  }

  return (
    <div className={`flex flex-col gap-2 ${className ?? ''}`}>
      {error && <CalmError message={error} />}

      {showDecision && state.request && (
        <section
          role="region"
          aria-label="Workflow takeover decision"
          className="flex flex-col gap-2.5 rounded-card border border-warning/45 bg-tint-amber p-3 text-ui text-foreground"
        >
          <div className="flex items-start gap-2">
            <Hourglass aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
            <div className="min-w-0 flex-1">
              <p className="font-semibold">The workflow is writing in this workspace</p>
              <p className="mt-0.5 text-meta text-muted-foreground">
                Your message is waiting: <span className="text-foreground">&ldquo;{state.request.text}&rdquo;</span>
              </p>
            </div>
          </div>

          <div className="flex flex-wrap items-center gap-2">
            <Button
              variant="primary"
              disabled={busy}
              onClick={() => void runAction(() => decideWriterRequest(ticketId, state.request!.id, 'afterWorkflow'))}
              className="h-8 px-3 text-meta"
            >
              <span>Run after workflow</span>
            </Button>
            <Button
              variant="secondary"
              disabled={busy}
              onClick={() => void runAction(() => decideWriterRequest(ticketId, state.request!.id, 'takeOver'))}
              className="h-8 px-3 text-meta"
            >
              <PauseCircle aria-hidden="true" className="size-3.5" />
              <span>Pause &amp; take over</span>
            </Button>
            <Button
              variant="ghost"
              disabled={busy}
              onClick={() => void runAction(() => decideWriterRequest(ticketId, state.request!.id, 'cancel'))}
              className="h-8 px-3 text-meta"
            >
              <span>Cancel</span>
            </Button>
          </div>
        </section>
      )}

      {showPausing && (
        <section
          role="status"
          aria-label="Pausing workflow"
          className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-warning/45 bg-tint-amber px-3 py-2 text-ui text-foreground"
        >
          <div className="flex min-w-0 items-center gap-2">
            <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-warning motion-reduce:animate-none" />
            <span className="min-w-0 truncate">
              Pausing… waiting for {state.waitingFor ?? 'the current command'}
            </span>
          </div>

          <div className="flex shrink-0 items-center gap-2">
            <Button
              variant="secondary"
              disabled={busy || keepingWaiting}
              onClick={() => setKeepingWaiting(true)}
              className="h-8 px-3 text-meta"
            >
              <span>Keep waiting</span>
            </Button>
            <Button
              variant="ghost"
              disabled={busy}
              onClick={() => void runAction(() => cancelWriterTakeover(ticketId))}
              className="h-8 px-3 text-meta"
            >
              <span>Cancel takeover</span>
            </Button>
          </div>
        </section>
      )}

      {showPaused && (
        <section
          role="status"
          aria-label="Workflow paused"
          className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-border bg-muted px-3 py-2 text-ui text-foreground"
        >
          <div className="flex items-center gap-2">
            <PauseCircle aria-hidden="true" className="size-4 shrink-0 text-warning" />
            <span>Paused</span>
          </div>
          <Button
            variant="primary"
            disabled={busy}
            onClick={() => void runAction(() => resumeWorkflowWriter(ticketId))}
            className="h-8 px-3 text-meta"
          >
            <Play aria-hidden="true" className="size-3.5" />
            <span>Resume workflow</span>
          </Button>
        </section>
      )}

      {showWaitingForChat && (
        <section
          role="status"
          aria-label="Waiting for chat"
          className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-border bg-surface px-3 py-2 text-ui text-foreground"
        >
          <div className="flex items-center gap-2">
            <Clock aria-hidden="true" className="size-4 shrink-0 text-running" />
            <span>Waiting for chat</span>
          </div>
          <Button
            variant="ghost"
            disabled={busy}
            onClick={() => void runAction(() => cancelWorkflowWait(ticketId))}
            className="h-8 px-3 text-meta"
          >
            <span>Cancel</span>
          </Button>
        </section>
      )}

      {showQueued && (
        <ul aria-label="Queued messages" className="flex flex-col gap-1 rounded-card border border-border bg-surface p-2">
          {state.queued.map((item) => (
            <li key={item.id} className="flex items-center justify-between gap-2 px-1 text-meta text-muted-foreground">
              <span className="flex min-w-0 items-center gap-1.5">
                <Clock aria-hidden="true" className="size-3.5 shrink-0" />
                <span className="truncate text-foreground">{item.text}</span>
              </span>
              <button
                type="button"
                disabled={busy}
                aria-label={`Remove queued message: ${item.text}`}
                onClick={() => void runAction(() => removeQueuedWriterMessage(ticketId, item.id))}
                className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
              >
                <X aria-hidden="true" className="size-3.5" />
              </button>
            </li>
          ))}
        </ul>
      )}
    </div>
  )
}
