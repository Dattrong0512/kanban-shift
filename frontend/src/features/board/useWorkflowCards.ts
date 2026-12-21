import { useCallback, useEffect, useMemo } from 'react'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import {
  createProjectStoreRegistry,
  preserveMapValues,
  shallowEqual,
  useMultiStore,
  useStore,
  type ReadonlyStore,
  type Store,
} from '../../lib/store'
import { COLUMNS, listWorkflowCards, type Column, type Workflow, type WorkflowCard } from '../workflow/workflowApi'
import { getTicketsSnapshot, getTicketsStore } from '../tickets/useTickets'

const EVENTS = ['WorkflowChanged', 'WorkflowDeliveryChanged', 'WorkflowWaitingChanged'] as const

export interface WorkflowCardsStoreState {
  cards: Map<string, WorkflowCard>
}

const EMPTY_CARDS = new Map<string, WorkflowCard>()

const workflowCardsRegistry = createProjectStoreRegistry<WorkflowCardsStoreState>(() => ({
  cards: EMPTY_CARDS,
}))

export function getWorkflowCardsStore(projectId: string | null): Store<WorkflowCardsStoreState> {
  return workflowCardsRegistry.getStore(projectId)
}

export function getWorkflowCardsSnapshot(projectId: string | null): Map<string, WorkflowCard> {
  return workflowCardsRegistry.getState(projectId).cards
}

export function getWorkflowCardSnapshot(projectId: string | null, ticketId: string): WorkflowCard | undefined {
  return workflowCardsRegistry.getState(projectId).cards.get(ticketId)
}

/** Updates a single ticket's cached model/effort fields immediately after saving or resetting ticket models. */
export function patchWorkflowCardModels(projectId: string | null, workflow: Workflow): void {
  if (!projectId) {
    return
  }

  const entry = workflowCardsRegistry.getEntry(projectId)
  entry.store.setState((prev) => {
    const existing = prev.cards.get(workflow.ticketId)

    if (!existing) {
      return prev
    }

    const updated: WorkflowCard = {
      ...existing,
      codeModel: workflow.codeModel ?? null,
      codeEffort: workflow.codeEffort ?? null,
      reviewModel: workflow.reviewModel ?? null,
      reviewEffort: workflow.reviewEffort ?? null,
    }
    const nextCards = new Map(prev.cards)
    nextCards.set(workflow.ticketId, updated)
    return { cards: nextCards }
  })
}

/** Triggers a REST refresh of the project's workflow cards with structural sharing per ticket. */
export function refreshWorkflowCards(projectId: string | null): void {
  if (!projectId) {
    return
  }

  const entry = workflowCardsRegistry.getEntry(projectId)
  const request = ++entry.requestId

  listWorkflowCards(projectId)
    .then((list) => {
      if (request !== entry.requestId) {
        return
      }

      const incoming = new Map<string, WorkflowCard>()

      for (const card of list) {
        incoming.set(card.ticketId, card)
      }

      entry.store.setState((prev) => {
        const nextCards = preserveMapValues(prev.cards, incoming)

        if (Object.is(nextCards, prev.cards)) {
          return prev
        }

        return { cards: nextCards }
      })
    })
    .catch(() => {
      // The board still shows the tickets; workflow details come back with the next event.
    })
}

/** Keeps the project-scoped workflow cards store synced without subscribing the caller to re-renders. */
export function useSyncWorkflowCards(projectId: string | null, rt: Realtime | null, refreshKey = 0): void {
  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    const { isFirst, release } = workflowCardsRegistry.acquire(projectId)

    if (isFirst) {
      refreshWorkflowCards(projectId)
    }

    return release
  }, [projectId])

  useEffect(() => {
    if (!projectId || refreshKey === 0) {
      return
    }

    refreshWorkflowCards(projectId)
  }, [projectId, refreshKey])

  const handleEvents = useCallback(() => {
    refreshWorkflowCards(projectId)
  }, [projectId])

  useRealtimeEvents(rt, EVENTS, projectId, handleEvents)
}

/** Granular selector for a single ticket's workflow summary. */
export function useWorkflowCard(projectId: string | null, ticketId: string | null): WorkflowCard | null {
  const store = getWorkflowCardsStore(projectId)
  const select = useCallback(
    (s: WorkflowCardsStoreState) => (ticketId ? (s.cards.get(ticketId) ?? null) : null),
    [ticketId],
  )
  return useStore(store, select)
}

export function useWorkflowCardsMap(projectId: string | null): Map<string, WorkflowCard> {
  const store = getWorkflowCardsStore(projectId)
  return useStore(store, (s) => s.cards)
}

/** Selects only the ticketId -> Column mapping so non-column workflow updates do not re-render the Board layout. */
export function useTicketColumnMap(projectId: string | null): ReadonlyMap<string, Column> {
  const store = getWorkflowCardsStore(projectId)
  const select = useCallback((s: WorkflowCardsStoreState) => {
    const map = new Map<string, Column>()

    for (const [id, card] of s.cards) {
      map.set(id, card.column)
    }

    return map
  }, [])
  return useStore(store, select, shallowEqual)
}

function columnIdListsEqual(a: ReadonlyMap<Column, string[]>, b: ReadonlyMap<Column, string[]>): boolean {
  if (a.size !== b.size) {
    return false
  }

  for (const [col, idsA] of a) {
    const idsB = b.get(col)

    if (!idsB || !shallowEqual(idsA, idsB)) {
      return false
    }
  }

  return true
}

/** Granular selector returning ordered ticket IDs grouped by column; updates only on list or column changes. */
export function useTicketIdsByColumn(projectId: string | null): ReadonlyMap<Column, string[]> {
  const ticketsStore = getTicketsStore(projectId)
  const workflowsStore = getWorkflowCardsStore(projectId)
  const stores = useMemo<readonly ReadonlyStore[]>(() => [ticketsStore, workflowsStore], [ticketsStore, workflowsStore])

  const select = useCallback(() => {
    const grouped = new Map<Column, string[]>()

    for (const col of COLUMNS) {
      grouped.set(col.id, [])
    }

    const tickets = getTicketsSnapshot(projectId).tickets
    const cards = getWorkflowCardsSnapshot(projectId)

    for (const ticket of tickets) {
      const col = (cards.get(ticket.id)?.column ?? ticket.column) as Column
      const bucket = grouped.get(col)

      if (bucket) {
        bucket.push(ticket.id)
      }
    }

    return grouped
  }, [projectId])

  return useMultiStore(stores, select, columnIdListsEqual)
}

/** Workflow summaries of every card in the project, keyed by ticket id; reloaded on WorkflowChanged, WorkflowDeliveryChanged and WorkflowWaitingChanged. */
export function useWorkflowCards(projectId: string | null, rt: Realtime | null, refreshKey = 0): Map<string, WorkflowCard> {
  useSyncWorkflowCards(projectId, rt, refreshKey)
  return useWorkflowCardsMap(projectId)
}
