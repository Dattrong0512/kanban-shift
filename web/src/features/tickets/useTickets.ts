import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from '../../lib/api'
import { listTickets, type TicketCard } from '../../lib/jira'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

export const TICKET_EVENTS = ['TicketImported', 'TicketVersionCreated', 'TicketUpdated', 'TicketRemoved'] as const

export interface TicketsState {
  tickets: TicketCard[]
  error: string | null
  refresh: () => void
}

/** Board cards of a project, reloaded whenever a ticket of that project changes. */
export function useTickets(projectId: string | null, rt: Realtime | null): TicketsState {
  const [tickets, setTickets] = useState<TicketCard[]>([])
  const [error, setError] = useState<string | null>(null)
  const latest = useRef(0)

  const refresh = useCallback(() => {
    if (!projectId) {
      return
    }

    const request = ++latest.current
    listTickets(projectId)
      .then((list) => {
        if (request === latest.current) {
          setTickets(list)
          setError(null)
        }
      })
      .catch((e: unknown) => {
        if (request === latest.current) {
          setError(e instanceof ApiError ? e.message : 'Could not load tickets.')
        }
      })
  }, [projectId])

  useEffect(() => {
    refresh()
  }, [refresh])

  useRealtimeEvents(rt, TICKET_EVENTS, projectId, refresh)

  return { tickets: projectId ? tickets : [], error, refresh }
}
