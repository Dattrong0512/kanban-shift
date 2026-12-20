import { useCallback, useEffect } from 'react'
import { isProviderReady, listProviders, type ProviderKind, type ProviderStatus } from '../providers/providerApi'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { createStore, preserveArrayItems, useStore } from '../../lib/store'

interface DockProvidersState {
  providers: ProviderStatus[]
  loaded: boolean
  /** Incremented whenever a live ProviderChanged event refreshes provider state. */
  providerChangedTick: number
}

const PROVIDER_EVENTS = ['ProviderChanged'] as const
const EMPTY_PROVIDERS: ProviderStatus[] = []

const dockProvidersStore = createStore<DockProvidersState>({
  providers: EMPTY_PROVIDERS,
  loaded: false,
  providerChangedTick: 0,
})

let inFlightRequestId = 0
let activeSubscribers = 0

export function resetDockProvidersStore(): void {
  inFlightRequestId += 1
  dockProvidersStore.setState({
    providers: EMPTY_PROVIDERS,
    loaded: false,
    providerChangedTick: 0,
  })
}

export function refreshDockProviders(fromRealtimeEvent = false): Promise<void> {
  const reqId = ++inFlightRequestId

  return listProviders()
    .then((list) => {
      if (reqId !== inFlightRequestId || !Array.isArray(list)) {
        return
      }

      dockProvidersStore.setState((prev) => {
        const nextProviders = preserveArrayItems(prev.providers, list, (p) => p.kind)
        const nextTick = fromRealtimeEvent ? prev.providerChangedTick + 1 : prev.providerChangedTick

        if (Object.is(nextProviders, prev.providers) && prev.loaded && nextTick === prev.providerChangedTick) {
          return prev
        }

        return {
          providers: nextProviders,
          loaded: true,
          providerChangedTick: nextTick,
        }
      })
    })
    .catch(() => {
      if (reqId !== inFlightRequestId) {
        return
      }

      dockProvidersStore.setState((prev) => {
        if (prev.loaded) {
          return prev
        }

        return {
          ...prev,
          loaded: true,
        }
      })
    })
}

/**
 * Lazily syncs provider metadata (models, efforts, subscription quota windows, and sign-in state)
 * from GET /api/providers while enabled (e.g., when at least one terminal tab is open) and refreshes
 * live on SignalR `ProviderChanged`.
 */
export function useSyncDockProviders(enabled: boolean, realtime: Realtime | null): void {
  useEffect(() => {
    if (!enabled) {
      return undefined
    }

    activeSubscribers += 1

    if (activeSubscribers === 1 || !dockProvidersStore.getState().loaded) {
      void refreshDockProviders(false)
    }

    return () => {
      activeSubscribers = Math.max(0, activeSubscribers - 1)
    }
  }, [enabled])

  const handleProviderEvent = useCallback(() => {
    if (!enabled) {
      return
    }

    void refreshDockProviders(true)
  }, [enabled])

  useRealtimeEvents(enabled ? realtime : null, PROVIDER_EVENTS, null, handleProviderEvent)
}

export function useDockProviderStatus(providerKind: ProviderKind): ProviderStatus | null {
  const select = useCallback(
    (state: DockProvidersState) => state.providers.find((p) => p.kind === providerKind) ?? null,
    [providerKind],
  )
  return useStore(dockProvidersStore, select)
}

export function useDockProviderChangedTick(): number {
  return useStore(dockProvidersStore, (s) => s.providerChangedTick)
}

/**
 * Returns true if the provider is currently reported ready/signed in by live provider metadata
 * (used to flip `Sign in` -> `Resume session` immediately on `ProviderChanged`).
 */
export function isProviderSignedInNow(providerStatus: ProviderStatus | null | undefined): boolean {
  if (!providerStatus) {
    return false
  }

  return isProviderReady(providerStatus)
}
