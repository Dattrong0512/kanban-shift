import { useCallback, useMemo, useState, type MouseEvent } from 'react'

export const ACTIVITY_TAB_ID = 'activity'

export interface BroadcastGroupState {
  readonly enabled: boolean
  readonly groupIds: ReadonlySet<string>
}

export const INITIAL_BROADCAST_STATE: BroadcastGroupState = {
  enabled: false,
  groupIds: new Set<string>(),
}

export function isBroadcastEligibleTab(tabId: string): boolean {
  return tabId.length > 0 && tabId !== ACTIVITY_TAB_ID
}

/**
 * Toggles a terminal tab in/out of the broadcast group (Ctrl+click / Meta+click).
 * Automatically enables broadcast when 2 or more terminals are grouped and disables it when fewer than 2 remain.
 * The `Activity` tab can never be added to the broadcast group.
 */
export function toggleBroadcastTab(state: BroadcastGroupState, tabId: string): BroadcastGroupState {
  if (!isBroadcastEligibleTab(tabId)) {
    return state
  }

  const nextGroup = new Set(state.groupIds)

  if (nextGroup.has(tabId)) {
    nextGroup.delete(tabId)
  } else {
    nextGroup.add(tabId)
  }

  return {
    enabled: nextGroup.size > 1,
    groupIds: nextGroup,
  }
}

export function toggleBroadcastEnabled(state: BroadcastGroupState): BroadcastGroupState {
  return {
    ...state,
    enabled: !state.enabled,
  }
}

/** Removes closed/removed terminal IDs from the broadcast group without clearing remaining grouped tabs. */
export function pruneBroadcastGroup(state: BroadcastGroupState, openTerminalIds: ReadonlySet<string>): BroadcastGroupState {
  let changed = false
  const nextGroup = new Set<string>()

  for (const id of state.groupIds) {
    if (isBroadcastEligibleTab(id) && openTerminalIds.has(id)) {
      nextGroup.add(id)
    } else {
      changed = true
    }
  }

  if (!changed) {
    return state
  }

  return {
    enabled: state.enabled && nextGroup.size > 1,
    groupIds: nextGroup,
  }
}

/**
 * Computes which terminal IDs should receive typed/pasted input (`xterm.onData`).
 * When broadcast is ON and the active terminal is in the broadcast group, input fans out to every grouped terminal.
 * Otherwise, input goes strictly to the active terminal.
 */
export function resolveBroadcastTargets(
  state: BroadcastGroupState,
  activeTerminalId: string,
  openTerminalIds?: ReadonlySet<string>,
): string[] {
  if (!isBroadcastEligibleTab(activeTerminalId)) {
    return []
  }

  if (state.enabled && state.groupIds.has(activeTerminalId)) {
    const targets: string[] = []

    for (const id of state.groupIds) {
      if (!isBroadcastEligibleTab(id)) {
        continue
      }

      if (openTerminalIds && !openTerminalIds.has(id)) {
        continue
      }

      targets.push(id)
    }

    if (targets.length > 0) {
      return targets
    }
  }

  if (openTerminalIds && !openTerminalIds.has(activeTerminalId)) {
    return []
  }

  return [activeTerminalId]
}

/**
 * Dispatches raw terminal input (`xterm.onData`) to all resolved targets in parallel.
 * Uses `Promise.allSettled` so a failure on one terminal never blocks input to other grouped terminals.
 */
export async function dispatchBroadcastInput(
  state: BroadcastGroupState,
  activeTerminalId: string,
  data: string,
  sendInput: (terminalId: string, data: string) => void | Promise<unknown>,
  openTerminalIds?: ReadonlySet<string>,
): Promise<string[]> {
  const targets = resolveBroadcastTargets(state, activeTerminalId, openTerminalIds)

  if (targets.length === 0) {
    return targets
  }

  await Promise.allSettled(targets.map((terminalId) => Promise.resolve(sendInput(terminalId, data))))
  return targets
}

export interface UseBroadcastGroupResult {
  broadcastEnabled: boolean
  groupedIds: ReadonlySet<string>
  isGrouped: (tabId: string) => boolean
  toggleTab: (tabId: string) => void
  toggleBroadcast: () => void
  handleTabClick: (tabId: string, event: Pick<MouseEvent, 'ctrlKey' | 'metaKey' | 'preventDefault'>, onSelectTab: (tabId: string) => void) => void
  resolveTargets: (activeTerminalId: string) => string[]
  dispatchInput: (activeTerminalId: string, data: string, sendInput: (terminalId: string, data: string) => void | Promise<unknown>) => Promise<string[]>
}

/**
 * React hook managing dock terminal broadcast grouping and input fan-out.
 * Normal tab clicks switch focus without clearing the broadcast group; Ctrl+click / Meta+click toggles membership.
 */
export function useBroadcastGroup(openTerminalIds: readonly string[]): UseBroadcastGroupResult {
  const [rawState, setRawState] = useState<BroadcastGroupState>(INITIAL_BROADCAST_STATE)

  const openSet = useMemo(() => {
    const next = new Set<string>()

    for (const id of openTerminalIds) {
      if (isBroadcastEligibleTab(id)) {
        next.add(id)
      }
    }

    return next
  }, [openTerminalIds])

  const state = useMemo(() => pruneBroadcastGroup(rawState, openSet), [rawState, openSet])

  const toggleTab = useCallback(
    (tabId: string) => {
      setRawState((prev) => {
        const pruned = pruneBroadcastGroup(prev, openSet)

        if (!openSet.has(tabId)) {
          return pruned
        }

        return toggleBroadcastTab(pruned, tabId)
      })
    },
    [openSet],
  )

  const toggleBroadcast = useCallback(() => {
    setRawState((prev) => toggleBroadcastEnabled(pruneBroadcastGroup(prev, openSet)))
  }, [openSet])

  const handleTabClick = useCallback(
    (tabId: string, event: Pick<MouseEvent, 'ctrlKey' | 'metaKey' | 'preventDefault'>, onSelectTab: (tabId: string) => void) => {
      if ((event.ctrlKey || event.metaKey) && isBroadcastEligibleTab(tabId)) {
        event.preventDefault()
        toggleTab(tabId)
        return
      }

      onSelectTab(tabId)
    },
    [toggleTab],
  )

  const isGrouped = useCallback((tabId: string) => state.groupIds.has(tabId), [state.groupIds])

  const resolveTargets = useCallback((activeTerminalId: string) => resolveBroadcastTargets(state, activeTerminalId, openSet), [state, openSet])

  const dispatchInput = useCallback(
    (activeTerminalId: string, data: string, sendInput: (terminalId: string, data: string) => void | Promise<unknown>) =>
      dispatchBroadcastInput(state, activeTerminalId, data, sendInput, openSet),
    [state, openSet],
  )

  return {
    broadcastEnabled: state.enabled,
    groupedIds: state.groupIds,
    isGrouped,
    toggleTab,
    toggleBroadcast,
    handleTabClick,
    resolveTargets,
    dispatchInput,
  }
}
