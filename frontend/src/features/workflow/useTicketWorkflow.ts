import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { getWorkflow, type Workflow } from './workflowApi'

const EVENTS = ['WorkflowChanged', 'WorkflowTeamChanged', 'WorkflowWaitingChanged', 'SessionChanged'] as const

export interface TicketWorkflow {
  workflow: Workflow | null
  loadError: string | null
  busy: boolean
  error: string | null
  /** Runs one workflow request and shows its result. Returns false when it failed. */
  run: (action: () => Promise<Workflow>) => Promise<boolean>
}

/** The full workflow of one ticket for a workspace pane, kept current by SignalR. Mount it with the ticket id as key. */
export function useTicketWorkflow(projectId: string, ticketId: string, realtime: Realtime | null): TicketWorkflow {
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const requestRef = useRef(0)

  const load = useCallback(() => {
    const request = ++requestRef.current
    getWorkflow(ticketId)
      .then((next) => {
        if (request === requestRef.current && next && Array.isArray(next.allowedActions)) {
          setWorkflow(next)
          setLoadError(null)
        }
      })
      .catch((e: unknown) => {
        if (request === requestRef.current) {
          setLoadError(apiErrorMessage(e, 'Could not load the ticket.'))
        }
      })
  }, [ticketId])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, EVENTS, projectId, load)

  const run = useCallback(async (action: () => Promise<Workflow>): Promise<boolean> => {
    setBusy(true)
    setError(null)

    try {
      const next = await action()
      requestRef.current += 1
      setWorkflow(next)
      return true
    } catch (e) {
      setError(apiErrorMessage(e, 'The action failed.'))
      return false
    } finally {
      setBusy(false)
    }
  }, [])

  return { workflow, loadError, busy, error, run }
}
