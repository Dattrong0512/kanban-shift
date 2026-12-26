import { useEffect } from 'react'
import { ApiError, apiErrorMessage } from '../../lib/api'
import type { Realtime } from '../../lib/realtime'
import { createStore, preserveItem, useStore } from '../../lib/store'
import {
  applyAppUpdate,
  getAppUpdateStatus,
  isAppUpdateStatus,
  type AppUpdateState,
  type AppUpdateStatus,
} from './updateApi'

export type AppUpdateFeedbackKind = 'upToDate' | 'manual' | 'error'

export interface AppUpdateFeedback {
  kind: AppUpdateFeedbackKind
  message: string
  releaseUrl?: string | null
}

interface AppUpdateStoreState {
  status: AppUpdateStatus | null
  checking: boolean
  restartingToVersion: string | null
  feedback: AppUpdateFeedback | null
}

const INITIAL_STATE: AppUpdateStoreState = {
  status: null,
  checking: false,
  restartingToVersion: null,
  feedback: null,
}

const appUpdateStore = createStore<AppUpdateStoreState>(INITIAL_STATE)
const realtimeSubscriptions = new Map<Realtime, { count: number; unsubscribe: () => void }>()

let storeEpoch = 0
let statusVersion = 0
let activeMountCount = 0
let initialFetchStarted = false
let actionInFlight = false
let pollInFlight = false
let pollTimer: number | null = null
let feedbackTimer: number | null = null

export function formatVersion(version: string | null | undefined): string {
  const trimmed = version?.trim() ?? ''

  if (!trimmed) {
    return ''
  }

  return trimmed.startsWith('v') || trimmed.startsWith('V') ? `v${trimmed.slice(1)}` : `v${trimmed}`
}

function isApplyingState(state: AppUpdateState | undefined): boolean {
  return state === 'downloading' || state === 'verifying' || state === 'restarting'
}

function isBusyState(state: AppUpdateState | undefined): boolean {
  return state === 'checking' || isApplyingState(state)
}

function manualMessage(version: string | null): string {
  const label = formatVersion(version)
  return `${label || 'An update'} is available. This copy cannot update itself.`
}

function clearTimers(both: boolean): void {
  if (feedbackTimer !== null) {
    window.clearTimeout(feedbackTimer)
    feedbackTimer = null
  }

  if (both && pollTimer !== null) {
    window.clearInterval(pollTimer)
    pollTimer = null
  }
}

function setFeedback(feedback: AppUpdateFeedback | null): void {
  clearTimers(false)
  appUpdateStore.setState((prev) => ({
    ...prev,
    feedback,
  }))
}

function syncPolling(): void {
  const shouldPoll = activeMountCount > 0 && isBusyState(appUpdateStore.getState().status?.state)

  if (shouldPoll && pollTimer === null) {
    pollTimer = window.setInterval(() => {
      void fetchSilent(true)
    }, 600)
    return
  }

  if (!shouldPoll && pollTimer !== null) {
    window.clearInterval(pollTimer)
    pollTimer = null
  }
}

async function fetchSilent(isPoll: boolean): Promise<void> {
  if (isPoll && pollInFlight) {
    return
  }

  const epoch = storeEpoch
  const startedAtVersion = statusVersion

  if (isPoll) {
    pollInFlight = true
  }

  try {
    const incoming = await getAppUpdateStatus(false)

    if (epoch === storeEpoch && statusVersion === startedAtVersion && isAppUpdateStatus(incoming)) {
      applyIncomingStatus(incoming, false)
    }
  } catch (error: unknown) {
    if (isPoll && epoch === storeEpoch && error instanceof ApiError && error.status === 401 && pollTimer !== null) {
      window.clearInterval(pollTimer)
      pollTimer = null
    }
  } finally {
    if (isPoll) {
      pollInFlight = false
    }
  }
}

function applyIncomingStatus(
  incoming: AppUpdateStatus,
  fromUserAction: boolean,
): void {
  statusVersion += 1
  const prevState = appUpdateStore.getState()
  const wasApplying = isApplyingState(prevState.status?.state)
  let nextFeedback = prevState.feedback

  if (isApplyingState(incoming.state)) {
    clearTimers(false)
    nextFeedback = null
  } else if (incoming.state === 'error' && (fromUserAction || wasApplying)) {
    clearTimers(false)
    nextFeedback = {
      kind: 'error',
      message: incoming.error?.trim() || 'Update failed. Please try again.',
    }
  }

  appUpdateStore.setState((prev) => {
    const nextStatus = preserveItem(prev.status, incoming)
    const nextRestarting =
      incoming.state === 'restarting'
        ? (incoming.latestVersion ?? prev.restartingToVersion ?? incoming.currentVersion)
        : prev.restartingToVersion

    if (
      Object.is(nextStatus, prev.status) &&
      nextRestarting === prev.restartingToVersion &&
      nextFeedback === prev.feedback
    ) {
      return prev
    }

    return {
      ...prev,
      status: nextStatus,
      restartingToVersion: nextRestarting,
      feedback: nextFeedback,
    }
  })

  syncPolling()
}

async function runApply(epoch: number): Promise<void> {
  try {
    const applied = await applyAppUpdate()

    if (epoch !== storeEpoch) {
      return
    }

    if (!isAppUpdateStatus(applied)) {
      setFeedback({ kind: 'error', message: 'Could not start update.' })
      return
    }

    applyIncomingStatus(applied, true)
  } catch (error: unknown) {
    if (epoch !== storeEpoch) {
      return
    }

    if (error instanceof ApiError && error.code === 'not_supported') {
      const currentStatus = appUpdateStore.getState().status
      setFeedback(
        {
          kind: 'manual',
          message: error.message || manualMessage(currentStatus?.latestVersion ?? null),
          releaseUrl: currentStatus?.releaseUrl ?? null,
        },
      )
      return
    }

    setFeedback({ kind: 'error', message: apiErrorMessage(error, 'Could not start update.') })
  }
}

