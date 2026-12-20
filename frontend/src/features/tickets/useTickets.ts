import { useCallback, useEffect, useMemo } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { listTickets, type TicketCard } from '../jira/jiraApi'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { createProjectStoreRegistry, preserveArrayItems, shallowEqual, useStore, type Store } from '../../lib/store'

export const TICKET_EVENTS = ['TicketImported', 'TicketVersionCreated', 'TicketUpdated', 'TicketRemoved'] as const

export interface TicketsState {
  tickets: TicketCard[]
  error: string | null
  refresh: () => void
}

export interface TicketsStoreState {
  tickets: TicketCard[]
  byId: ReadonlyMap<string, TicketCard>
  error: string | null
}

const EMPTY_TICKETS: TicketCard[] = []
const EMPTY_BY_ID: ReadonlyMap<string, TicketCard> = new Map<string, TicketCard>()

const ticketsRegistry = createProjectStoreRegistry<TicketsStoreState>(() => ({
  tickets: EMPTY_TICKETS,
  byId: EMPTY_BY_ID,
  error: null,
}))

function buildById(tickets: readonly TicketCard[]): ReadonlyMap<string, TicketCard> {
  if (tickets.length === 0) {
    return EMPTY_BY_ID
  }

  const map = new Map<string, TicketCard>()

  for (const ticket of tickets) {
    map.set(ticket.id, ticket)
  }

  return map
}

export function getTicketsStore(projectId: string | null): Store<TicketsStoreState> {
  return ticketsRegistry.getStore(projectId)
}

export function getTicketsSnapshot(projectId: string | null): TicketsStoreState {
  return ticketsRegistry.getState(projectId)
}

/** Triggers a REST refresh of the project's tickets with structural sharing to preserve unchanged card references. */
export function refreshTickets(projectId: string | null): void {
  if (!projectId) {
    return
  }

  const entry = ticketsRegistry.getEntry(projectId)
  const request = ++entry.requestId

  listTickets(projectId)
    .then((list) => {
      if (request !== entry.requestId) {
        return
      }

      entry.store.setState((prev) => {
        const nextTickets = preserveArrayItems(prev.tickets, list, (t) => t.id)

        if (Object.is(nextTickets, prev.tickets) && prev.error === null) {
          return prev
        }

        return {
          tickets: nextTickets,
          byId: Object.is(nextTickets, prev.tickets) ? prev.byId : buildById(nextTickets),
          error: null,
        }
      })
    })
    .catch((e: unknown) => {
      if (request !== entry.requestId) {
        return
      }

      const message = apiErrorMessage(e, 'Could not load tickets.')
      entry.store.setState((prev) => {
        if (prev.error === message) {
          return prev
        }

        return {
          tickets: prev.tickets,
          byId: prev.byId,
          error: message,
        }
      })
    })
}

/** Keeps the project-scoped tickets store synced with REST + SignalR without subscribing the caller to re-renders. */
export function useSyncTickets(projectId: string | null, rt: Realtime | null): void {
  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    const { isFirst, release } = ticketsRegistry.acquire(projectId)

    if (isFirst) {
      refreshTickets(projectId)
    }

    return release
  }, [projectId])

  const handleEvents = useCallback(() => {
    refreshTickets(projectId)
  }, [projectId])

  useRealtimeEvents(rt, TICKET_EVENTS, projectId, handleEvents)
}

export function useTicketsList(projectId: string | null): TicketCard[] {
  const store = getTicketsStore(projectId)
  return useStore(store, (s) => s.tickets)
}

export function useTicket(projectId: string | null, ticketId: string | null): TicketCard | undefined {
  const store = getTicketsStore(projectId)
  const select = useCallback(
    (s: TicketsStoreState) => (ticketId ? s.byId.get(ticketId) : undefined),
    [ticketId],
  )
  return useStore(store, select)
}

export function useTicketsError(projectId: string | null): string | null {
  const store = getTicketsStore(projectId)
  return useStore(store, (s) => s.error)
}

export function useImportedTicketKeys(projectId: string | null): ReadonlySet<string> {
  const store = getTicketsStore(projectId)
  const select = useCallback((s: TicketsStoreState) => {
    const keys = new Set<string>()

    for (const ticket of s.tickets) {
      keys.add(ticket.issueKey)
    }

    return keys
  }, [])

  return useStore(store, select, shallowEqual)
}

/** Board cards of a project, reloaded whenever a ticket of that project changes. */
export function useTickets(projectId: string | null, rt: Realtime | null): TicketsState {
  useSyncTickets(projectId, rt)
  const tickets = useTicketsList(projectId)
  const error = useTicketsError(projectId)
  const refresh = useCallback(() => {
    refreshTickets(projectId)
  }, [projectId])

  return useMemo(
    () => ({
      tickets,
      error,
      refresh,
    }),
    [tickets, error, refresh],
  )
}
