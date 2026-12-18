import { useCallback, useEffect, useRef, useState } from 'react'
import { listAgentSummaries, type AgentSummary } from '../../lib/agents'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'

const EVENTS = ['AgentSummaryChanged'] as const

interface AgentSummariesSnapshot {
  projectId: string | null
  summaries: Map<string, AgentSummary>
}

const EMPTY_SUMMARIES = new Map<string, AgentSummary>()

/**
 * Live board-card agent summaries keyed by ticket id.
 * Fetches the initial snapshot from GET /api/projects/{projectId}/agents and applies live
 * AgentSummaryChanged SignalR events incrementally via useRealtimeEvents (re-fetching on reconnect).
 */
export function useAgentSummaries(projectId: string | null, realtime: Realtime | null): Map<string, AgentSummary> {
  const [snapshot, setSnapshot] = useState<AgentSummariesSnapshot>({
    projectId: null,
    summaries: EMPTY_SUMMARIES,
  })
  const latest = useRef(0)

  const refresh = useCallback(() => {
    const request = ++latest.current

    if (!projectId) {
      return
    }

    listAgentSummaries(projectId)
      .then((list) => {
        if (request === latest.current) {
          setSnapshot({
            projectId,
            summaries: new Map(list.map((s) => [s.ticketId, s])),
          })
        }
      })
      .catch(() => {
        // The board still shows the tickets; agent summaries come back with the next event or reconnect.
      })
  }, [projectId])

  useEffect(() => {
    refresh()
  }, [refresh])

  const handleEvents = useCallback(
    (events?: EventEnvelope[]) => {
      if (!projectId) {
        return
      }

      if (!events || events.length === 0) {
        refresh()
        return
      }

      setSnapshot((prev) => {
        const base = prev.projectId === projectId ? new Map(prev.summaries) : new Map<string, AgentSummary>()
        let changed = false

        for (const envelope of events) {
          const summary = envelope.payload as AgentSummary | null | undefined

          if (!summary || typeof summary.ticketId !== 'string') {
            continue
          }

          if (summary.projectId && summary.projectId !== projectId) {
            continue
          }

          base.set(summary.ticketId, summary)
          changed = true
        }

        if (!changed) {
          return prev
        }

        return {
          projectId,
          summaries: base,
        }
      })
    },
    [projectId, refresh],
  )

  useRealtimeEvents(realtime, EVENTS, projectId, handleEvents)

  return projectId !== null && snapshot.projectId === projectId ? snapshot.summaries : EMPTY_SUMMARIES
}
