import { useCallback, useEffect, useMemo, useState } from 'react'
import { apiErrorMessage } from '../../lib/api'
import { hasActiveTicketDiffStore, refreshTicketChangesForPaths } from './diffStore'
import { gitStatus, type TicketDiffStats, type WorkingTreeStatus } from './gitApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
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

interface GitChangedPayload {
  projectId?: string
  workspaceId?: string
  ticketId?: string
  paths?: readonly string[] | null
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

/**
 * Matches a realtime `GitChanged` envelope against either a ticket worktree (`ticketId`) or a main project checkout.
 * Supports both legacy `payload.workspaceId` and additive ticket-scoped `payload.ticketId` / `envelope.ticketId`.
 */
export function matchesGitChangedEvent(
  event: EventEnvelope,
  projectId: string | null,
  ticketId?: string,
): boolean {
  if (event.type !== 'GitChanged') {
    return false
  }

  const payload = event.payload as GitChangedPayload | null | undefined
  const eventProjectId = event.projectId ?? payload?.projectId

  if (projectId && eventProjectId && eventProjectId !== projectId) {
    return false
  }

  const payloadTicketId = payload?.ticketId ?? event.ticketId
  const payloadWorkspaceId = payload?.workspaceId

  if (ticketId) {
    if (payloadTicketId) {
      return payloadTicketId === ticketId
    }

    if (payloadWorkspaceId) {
      return payloadWorkspaceId === ticketId
    }

    return false
  }

  if (!projectId) {
    return false
  }

  if (payloadTicketId && payloadTicketId !== projectId) {
    return false
  }

  if (payloadWorkspaceId && payloadWorkspaceId !== projectId) {
    return false
  }

  return true
}

/**
 * Subscribes to `GitChanged` events scoped to a project checkout or a specific ticket worktree.
 * Joins `ticket:{ticketId}` when `ticketId` is provided so ticket-scoped broadcasts are always received.
 */
export function useTicketGitChanged(
  rt: Realtime | null,
  projectId: string | null,
  ticketId: string | undefined,
  onChange: (paths: readonly string[] | null) => void,
): void {
  useEffect(() => {
    if (!rt || (!projectId && !ticketId)) {
      return undefined
    }

    const leaveProject = projectId ? rt.subscribeProject(projectId) : undefined
    const leaveTicket = ticketId ? rt.subscribeTicket(ticketId) : undefined

    const unsubscribe = rt.subscribe((batch) => {
      const paths = new Set<string>()
      let matchedAny = false
      let fullInvalidation = false

      for (const event of batch) {
        if (!matchesGitChangedEvent(event, projectId, ticketId)) {
          continue
        }

        matchedAny = true
        const payload = event.payload as GitChangedPayload | null | undefined

        if (!payload?.paths || payload.paths.length === 0) {
          fullInvalidation = true
          break
        }

        for (const path of payload.paths) {
          if (path) {
            paths.add(path)
          }
        }
      }

      if (!matchedAny) {
        return
      }

      if (fullInvalidation || paths.size === 0) {
        onChange(null)
        return
      }

      onChange([...paths])
    })

    const offReconnected = rt.onReconnected?.(() => {
      onChange(null)
    })

    return () => {
      unsubscribe()
      offReconnected?.()
      leaveTicket?.()
      leaveProject?.()
    }
  }, [rt, projectId, ticketId, onChange])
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

    const entry = gitStatusRegistry.getEntry(key)
    const { isFirst, release } = gitStatusRegistry.acquire(key)

    if (isFirst) {
      refreshGitStatus(projectId, ticketId, true)
    }

    return () => {
      release()

      if (entry.syncCount === 0) {
        abortControllers.get(key)?.abort()
        abortControllers.delete(key)
      }
    }
  }, [projectId, ticketId, key])

  const handleChanged = useCallback(
    (paths: readonly string[] | null) => {
      refreshGitStatus(projectId, ticketId, false)

      if (ticketId && hasActiveTicketDiffStore(ticketId)) {
        void refreshTicketChangesForPaths(ticketId, paths)
      }
    },
    [projectId, ticketId],
  )

  useTicketGitChanged(rt, projectId, ticketId, handleChanged)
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

interface DiffStatsSignalPayload {
  projectId?: string
  ticketId?: string
  filesChanged?: number
  linesAdded?: number
  linesRemoved?: number
}

/**
 * Live changed-file and +/- line stats for a ticket workspace.
 * Subscribes to realtime `TicketDiffStatsChanged` SignalR pushes (when emitted by backend RepoWatcher)
 * and falls back cleanly to the synced ticket Git status file count.
 */
export function useTicketDiffStats(
  projectId: string | null,
  ticketId: string | null,
  rt: Realtime | null,
  enabled = true,
): TicketDiffStats {
  const activeProjectId = enabled ? projectId : null
  const activeTicketId = enabled && ticketId ? ticketId : undefined
  const git = useGitStatus(activeProjectId, rt, activeTicketId)
  const [liveStats, setLiveStats] = useState<{
    key: string
    filesChanged: number
    linesAdded: number
    linesRemoved: number
  } | null>(null)

  const currentKey = activeProjectId && activeTicketId ? `${activeProjectId}:${activeTicketId}` : null

  useEffect(() => {
    if (!rt || !activeProjectId || !activeTicketId || !currentKey) {
      return undefined
    }

    const leaveProject = rt.subscribeProject(activeProjectId)
    const leaveTicket = rt.subscribeTicket(activeTicketId)
    const unsubscribe = rt.subscribe((batch: EventEnvelope[]) => {
      for (let i = batch.length - 1; i >= 0; i--) {
        const envelope = batch[i]

        if (!envelope || envelope.type !== 'TicketDiffStatsChanged') {
          continue
        }

        const payload = envelope.payload as DiffStatsSignalPayload | null | undefined

        if (!payload || typeof payload !== 'object') {
          continue
        }

        const matchesTicket =
          payload.ticketId === activeTicketId || envelope.ticketId === activeTicketId

        if (!matchesTicket) {
          continue
        }

        const filesChanged =
          typeof payload.filesChanged === 'number' && Number.isFinite(payload.filesChanged)
            ? Math.max(0, Math.round(payload.filesChanged))
            : 0
        const linesAdded =
          typeof payload.linesAdded === 'number' && Number.isFinite(payload.linesAdded)
            ? Math.max(0, Math.round(payload.linesAdded))
            : 0
        const linesRemoved =
          typeof payload.linesRemoved === 'number' && Number.isFinite(payload.linesRemoved)
            ? Math.max(0, Math.round(payload.linesRemoved))
            : 0

        setLiveStats({
          key: currentKey,
          filesChanged,
          linesAdded,
          linesRemoved,
        })
        return
      }
    })

    return () => {
      unsubscribe()
      leaveTicket()
      leaveProject()
    }
  }, [rt, activeProjectId, activeTicketId, currentKey])

  const statusFileCount = useMemo(() => {
    if (!git.status || git.status.files.length === 0) {
      return 0
    }

    return new Set(git.status.files.filter((f) => !f.isNestedRepository).map((f) => f.path)).size
  }, [git.status])

  if (liveStats && liveStats.key === currentKey) {
    return {
      filesChanged: liveStats.filesChanged,
      linesAdded: liveStats.linesAdded,
      linesRemoved: liveStats.linesRemoved,
    }
  }

  return {
    filesChanged: statusFileCount,
    linesAdded: null,
    linesRemoved: null,
  }
}
