import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { getPullRequest, refreshPullRequest, type PullRequestSnapshot } from './checkoutApi'

export interface PullRequestState {
  snapshot: PullRequestSnapshot | null
  busy: boolean
  error: string
  /** Asks GitHub or GitLab again. */
  refresh: () => Promise<void>
}

/** What is known about the pull request of a branch. Null values while there is no ticket or branch. */
export function usePullRequest(projectId: string, ticketId: string | null, branch: string | null, checkoutId: string): PullRequestState {
  const [snapshot, setSnapshot] = useState<PullRequestSnapshot | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const sequence = useRef(0)

  const load = useCallback(
    (signal?: AbortSignal) => {
      if (!ticketId || !branch) {
        return
      }

      const request = ++sequence.current
      const current = () => !signal?.aborted && request === sequence.current

      getPullRequest(ticketId, branch, signal)
        .then((data) => {
          if (current()) {
            setSnapshot(data.snapshot ?? null)
            setError('')
          }
        })
        .catch((e: unknown) => {
          if (current()) {
            setError(apiErrorMessage(e, 'Could not load pull request.'))
          }
        })
    },
    [ticketId, branch],
  )

  useEffect(() => {
    const controller = new AbortController()
    load(controller.signal)
    return () => controller.abort()
  }, [load])

  useRealtimeEvents(
    useRealtime(),
    ['PullRequestChanged'],
    projectId,
    useCallback(
      (events) => {
        if (!events || events.some((e) => e.ticketId === ticketId)) {
          load()
        }
      },
      [load, ticketId],
    ),
  )

  const refresh = useCallback(async () => {
    if (!ticketId) {
      return
    }

    setBusy(true)
    setError('')
    const request = ++sequence.current

    try {
      const data = await refreshPullRequest(ticketId, checkoutId, false)

      if (request === sequence.current) {
        setSnapshot(data.snapshot)
      }
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Could not refresh pull request.'))
    } finally {
      setBusy(false)
    }
  }, [ticketId, checkoutId])

  return { snapshot, busy, error, refresh }
}
