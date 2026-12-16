import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { gitStatus, type WorkingTreeStatus } from '../../lib/git'
import { useGitChanged, type Realtime } from '../../lib/realtime'

export interface GitStatusState {
  status: WorkingTreeStatus | null
  error: string | null
  /** Bumped on every refresh so dependent views (diff list, open file) can reload too. */
  version: number
  refresh: () => void
  setStatus: (s: WorkingTreeStatus) => void
}

interface GitStatusSnapshot {
  projectId: string | null
  ticketId: string | undefined
  status: WorkingTreeStatus | null
  error: string | null
}

/** Working-tree status of the current project, refreshed on demand and whenever the watcher reports a change. */
export function useGitStatus(projectId: string | null, rt: Realtime | null, ticketId?: string): GitStatusState {
  const [snapshot, setSnapshot] = useState<GitStatusSnapshot>({
    projectId: null,
    ticketId: undefined,
    status: null,
    error: null,
  })
  const [version, setVersion] = useState(0)
  const latest = useRef(0)

  const refresh = useCallback(() => {
    const request = ++latest.current

    if (!projectId) {
      return
    }

    gitStatus(projectId, ticketId)
      .then((s) => {
        if (request !== latest.current) {
          return
        }

        setSnapshot({ projectId, ticketId, status: s, error: null })
        setVersion((v) => v + 1)
      })
      .catch((e: unknown) => {
        if (request !== latest.current) {
          return
        }

        const message = apiErrorMessage(e, 'Could not read the Git status.')
        setSnapshot((prev) => ({
          projectId,
          ticketId,
          status: prev.projectId === projectId && prev.ticketId === ticketId ? prev.status : null,
          error: message,
        }))
      })
  }, [projectId, ticketId])

  useEffect(() => {
    refresh()
  }, [refresh])

  useGitChanged(rt, projectId, refresh)

  const setStatus = useCallback(
    (s: WorkingTreeStatus) => {
      if (!projectId) {
        return
      }

      setSnapshot({ projectId, ticketId, status: s, error: null })
      setVersion((v) => v + 1)
    },
    [projectId, ticketId],
  )

  const matches = projectId !== null && snapshot.projectId === projectId && snapshot.ticketId === ticketId
  return {
    status: matches ? snapshot.status : null,
    error: matches ? snapshot.error : null,
    version,
    refresh,
    setStatus,
  }
}
