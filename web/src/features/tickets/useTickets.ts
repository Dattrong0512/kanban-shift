import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { listTickets, type TicketCard } from '../../lib/jira'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

export const TICKET_EVENTS = ['TicketImported', 'TicketVersionCreated', 'TicketUpdated', 'TicketRemoved'] as const

export interface TicketsState {
  tickets: TicketCard[]
  error: string | null
  refresh: () => void
}

interface TicketsSnapshot {
  projectId: string | null
  tickets: TicketCard[]
  error: string | null
}

const EMPTY_TICKETS: TicketCard[] = []

/** Board cards of a project, reloaded whenever a ticket of that project changes. */
export function useTickets(projectId: string | null, rt: Realtime | null): TicketsState {
  const [snapshot, setSnapshot] = useState<TicketsSnapshot>({
    projectId: null,
    tickets: EMPTY_TICKETS,
    error: null,
  })
  const latest = useRef(0)

  const refresh = useCallback(() => {
    const request = ++latest.current

    if (!projectId) {
      return
    }

    listTickets(projectId)
      .then((list) => {
        if (request === latest.current) {
          setSnapshot({ projectId, tickets: list, error: null })
        }
      })
      .catch((e: unknown) => {
        if (request === latest.current) {
          const message = apiErrorMessage(e, 'Could not load tickets.')
          setSnapshot((prev) => ({
            projectId,
            tickets: prev.projectId === projectId ? prev.tickets : EMPTY_TICKETS,
            error: message,
          }))
        }
      })
  }, [projectId])

  useEffect(() => {
    refresh()
  }, [refresh])

  useRealtimeEvents(rt, TICKET_EVENTS, projectId, refresh)

  const matches = projectId !== null && snapshot.projectId === projectId
  return {
    tickets: matches ? snapshot.tickets : EMPTY_TICKETS,
    error: matches ? snapshot.error : null,
    refresh,
  }
}