export function dismissAppUpdateFeedback(): void {
  setFeedback(null)
}

export async function triggerUpdateAndRestart(): Promise<void> {
  const current = appUpdateStore.getState()

  if (actionInFlight || current.checking || isBusyState(current.status?.state)) {
    return
  }

  const epoch = storeEpoch
  statusVersion += 1
  actionInFlight = true
  clearTimers(false)

  try {
    if (current.status?.updateAvailable && current.status.canApply) {
      appUpdateStore.setState((prev) => ({
        ...prev,
        feedback: null,
      }))
      await runApply(epoch)
      return
    }

    appUpdateStore.setState((prev) => ({
      ...prev,
      checking: true,
      feedback: null,
    }))

    const refreshed = await getAppUpdateStatus(true)

    if (epoch !== storeEpoch) {
      return
    }

    if (!isAppUpdateStatus(refreshed)) {
      setFeedback({ kind: 'error', message: 'Could not check for updates.' })
      return
    }

    if (refreshed.updateAvailable && refreshed.canApply) {
      applyIncomingStatus(refreshed, false)
      await runApply(epoch)
      return
    }

    applyIncomingStatus(refreshed, refreshed.state === 'error')

    if (refreshed.updateAvailable) {
      setFeedback(
        {
          kind: 'manual',
          message: manualMessage(refreshed.latestVersion),
          releaseUrl: refreshed.releaseUrl,
        },
      )
      return
    }

    if (refreshed.state !== 'error') {
      const label = formatVersion(refreshed.currentVersion)
      setFeedback({ kind: 'upToDate', message: label ? `Up to date (${label})` : 'Up to date' })
      feedbackTimer = window.setTimeout(() => {
        feedbackTimer = null

        if (epoch === storeEpoch) {
          appUpdateStore.setState((prev) =>
            prev.feedback?.kind === 'upToDate' ? { ...prev, feedback: null } : prev,
          )
        }
      }, 3500)
    }
  } catch (error: unknown) {
    if (epoch === storeEpoch) {
      setFeedback({ kind: 'error', message: apiErrorMessage(error, 'Could not check for updates.') })
    }
  } finally {
    if (epoch === storeEpoch) {
      actionInFlight = false
      appUpdateStore.setState((prev) => (prev.checking ? { ...prev, checking: false } : prev))
    }
  }
}

export function syncAppUpdate(realtime: Realtime | null): () => void {
  activeMountCount += 1

  if (!initialFetchStarted) {
    initialFetchStarted = true
    void fetchSilent(false)
  }

  let released = false

  if (realtime) {
    const existing = realtimeSubscriptions.get(realtime)

    if (existing) {
      existing.count += 1
    } else {
      const unsubscribe = realtime.subscribe((batch) => {
        for (let i = batch.length - 1; i >= 0; i--) {
          const event = batch[i]

          if (event?.type === 'AppUpdateChanged' && isAppUpdateStatus(event.payload)) {
            applyIncomingStatus(event.payload, false)
            return
          }
        }
      })
      realtimeSubscriptions.set(realtime, { count: 1, unsubscribe })
    }
  }

  syncPolling()

  return () => {
    if (released) {
      return
    }

    released = true
    activeMountCount = Math.max(0, activeMountCount - 1)

    if (realtime) {
      const entry = realtimeSubscriptions.get(realtime)

      if (entry) {
        entry.count -= 1

        if (entry.count <= 0) {
          entry.unsubscribe()
          realtimeSubscriptions.delete(realtime)
        }
      }
    }

    if (activeMountCount === 0 && pollTimer !== null) {
      window.clearInterval(pollTimer)
      pollTimer = null
    }
  }
}

export function useSyncAppUpdate(realtime: Realtime | null): void {
  useEffect(() => syncAppUpdate(realtime), [realtime])
}

const selectStoreState = (state: AppUpdateStoreState): AppUpdateStoreState => state
const selectRestartingToVersion = (state: AppUpdateStoreState): string | null => state.restartingToVersion

export function useRestartingUpdateVersion(): string | null {
  return useStore(appUpdateStore, selectRestartingToVersion)
}

export function useAppUpdate(realtime: Realtime | null) {
  useSyncAppUpdate(realtime)
  const snapshot = useStore(appUpdateStore, selectStoreState)
  const state: AppUpdateState = isApplyingState(snapshot.status?.state)
    ? snapshot.status!.state
    : snapshot.checking
      ? 'checking'
      : (snapshot.status?.state ?? 'idle')

  return {
    status: snapshot.status,
    state,
    busy: isBusyState(state),
    restartingToVersion: snapshot.restartingToVersion,
    feedback: snapshot.feedback,
    triggerUpdateAndRestart,
    dismissFeedback: dismissAppUpdateFeedback,
  }
}

export function resetAppUpdateStoreForTests(): void {
  storeEpoch += 1
  statusVersion = 0
  clearTimers(true)

  for (const entry of realtimeSubscriptions.values()) {
    entry.unsubscribe()
  }

  realtimeSubscriptions.clear()
  activeMountCount = 0
  initialFetchStarted = false
  actionInFlight = false
  pollInFlight = false
  appUpdateStore.setState(INITIAL_STATE)
}
