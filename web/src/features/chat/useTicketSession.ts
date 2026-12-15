import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from '../../lib/api'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { getSession, listTicketSessions, replaySession, type Session, type SessionEvent } from '../../lib/sessions'
import { applyEvent, fromDetail, type ChatState } from './chatState'

export interface TicketSession {
  /** Latest session of the ticket with its streamed state; null when the ticket has none yet. */
  chat: ChatState | null
  /** Every session of the ticket, newest first (for the session selector). */
  sessions: Session[]
  loading: boolean
  error: string | null
  reload: () => Promise<void>
}

/**
 * The ticket's latest agent session: REST snapshot + live `SessionEvent`s from the ticket group, applied in seq order.
 * A seq gap (or a reconnect) replays `afterSeq`; when the server's buffer no longer covers it, the snapshot is reloaded.
 */
/** `pinnedSessionId` shows that session instead of following the latest one. */
export function useTicketSession(ticketId: string, rt: Realtime | null, pinnedSessionId: string | null = null): TicketSession {
  const [chat, setChat] = useState<ChatState | null>(null)
  const [sessions, setSessions] = useState<Session[]>([])
  const [loading, setLoading] = useState(true)
  const [error, setError] = useState<string | null>(null)
  const current = useRef<ChatState | null>(null)
  const catchingUp = useRef(false)
  const buffered = useRef<SessionEvent[]>([])
  const generation = useRef(0)

  const publish = useCallback((next: ChatState | null) => {
    current.current = next
    setChat(next)
  }, [])

  const reload = useCallback((): Promise<void> => {
    const mine = ++generation.current

    return listTicketSessions(ticketId)
      .then((list) => {
        if (mine === generation.current) {
          setSessions(list)
        }

        const target = (pinnedSessionId ? list.find((s) => s.id === pinnedSessionId) : undefined) ?? list[0]
        return target ? getSession(target.id) : null
      })
      .then((detail) => {
        if (mine === generation.current) {
          publish(detail ? fromDetail(detail) : null)
          setError(null)
          setLoading(false)
        }
      })
      .catch((e: unknown) => {
        if (mine === generation.current) {
          setError(e instanceof ApiError ? e.message : 'Could not load the conversation.')
          setLoading(false)
        }
      })
  }, [ticketId, pinnedSessionId, publish])

  const catchUp = useCallback(async () => {
    const state = current.current

    if (!state || catchingUp.current) {
      return
    }

    catchingUp.current = true

    try {
      const replay = await replaySession(state.detail.session.id, state.lastSeq)

      if (replay.gap) {
        await reload()
        return
      }

      let next: ChatState = current.current ?? state

      for (const e of [...replay.events, ...buffered.current].sort((a, b) => a.seq - b.seq)) {
        const applied = applyEvent(next, e)

        if (applied === 'gap') {
          // Still missing something (raced with a restart): the snapshot is the source of truth.
          await reload()
          return
        }

        next = applied
      }

      publish(next)
    } catch {
      await reload()
    } finally {
      buffered.current = []
      catchingUp.current = false
    }
  }, [publish, reload])

  // Callers key the component by ticket, so the initial state (loading, no chat) is already correct here.
  useEffect(() => {
    void reload()
  }, [reload])

  useEffect(() => {
    if (!rt) {
      return undefined
    }

    const leave = rt.subscribeTicket(ticketId)
    const unsubscribe = rt.subscribe((batch: EventEnvelope[]) => {
      let next = current.current
      let changed = false

      for (const envelope of batch) {
        if (envelope.ticketId !== ticketId) {
          continue
        }

        if (envelope.type === 'SessionChanged') {
          // A different (new) session on this ticket: switch to it.
          if (!next || envelope.sessionId !== next.detail.session.id) {
            void reload()
          }

          continue
        }

        if (envelope.type !== 'SessionEvent' || !next || envelope.sessionId !== next.detail.session.id) {
          continue
        }

        const e = envelope.payload as SessionEvent

        if (catchingUp.current) {
          buffered.current.push(e)
          continue
        }

        const applied = applyEvent(next, e)

        if (applied === 'gap') {
          buffered.current.push(e)
          void catchUp()
          break
        }

        next = applied
        changed = true
      }

      if (changed && next) {
        publish(next)
      }
    })
    const offStatus = rt.onStatus((s) => {
      if (s === 'connected') {
        void catchUp()
      }
    })

    return () => {
      unsubscribe()
      offStatus()
      leave()
    }
  }, [rt, ticketId, catchUp, reload, publish])

  return { chat, sessions, loading, error, reload }
}
