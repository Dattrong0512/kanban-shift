import { useCallback, useEffect, useRef, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { gitStatus, type WorkingTreeStatus } from '../../lib/git'
import { useGitChanged, type Realtime } from '../../lib/realtime'

export interface GitStatusState {
  status: WorkingTreeStatus | null
  error: string | null
  /** Bumped on manual refresh and when watcher-driven status signature changes so dependent views reload. */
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

/** Deterministic signature of working-tree changes used to avoid reloading diffs on no-op watcher events. */
export function statusSignature(status: WorkingTreeStatus): string {
  const files = status.files
    .map((f) => `${f.kind}:${f.indexStatus}${f.worktreeStatus}:${f.path}:${f.originalPath ?? ''}`)
    .join('\n')
  return [
    status.branch ?? '',
    status.detached ? '1' : '0',
    status.headSha ?? '',
    status.upstream ?? '',
    String(status.ahead),
    String(status.behind),
    status.hasCommits ? '1' : '0',
    status.hasRemote !== false ? '1' : '0',
    files,
  ].join('|')
}

/** Working-tree status of the current project or ticket workspace, refreshed on demand and on matching GitChanged events. */
export function useGitStatus(projectId: string | null, rt: Realtime | null, ticketId?: string): GitStatusState {
  const [snapshot, setSnapshot] = useState<GitStatusSnapshot>({
    projectId: null,
    ticketId: undefined,
    status: null,
    error: null,
  })
  const [version, setVersion] = useState(0)
  const latest = useRef(0)
  const signatureRef = useRef<{ projectId: string | null; ticketId: string | undefined; value: string | null }>({
    projectId: null,
    ticketId: undefined,
    value: null,
  })
  const abortRef = useRef<AbortController | null>(null)

  const fetchStatus = useCallback(
    (forceVersionBump: boolean) => {
      const request = ++latest.current
      abortRef.current?.abort()

      if (!projectId) {
        abortRef.current = null
        return
      }

      const controller = new AbortController()
      abortRef.current = controller

      gitStatus(projectId, ticketId, controller.signal)
        .then((s) => {
          if (request !== latest.current || controller.signal.aborted) {
            return
          }

          const nextSig = statusSignature(s)
          const sameTarget = signatureRef.current.projectId === projectId && signatureRef.current.ticketId === ticketId
          const changed = !sameTarget || signatureRef.current.value !== nextSig
          signatureRef.current = { projectId, ticketId, value: nextSig }
          setSnapshot({ projectId, ticketId, status: s, error: null })

          if (forceVersionBump || changed) {
            setVersion((v) => v + 1)
          }
        })
        .catch((e: unknown) => {
          if (request !== latest.current || controller.signal.aborted) {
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
    },
    [projectId, ticketId],
  )

  const refresh = useCallback(() => {
    fetchStatus(true)
  }, [fetchStatus])

  const refreshFromWatcher = useCallback(() => {
    fetchStatus(false)
  }, [fetchStatus])

  useEffect(() => {
    fetchStatus(true)
    return () => {
      abortRef.current?.abort()
    }
  }, [fetchStatus])

  useGitChanged(rt, projectId, refreshFromWatcher, ticketId)

  const setStatus = useCallback(
    (s: WorkingTreeStatus) => {
      if (!projectId) {
        return
      }

      signatureRef.current = { projectId, ticketId, value: statusSignature(s) }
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
