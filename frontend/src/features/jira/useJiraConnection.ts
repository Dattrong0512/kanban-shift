import { useCallback, useEffect, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { getJiraConnection, type JiraConnection } from '../../lib/jira'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

const JIRA_EVENTS = ['JiraConnectionChanged'] as const

/** Reads and tracks the global Atlassian Jira connection state without importing the full JiraView bundle. */
export function useJiraConnection(rt: Realtime | null) {
  const [connection, setConnection] = useState<JiraConnection | null>(null)
  const [error, setError] = useState<string | null>(null)

  const reload = useCallback(() => {
    getJiraConnection()
      .then((c) => {
        setConnection(c)
        setError(null)
      })
      .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not read the Jira connection.')))
  }, [])

  useEffect(() => {
    reload()
  }, [reload])

  useRealtimeEvents(rt, JIRA_EVENTS, null, reload)

  return { connection, setConnection, error, reload }
}
