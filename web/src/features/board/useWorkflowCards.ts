import { useCallback, useEffect, useRef, useState } from 'react'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { listWorkflowCards, type WorkflowCard } from '../../lib/workflow'

const EVENTS = ['WorkflowChanged', 'WorkflowDeliveryChanged', 'WorkflowWaitingChanged'] as const

/** Workflow summaries of every card in the project, keyed by ticket id; reloaded on WorkflowChanged, WorkflowDeliveryChanged and WorkflowWaitingChanged. */
export function useWorkflowCards(projectId: string | null, rt: Realtime | null): Map<string, WorkflowCard> {
  const [cards, setCards] = useState<Map<string, WorkflowCard>>(() => new Map())
  const latest = useRef(0)

  const refresh = useCallback(() => {
    if (!projectId) {
      return
    }

    const request = ++latest.current
    listWorkflowCards(projectId)
      .then((list) => {
        if (request === latest.current) {
          setCards(new Map(list.map((c) => [c.ticketId, c])))
        }
      })
      .catch(() => {
        // The board still shows the tickets; workflow details come back with the next event.
      })
  }, [projectId])

  useEffect(() => {
    refresh()
  }, [refresh])

  useRealtimeEvents(rt, EVENTS, projectId, refresh)

  return projectId ? cards : new Map()
}
