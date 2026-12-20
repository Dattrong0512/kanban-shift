import { useCallback, useEffect, useMemo } from 'react'
import { listAgentSummaries, type AgentSummary } from '../agents/agentApi'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import {
  createProjectStoreRegistry,
  preserveMapValues,
  structuralEqual,
  useMultiStore,
  useStore,
  type ReadonlyStore,
  type Store,
} from '../../lib/store'
import { getTicketsSnapshot, getTicketsStore } from '../tickets/useTickets'
import { getWorkflowCardsSnapshot, getWorkflowCardsStore } from './useWorkflowCards'

const EVENTS = ['AgentSummaryChanged'] as const

export interface AgentSummariesStoreState {
  summaries: Map<string, AgentSummary>
}

const EMPTY_SUMMARIES = new Map<string, AgentSummary>()

const agentSummariesRegistry = createProjectStoreRegistry<AgentSummariesStoreState>(() => ({
  summaries: EMPTY_SUMMARIES,
}))

export function getAgentSummariesStore(projectId: string | null): Store<AgentSummariesStoreState> {
  return agentSummariesRegistry.getStore(projectId)
}

export function getAgentSummariesSnapshot(projectId: string | null): Map<string, AgentSummary> {
  return agentSummariesRegistry.getState(projectId).summaries
}

export function getAgentSummarySnapshot(projectId: string | null, ticketId: string): AgentSummary | undefined {
  return agentSummariesRegistry.getState(projectId).summaries.get(ticketId)
}

/** Triggers a REST refresh of the project's live agent summaries with structural sharing per ticket. */
export function refreshAgentSummaries(projectId: string | null): void {
  if (!projectId) {
    return
  }

  const entry = agentSummariesRegistry.getEntry(projectId)
  const request = ++entry.requestId

  listAgentSummaries(projectId)
    .then((list) => {
      if (request !== entry.requestId) {
        return
      }

      const incoming = new Map<string, AgentSummary>()

      for (const summary of list) {
        incoming.set(summary.ticketId, summary)
      }

      entry.store.setState((prev) => {
        const nextSummaries = preserveMapValues(prev.summaries, incoming)

        if (Object.is(nextSummaries, prev.summaries)) {
          return prev
        }

        return { summaries: nextSummaries }
      })
    })
    .catch(() => {
      // The board still shows the tickets; agent summaries come back with the next event or reconnect.
    })
}

function applyAgentSummaryEvents(projectId: string, events?: EventEnvelope[]): void {
  if (!events || events.length === 0) {
    refreshAgentSummaries(projectId)
    return
  }

  const entry = agentSummariesRegistry.getEntry(projectId)

  entry.store.setState((prev) => {
    let next: Map<string, AgentSummary> | null = null

    for (const envelope of events) {
      const summary = envelope.payload as AgentSummary | null | undefined

      if (!summary || typeof summary.ticketId !== 'string') {
        continue
      }

      if (summary.projectId && summary.projectId !== projectId) {
        continue
      }

      const existing = (next ?? prev.summaries).get(summary.ticketId)

      if (existing !== undefined && structuralEqual(existing, summary)) {
        continue
      }

      if (!next) {
        next = new Map(prev.summaries)
      }

      next.set(summary.ticketId, summary)
    }

    if (!next) {
      return prev
    }

    return { summaries: next }
  })
}

/** Keeps the project-scoped agent summaries store synced without subscribing the caller to re-renders. */
export function useSyncAgentSummaries(projectId: string | null, realtime: Realtime | null): void {
  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    const { isFirst, release } = agentSummariesRegistry.acquire(projectId)

    if (isFirst) {
      refreshAgentSummaries(projectId)
    }

    return release
  }, [projectId])

  const handleEvents = useCallback(
    (events?: EventEnvelope[]) => {
      if (!projectId) {
        return
      }

      applyAgentSummaryEvents(projectId, events)
    },
    [projectId],
  )

  useRealtimeEvents(realtime, EVENTS, projectId, handleEvents)
}

/** Granular selector for a single ticket's live agent summary; skips re-render when other tickets change. */
export function useAgentSummary(projectId: string | null, ticketId: string | null): AgentSummary | null {
  const store = getAgentSummariesStore(projectId)
  const select = useCallback(
    (s: AgentSummariesStoreState) => (ticketId ? (s.summaries.get(ticketId) ?? null) : null),
    [ticketId],
  )
  return useStore(store, select)
}

export function useAgentSummariesMap(projectId: string | null): Map<string, AgentSummary> {
  const store = getAgentSummariesStore(projectId)
  return useStore(store, (s) => s.summaries)
}

/** Granular selector returning the count of tickets currently needing user attention; only re-renders when the number changes. */
export function useAttentionCount(projectId: string | null): number {
  const ticketsStore = getTicketsStore(projectId)
  const workflowsStore = getWorkflowCardsStore(projectId)
  const summariesStore = getAgentSummariesStore(projectId)
  const stores = useMemo<readonly ReadonlyStore[]>(
    () => [ticketsStore, workflowsStore, summariesStore],
    [ticketsStore, workflowsStore, summariesStore],
  )

  const select = useCallback(() => {
    const tickets = getTicketsSnapshot(projectId).tickets
    const workflows = getWorkflowCardsSnapshot(projectId)
    const summaries = getAgentSummariesSnapshot(projectId)
    let count = 0

    for (const ticket of tickets) {
      const substate = workflows.get(ticket.id)?.substate ?? ticket.substate
      const summary = summaries.get(ticket.id)

      if (
        substate === 'awaitingUser' ||
        substate === 'blocked' ||
        substate === 'interrupted' ||
        summary?.needsUser ||
        summary?.status === 'needs_user'
      ) {
        count += 1
      }
    }

    return count
  }, [projectId])

  return useMultiStore(stores, select)
}

/**
 * Live board-card agent summaries keyed by ticket id.
 * Fetches the initial snapshot from GET /api/projects/{projectId}/agents and applies live
 * AgentSummaryChanged SignalR events incrementally via useRealtimeEvents (re-fetching on reconnect).
 */
export function useAgentSummaries(projectId: string | null, realtime: Realtime | null): Map<string, AgentSummary> {
  useSyncAgentSummaries(projectId, realtime)
  return useAgentSummariesMap(projectId)
}
