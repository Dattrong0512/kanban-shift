import { useCallback, useEffect, useMemo } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { gitStatus, type WorkingTreeStatus } from '../../lib/git'
import { useGitChanged, type Realtime } from '../../lib/realtime'
import { createProjectStoreRegistry, preserveItem, useStore } from '../../lib/store'

export interface GitStatusState {
  status: WorkingTreeStatus | null
  error: string | null
  /** Bumped on every refresh so dependent views (diff list, open file) can reload too. */
  version: number
  refresh: () => void
  setStatus: (s: WorkingTreeStatus) => void
}

export interface GitStatusStoreState {
  status: WorkingTreeStatus | null
  error: string | null
  version: number
}

const gitStatusRegistry = createProjectStoreRegistry<GitStatusStoreState>(() => ({
  status: null,
  error: null,
  version: 0,
}))

function gitStatusKey(projectId: string | null, ticketId?: string): string | null {
  if (!projectId) {
    return null
  }

  return ticketId ? `${projectId}:${ticketId}` : projectId
}

/** Triggers a REST refresh of the project or ticket working-tree status with structural sharing on `status`. */
export function refreshGitStatus(projectId: string | null, ticketId?: string): void {
  const key = gitStatusKey(projectId, ticketId)

  if (!projectId || !key) {
    return
  }

  const entry = gitStatusRegistry.getEntry(key)
  const request = ++entry.requestId

  gitStatus(projectId, ticketId)
    .then((incoming) => {
      if (request !== entry.requestId) {
        return
      }

      entry.store.setState((prev) => ({
        status: preserveItem(prev.status, incoming),
        error: null,
        version: prev.version + 1,
      }))
    })
    .catch((e: unknown) => {
      if (request !== entry.requestId) {
        return
      }

      const message = apiErrorMessage(e, 'Could not read the Git status.')
      entry.store.setState((prev) => {
        if (prev.error === message) {
          return prev
        }

        return {
          status: prev.status,
          error: message,
          version: prev.version,
        }
      })
    })
}

export function setGitStatusValue(projectId: string | null, status: WorkingTreeStatus, ticketId?: string): void {
  const key = gitStatusKey(projectId, ticketId)

  if (!key) {
    return
  }

  const entry = gitStatusRegistry.getEntry(key)
  entry.store.setState((prev) => ({
    status: preserveItem(prev.status, status),
    error: null,
    version: prev.version + 1,
  }))
}

/** Keeps the project/ticket Git status store synced with REST + SignalR without re-rendering the caller. */
export function useSyncGitStatus(projectId: string | null, rt: Realtime | null, ticketId?: string): void {
  const key = gitStatusKey(projectId, ticketId)

  useEffect(() => {
    if (!projectId || !key) {
      return undefined
    }

    const { isFirst, release } = gitStatusRegistry.acquire(key)

    if (isFirst) {
      refreshGitStatus(projectId, ticketId)
    }

    return release
  }, [projectId, ticketId, key])

  const handleChanged = useCallback(() => {
    refreshGitStatus(projectId, ticketId)
  }, [projectId, ticketId])

  useGitChanged(rt, projectId, handleChanged)
}

export function useGitStatusValue(projectId: string | null, ticketId?: string): WorkingTreeStatus | null {
  const store = gitStatusRegistry.getStore(gitStatusKey(projectId, ticketId))
  return useStore(store, (s) => s.status)
}

/** Granular selector returning the unique changed file path count; only re-renders when the integer changes. */
export function useGitChangedFileCount(projectId: string | null): number {
  const store = gitStatusRegistry.getStore(gitStatusKey(projectId))
  return useStore(store, (s) => {
    if (!s.status || s.status.files.length === 0) {
      return 0
    }

    return new Set(s.status.files.map((f) => f.path)).size
  })
}

/** Reads the already-synced project/ticket Git status store without adding another SignalR subscription. */
export function useGitStatusState(projectId: string | null, ticketId?: string): GitStatusState {
  const store = gitStatusRegistry.getStore(gitStatusKey(projectId, ticketId))
  const status = useStore(store, (s) => s.status)
  const error = useStore(store, (s) => s.error)
  const version = useStore(store, (s) => s.version)

  const refresh = useCallback(() => {
    refreshGitStatus(projectId, ticketId)
  }, [projectId, ticketId])

  const setStatus = useCallback(
    (s: WorkingTreeStatus) => {
      setGitStatusValue(projectId, s, ticketId)
    },
    [projectId, ticketId],
  )

  return useMemo(
    () => ({
      status,
      error,
      version,
      refresh,
      setStatus,
    }),
    [status, error, version, refresh, setStatus],
  )
}

/** Working-tree status of the current project, refreshed on demand and whenever the watcher reports a change. */
export function useGitStatus(projectId: string | null, rt: Realtime | null, ticketId?: string): GitStatusState {
  useSyncGitStatus(projectId, rt, ticketId)
  return useGitStatusState(projectId, ticketId)
}
