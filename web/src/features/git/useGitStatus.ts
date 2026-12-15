import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from '../../lib/api'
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

/** Working-tree status of the current project, refreshed on demand and whenever the watcher reports a change. */
export function useGitStatus(projectId: string | null, rt: Realtime | null, ticketId?: string): GitStatusState {
  const [status, setStatusState] = useState<WorkingTreeStatus | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [version, setVersion] = useState(0)
  const latest = useRef(0)

  const refresh = useCallback(() => {
    if (!projectId) {
      return
    }

    const request = ++latest.current

    gitStatus(projectId, ticketId)
      .then((s) => {
        if (request !== latest.current) {
          return
        }

        setStatusState(s)
        setError(null)
        setVersion((v) => v + 1)
      })
      .catch((e: unknown) => {
        if (request !== latest.current) {
          return
        }

        setError(e instanceof ApiError ? e.message : 'Could not read the Git status.')
      })
  }, [projectId, ticketId])

  useEffect(() => {
    refresh()
  }, [refresh])

  useGitChanged(rt, projectId, refresh)

  const setStatus = useCallback((s: WorkingTreeStatus) => {
    setStatusState(s)
    setVersion((v) => v + 1)
  }, [])

  return { status: projectId ? status : null, error, version, refresh, setStatus }
}
