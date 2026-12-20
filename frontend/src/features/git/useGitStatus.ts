import { useCallback, useEffect, useMemo } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { gitStatus, type WorkingTreeStatus } from '../../lib/git'
import { useGitChanged, type Realtime } from '../../lib/realtime'
import { createProjectStoreRegistry, preserveItem, useStore } from '../../lib/store'

export interface GitStatusState {
  status: WorkingTreeStatus | null
  error: string | null
  /** Bumped on manual refresh and when watcher-driven status signature changes so dependent views reload. */
  version: number
  refresh: () => void
  setStatus: (s: WorkingTreeStatus) => void
}

export interface GitStatusStoreState {
  status: WorkingTreeStatus | null
  error: string | null
  version: number
  signature: string | null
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

const gitStatusRegistry = createProjectStoreRegistry<GitStatusStoreState>(() => ({
  status: null,
  error: null,
  version: 0,
  signature: null,
}))

const abortControllers = new Map<string, AbortController>()

function gitStatusKey(projectId: string | null, ticketId?: string): string | null {
  if (!projectId) {
    return null
  }

  return ticketId ? `${projectId}:${ticketId}` : projectId
}

/** Triggers a REST refresh of the project or ticket working-tree status with structural sharing and signature dedup. */
export function refreshGitStatus(projectId: string | null, ticketId?: string, forceVersionBump = true): void {
  const key = gitStatusKey(projectId, ticketId)

  if (!projectId || !key) {
    return
  }

  const entry = gitStatusRegistry.getEntry(key)
  const request = ++entry.requestId
  abortControllers.get(key)?.abort()
  const controller = new AbortController()
  abortControllers.set(key, controller)

  gitStatus(projectId, ticketId, controller.signal)
    .then((incoming) => {
      if (request !== entry.requestId || controller.signal.aborted) {
        return
      }

      if (abortControllers.get(key) === controller) {
        abortControllers.delete(key)
      }

      const nextSig = statusSignature(incoming)
      entry.store.setState((prev) => {
        const nextStatus = preserveItem(prev.status, incoming)
        const changed = prev.signature !== nextSig
        const nextVersion = forceVersionBump || changed ? prev.version + 1 : prev.version

        if (Object.is(nextStatus, prev.status) && prev.error === null && prev.version === nextVersion && prev.signature === nextSig) {
          return prev
        }

        return {
          status: nextStatus,
          error: null,
          version: nextVersion,
          signature: nextSig,
        }
      })
    })
    .catch((e: unknown) => {
      if (request !== entry.requestId || controller.signal.aborted) {
        return
      }

      if (abortControllers.get(key) === controller) {
        abortControllers.delete(key)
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
          signature: prev.signature,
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
  const nextSig = statusSignature(status)
  entry.store.setState((prev) => ({
    status: preserveItem(prev.status, status),
    error: null,
    version: prev.version + 1,
    signature: nextSig,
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
      refreshGitStatus(projectId, ticketId, true)
    }

    return () => {
      abortControllers.get(key)?.abort()
      abortControllers.delete(key)
      release()
    }
  }, [projectId, ticketId, key])

  const handleChanged = useCallback(() => {
    refreshGitStatus(projectId, ticketId, false)
  }, [projectId, ticketId])

  useGitChanged(rt, projectId, handleChanged, ticketId)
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
    refreshGitStatus(projectId, ticketId, true)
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
