import { useCallback, useEffect, useRef, useState } from 'react'
import { ApiError } from '../../lib/api'
import type { Realtime } from '../../lib/realtime'
import { gitFileDiff, normalizeRepoPathKey, type DiffMode, type FileDiff } from './gitApi'
import { useTicketGitChanged } from './useGitStatus'

type DiffRequestState =
  | { key: null; status: 'idle' }
  | { key: string; status: 'loading' }
  | { key: string; status: 'ready'; diff: FileDiff }
  | { key: string; status: 'error'; message: string; detail?: string | null }

const IDLE_DIFF_STATE: DiffRequestState = { key: null, status: 'idle' }
const DIFF_SLOW_THRESHOLD_MS = 10_000

interface OpenFileDiffOptions {
  projectId: string
  ticketId?: string
  mode: DiffMode
  committedBaseRef: string
  openFile: string | null
  version: number
  retryTick: number
  realtime: Realtime | null
}

export function useOpenFileDiff({
  projectId,
  ticketId,
  mode,
  committedBaseRef,
  openFile,
  version,
  retryTick,
  realtime,
}: OpenFileDiffOptions) {
  const [diffState, setDiffState] = useState<DiffRequestState>(IDLE_DIFF_STATE)
  const [slowDiffKey, setSlowDiffKey] = useState<string | null>(null)
  const [diffRetryTick, setDiffRetryTick] = useState(0)
  const [discoveredNested, setDiscoveredNested] = useState<Set<string>>(() => new Set())
  const [forcedRequestKey, setForcedRequestKey] = useState<string | null>(null)
  const [loadingAnyway, setLoadingAnyway] = useState(false)
  const diffAbortRef = useRef<AbortController | null>(null)

  // File contents can change even when their Git status stays identical.
  const refreshOpenDiff = useCallback((paths: readonly string[] | null) => {
    if (!openFile) {
      return
    }

    const selectedPath = normalizeRepoPathKey(openFile).toLowerCase()
    if (paths === null || paths.some((path) => {
      const changedPath = normalizeRepoPathKey(path).toLowerCase()
      return selectedPath === changedPath || selectedPath.startsWith(`${changedPath}/`)
    })) {
      setDiffRetryTick((version) => version + 1)
    }
  }, [openFile])
  useTicketGitChanged(realtime, projectId, ticketId, refreshOpenDiff)

  const diffRequestKey = openFile ? `${projectId}|${ticketId ?? ''}|${mode}|${committedBaseRef}|${openFile}` : null
  const forceScopeKey = `${diffRequestKey ?? ''}|${version}|${retryTick}|${diffRetryTick}`
  const forceLoad = forcedRequestKey === forceScopeKey

  const effectiveDiffState: DiffRequestState = !diffRequestKey
    ? IDLE_DIFF_STATE
    : diffState.key === diffRequestKey
      ? diffState
      : { key: diffRequestKey, status: 'loading' }

  const isDiffSlow = effectiveDiffState.status === 'loading' && slowDiffKey === diffRequestKey

  useEffect(() => {
    if (!openFile || !diffRequestKey) {
      diffAbortRef.current?.abort()
      diffAbortRef.current = null
      return undefined
    }

    let cancelled = false
    const controller = new AbortController()
    diffAbortRef.current = controller
    const requestKey = diffRequestKey

    const slowTimer = window.setTimeout(() => {
      if (!cancelled) {
        setSlowDiffKey(requestKey)
      }
    }, DIFF_SLOW_THRESHOLD_MS)

    gitFileDiff(projectId, mode, openFile, committedBaseRef || undefined, ticketId, {
      force: forceLoad,
      signal: controller.signal,
    })
      .then((d) => {
        if (cancelled || controller.signal.aborted) {
          return
        }

        window.clearTimeout(slowTimer)
        setSlowDiffKey((prev) => (prev === requestKey ? null : prev))
        setLoadingAnyway(false)
        setDiffState({ key: requestKey, status: 'ready', diff: d })

        if (d.kind === 'nestedRepository') {
          const normalized = normalizeRepoPathKey(openFile)
          setDiscoveredNested((prev) => {
            if (prev.has(normalized)) {
              return prev
            }

            const next = new Set(prev)
            next.add(normalized)
            return next
          })
        }
      })
      .catch((e: unknown) => {
        if (cancelled || controller.signal.aborted) {
          return
        }

        window.clearTimeout(slowTimer)
        setSlowDiffKey((prev) => (prev === requestKey ? null : prev))
        setLoadingAnyway(false)
        setDiffState({
          key: requestKey,
          status: 'error',
          message: e instanceof ApiError ? e.message : 'Could not read the file diff.',
          detail: e instanceof ApiError ? e.detail : undefined,
        })
      })

    return () => {
      cancelled = true
      window.clearTimeout(slowTimer)
      controller.abort()

      if (diffAbortRef.current === controller) {
        diffAbortRef.current = null
      }
    }
  }, [projectId, ticketId, mode, committedBaseRef, openFile, diffRequestKey, version, retryTick, diffRetryTick, forceLoad])

  const retryDiff = () => {
    if (!diffRequestKey) {
      return
    }

    setSlowDiffKey(null)
    setDiffState({ key: diffRequestKey, status: 'loading' })
    setDiffRetryTick((t) => t + 1)
  }

  const cancelDiff = () => {
    diffAbortRef.current?.abort()
    diffAbortRef.current = null
    setSlowDiffKey(null)
    setDiffState(IDLE_DIFF_STATE)
  }

  const handleLoadAnyway = useCallback(() => {
    if (!openFile) {
      return
    }

    setLoadingAnyway(true)
    setForcedRequestKey(forceScopeKey)
  }, [openFile, forceScopeKey])

  return { effectiveDiffState, isDiffSlow, retryDiff, cancelDiff, handleLoadAnyway, loadingAnyway, discoveredNested }
}
