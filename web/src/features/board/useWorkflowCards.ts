import { useCallback, useEffect, useRef, useState } from 'react'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { listWorkflowCards, type WorkflowCard } from '../../lib/workflow'

const EVENTS = ['WorkflowChanged', 'WorkflowDeliveryChanged', 'WorkflowWaitingChanged'] as const

interface WorkflowCardsSnapshot {
  projectId: string | null
  cards: Map<string, WorkflowCard>
}

const EMPTY_CARDS = new Map<string, WorkflowCard>()

/** Workflow summaries of every card in the project, keyed by ticket id; reloaded on WorkflowChanged, WorkflowDeliveryChanged and WorkflowWaitingChanged. */
export function useWorkflowCards(projectId: string | null, rt: Realtime | null, refreshKey = 0): Map<string, WorkflowCard> {
  const [snapshot, setSnapshot] = useState<WorkflowCardsSnapshot>({
    projectId: null,
    cards: EMPTY_CARDS,
  })
  const latest = useRef(0)

  const refresh = useCallback(() => {
    const request = ++latest.current

    if (!projectId) {
      return
    }

    listWorkflowCards(projectId)
      .then((list) => {
        if (request === latest.current) {
          setSnapshot({
            projectId,
            cards: new Map(list.map((c) => [c.ticketId, c])),
          })
        }
      })
      .catch(() => {
        // The board still shows the tickets; workflow details come back with the next event.
      })
  }, [projectId])

  useEffect(() => {
    refresh()
  }, [refresh, refreshKey])

  useRealtimeEvents(rt, EVENTS, projectId, refresh)

  return projectId !== null && snapshot.projectId === projectId ? snapshot.cards : EMPTY_CARDS
}
