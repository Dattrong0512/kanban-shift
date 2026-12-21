import { useCallback, useEffect, useMemo, useRef } from 'react'
import type { TicketCard } from '../jira/jiraApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { createProjectStoreRegistry, preserveArrayItems, shallowEqual, useStore } from '../../lib/store'
import {
  dismissTerminal,
  handBackTerminal,
  hideTerminal,
  showTerminal,
  isTerminalActive,
  listProjectTerminals,
  normalizeTerminalDescriptor,
  resizeTerminal,
  sendTerminalInput,
  startTerminal,
  stopTerminal,
  type StartTerminalRequest,
  type TerminalChangedPayload,
  type TerminalDescriptor,
} from './terminalApi'
import { getTicketsSnapshot } from '../tickets/useTickets'
import { eventToActivity, mergeActivityEntries, type ActivityEntry } from './activityFeed'
import { ACTIVITY_TAB_ID, loadPersistedDockState, savePersistedDockState } from './dockPersistence'

const ACTIVITY_EVENTS = new Set([
  'TerminalChanged',
  'WorkflowChanged',
  'WorkflowWaitingChanged',
  'WorkflowDeliveryChanged',
  'SessionChanged',
])

export interface ProjectTerminalsStoreState {
  terminals: TerminalDescriptor[]
  loading: boolean
  dismissedIds: Set<string>
  activities: ActivityEntry[]
  activeTab: string
  focusRequest: number
}

const EMPTY_TERMINALS: TerminalDescriptor[] = []
const EMPTY_ACTIVITIES: ActivityEntry[] = []

function createInitialTerminalsState(): ProjectTerminalsStoreState {
  return {
    terminals: EMPTY_TERMINALS,
    loading: false,
    dismissedIds: new Set<string>(),
    activities: EMPTY_ACTIVITIES,
    activeTab: ACTIVITY_TAB_ID,
    focusRequest: 0,
  }
}

const terminalsRegistry = createProjectStoreRegistry<ProjectTerminalsStoreState>(createInitialTerminalsState)

function isTerminalChangedPayload(payload: unknown): payload is TerminalChangedPayload {
  if (!payload || typeof payload !== 'object') {
    return false
  }

  const candidate = payload as Partial<TerminalChangedPayload>
  return !!candidate.terminal && typeof candidate.terminal.terminalId === 'string'
}

function extractDismissedTerminalId(payload: unknown): string | null {
  if (!payload || typeof payload !== 'object') {
    return null
  }

  const candidate = payload as { terminalId?: unknown; terminal?: { terminalId?: unknown } }

  if (typeof candidate.terminalId === 'string' && candidate.terminalId.length > 0) {
    return candidate.terminalId
  }

  if (candidate.terminal && typeof candidate.terminal.terminalId === 'string' && candidate.terminal.terminalId.length > 0) {
    return candidate.terminal.terminalId
  }

  return null
}

function statusOrder(status: TerminalDescriptor['status']): number {
  switch (status) {
    case 'queued':
      return 0
    case 'starting':
      return 1
    case 'running':
      return 2
    default:
      return 3
  }
}

function shouldKeepExistingOverUpdate(existing: TerminalDescriptor, incoming: TerminalDescriptor): boolean {
  // Never regress a running terminal back to an older pre-start state from an out-of-order event.
  if (existing.status === 'running' && existing.endedAt === null && statusOrder(incoming.status) < statusOrder(existing.status)) {
    return true
  }

  return false
}

function nextActiveTabAfterRemoval(
  terminals: readonly TerminalDescriptor[],
  dismissedIds: ReadonlySet<string>,
  removedId: string,
  currentActiveTab: string,
): string {
  if (currentActiveTab !== removedId) {
    return currentActiveTab
  }

  const visibleBefore = terminals.filter((t) => !dismissedIds.has(t.terminalId) && t.hiddenAt == null)
  const removedIndex = visibleBefore.findIndex((t) => t.terminalId === removedId)
  const remaining = visibleBefore.filter((t) => t.terminalId !== removedId)

  if (remaining.length === 0) {
    return ACTIVITY_TAB_ID
  }

  if (removedIndex >= 0) {
    const next = remaining[Math.min(removedIndex, remaining.length - 1)]

    if (next) {
      return next.terminalId
    }
  }

  return remaining[0]?.terminalId ?? ACTIVITY_TAB_ID
}

function orderTabs(previous: readonly TerminalDescriptor[], next: TerminalDescriptor[]): TerminalDescriptor[] {
  const positions = new Map(previous.map((t, index) => [t.terminalId, index]))
  const rank = (terminal: TerminalDescriptor) => positions.get(terminal.terminalId) ?? previous.length
  return next.sort((a, b) => rank(a) - rank(b) || a.createdAt - b.createdAt)
}

function isAgentTerminal(terminal: TerminalDescriptor): boolean {
  return terminal.kind !== 'shell' && terminal.role !== 'shell'
}

function selectTicketTerminalFromList(
  terminals: readonly TerminalDescriptor[],
  ticketId: string,
): TerminalDescriptor | undefined {
  const agentMatching = terminals.filter(
    (t) => t.ticketId === ticketId && isAgentTerminal(t) && isTerminalActive(t.status),
  )
  const active = agentMatching.find((t) => !t.isReadOnly) ?? agentMatching[0]

  if (active) {
    return active
  }

  return terminals.findLast((t) => t.ticketId === ticketId && t.hiddenAt == null && isAgentTerminal(t))
}

function resolveTicketKeys(projectId: string, fallbackMap?: ReadonlyMap<string, string>): ReadonlyMap<string, string> {
  const storeTickets = getTicketsSnapshot(projectId).tickets

  if (storeTickets.length > 0) {
    const map = new Map<string, string>()

    for (const ticket of storeTickets) {
      map.set(ticket.id, ticket.issueKey)
    }

    return map
  }

  return fallbackMap ?? new Map<string, string>()
}

export function loadProjectTerminals(projectId: string): void {
  const entry = terminalsRegistry.getEntry(projectId)
  const request = ++entry.requestId

  entry.store.setState((prev) => (prev.loading ? prev : { ...prev, loading: true }))

  listProjectTerminals(projectId, true)
    .then((list) => {
      if (request !== entry.requestId) {
        return
      }

      if (!Array.isArray(list)) {
        entry.store.setState((prev) => (prev.loading ? { ...prev, loading: false } : prev))
        return
      }

      entry.store.setState((prev) => {
        const loaded = list
          .map(normalizeTerminalDescriptor)
          .filter((t) => !prev.dismissedIds.has(t.terminalId))
        const sorted = orderTabs(prev.terminals, loaded)
        const nextTerminals = preserveArrayItems(prev.terminals, sorted, (t) => t.terminalId)

        if (Object.is(nextTerminals, prev.terminals) && !prev.loading) {
          return prev
        }

        return {
          ...prev,
          loading: false,
          terminals: nextTerminals,
        }
      })
    })
    .catch(() => {
      if (request !== entry.requestId) {
        return
      }

      entry.store.setState((prev) => (prev.loading ? { ...prev, loading: false } : prev))
    })
}

export function setProjectActiveTab(projectId: string | null, tabId: string): void {
  if (!projectId) {
    return
  }

  savePersistedDockState(projectId, { activeTab: tabId })

  const entry = terminalsRegistry.getEntry(projectId)
  entry.store.setState((prev) => {
    if (prev.activeTab === tabId) {
      return prev
    }

    return {
      ...prev,
      activeTab: tabId,
    }
  })
}

export function focusProjectTab(projectId: string | null, tabId: string, showIfMissing = false): void {
  if (!projectId) {
    return
  }

  const entry = terminalsRegistry.getEntry(projectId)
  const target = entry.store.getState().terminals.find((t) => t.terminalId === tabId)
  if ((!target && showIfMissing) || (target?.hiddenAt != null && isTerminalActive(target.status))) {
    void showTerminal(tabId).then((shown) => {
      entry.requestId += 1
      upsertProjectTerminal(projectId, shown)
      focusProjectTab(projectId, shown.terminalId)
    }).catch(() => loadProjectTerminals(projectId))
    return
  }

  savePersistedDockState(projectId, { activeTab: tabId })
  entry.store.setState((prev) => ({
    ...prev,
    activeTab: tabId,
    focusRequest: prev.focusRequest + 1,
  }))
}

export function findProjectTicketTerminal(projectId: string | null, ticketId: string): TerminalDescriptor | undefined {
  if (!projectId) {
    return undefined
  }

  return selectTicketTerminalFromList(terminalsRegistry.getState(projectId).terminals, ticketId)
}

function upsertProjectTerminal(projectId: string | null, next: TerminalDescriptor): void {
  const normalized = normalizeTerminalDescriptor(next)
  const pid = projectId ?? normalized.projectId
  const entry = terminalsRegistry.getEntry(pid)

  entry.store.setState((prev) => {
    const dismissedIds = new Set(prev.dismissedIds)
    dismissedIds.delete(normalized.terminalId)

    const idx = prev.terminals.findIndex((t) => t.terminalId === normalized.terminalId)
    const rawNext =
      idx === -1
        ? [...prev.terminals, normalized]
        : prev.terminals.map((item, i) => (i === idx ? normalized : item))
    const nextTerminals = preserveArrayItems(prev.terminals, rawNext, (t) => t.terminalId)

    return {
      ...prev,
      dismissedIds,
      terminals: nextTerminals,
    }
  })
}

async function acceptLaunch(projectId: string, created: TerminalDescriptor, replaceId?: string): Promise<void> {
  const entry = terminalsRegistry.getEntry(projectId)
  entry.requestId += 1
  upsertProjectTerminal(projectId, created)
  focusProjectTab(projectId, created.terminalId)
  if (!replaceId || replaceId === created.terminalId) {
    return
  }

  // The realtime start event may have already appended this tab before the POST returned.
  entry.store.setState((prev) => {
    const replacement = prev.terminals.find((t) => t.terminalId === created.terminalId)
    if (!replacement || !prev.terminals.some((t) => t.terminalId === replaceId)) {
      return prev
    }
    const terminals = prev.terminals
      .filter((t) => t.terminalId !== created.terminalId)
      .map((t) => t.terminalId === replaceId ? replacement : t)
    return { ...prev, terminals, dismissedIds: new Set(prev.dismissedIds).add(replaceId) }
  })
  await dismissTerminal(replaceId)
}

export async function openWorkspaceShellTerminal(
  projectId: string | null,
  ticketId: string,
  size?: { cols?: number; rows?: number },
): Promise<TerminalDescriptor> {
  if (projectId) {
    terminalsRegistry.getEntry(projectId).requestId += 1
  }

  const created = await startTerminal(ticketId, {
    kind: 'shell',
    ...(size?.cols ? { cols: size.cols } : {}),
    ...(size?.rows ? { rows: size.rows } : {}),
  })
  const pid = projectId ?? created.projectId
  upsertProjectTerminal(pid, created)
  focusProjectTab(pid, created.terminalId)
  return created
}

export async function openNewProjectTerminal(
  projectId: string | null,
  ticketId: string,
  body: StartTerminalRequest,
): Promise<TerminalDescriptor> {
  if (projectId) {
    terminalsRegistry.getEntry(projectId).requestId += 1
  }

  const created = await startTerminal(ticketId, body)
  const pid = projectId ?? created.projectId
  const previous = body.cliSessionId && terminalsRegistry.getState(pid).terminals.find((t) =>
    !isTerminalActive(t.status) && t.ticketId === ticketId && t.provider === created.provider &&
    t.cliSessionId === body.cliSessionId && t.terminalId !== created.terminalId)
  await acceptLaunch(pid, created, body.replaceTerminalId ?? (previous ? previous.terminalId : undefined))
  return created
}

export function dismissProjectTerminal(projectId: string | null, terminalId: string): void {
  if (projectId) {
    const entry = terminalsRegistry.getEntry(projectId)
    entry.requestId += 1
    let persistedTab: string | null = null
    entry.store.setState((prev) => {
      const nextTab = nextActiveTabAfterRemoval(prev.terminals, prev.dismissedIds, terminalId, prev.activeTab)
      const dismissedIds = new Set(prev.dismissedIds)
      dismissedIds.add(terminalId)

      if (nextTab !== prev.activeTab) {
        persistedTab = nextTab
      }

      return {
        ...prev,
        dismissedIds,
        terminals: prev.terminals.filter((t) => t.terminalId !== terminalId),
        activeTab: nextTab,
      }
    })

    if (persistedTab !== null) {
      savePersistedDockState(projectId, { activeTab: persistedTab })
    }
  }

  void dismissTerminal(terminalId)
}

export function hideProjectTerminal(projectId: string | null, terminalId: string): void {
  if (projectId) {
    const entry = terminalsRegistry.getEntry(projectId)
    entry.requestId += 1
  }

  void hideTerminal(terminalId)
    .then((hidden) => upsertProjectTerminal(projectId, hidden))
    .catch(() => {
      if (projectId) {
        loadProjectTerminals(projectId)
      }
    })
}

export interface RestartTerminalOverrides {
  model?: string
  effort?: string
}

export async function restartProjectTerminal(
  projectId: string | null,
  terminal: TerminalDescriptor,
  overrides?: RestartTerminalOverrides,
): Promise<TerminalDescriptor> {
  if (projectId) {
    terminalsRegistry.getEntry(projectId).requestId += 1
  }

  const cliSessionId = terminal.cliSessionId?.trim() || undefined
  const replaceTerminalId = isTerminalActive(terminal.status) ? terminal.terminalId : undefined
  const model = overrides?.model !== undefined ? (overrides.model.trim() || undefined) : (terminal.model ?? undefined)
  const effort = overrides?.effort !== undefined ? (overrides.effort.trim() || undefined) : (terminal.effort ?? undefined)

  const created = await startTerminal(terminal.ticketId, {
    provider: terminal.provider,
    profileId: terminal.profileId ?? undefined,
    model,
    effort,
    permissionMode: terminal.permissionMode,
    role: terminal.role,
    cliSessionId,
    resumeSessionId: !cliSessionId ? (terminal.resumedFromSessionId ?? undefined) : undefined,
    replaceTerminalId,
  })
  const pid = projectId ?? created.projectId
  await acceptLaunch(pid, created, terminal.terminalId)
  return created
}

/**
 * Starts a brand-new conversation terminal (without cliSessionId), atomically replacing an active terminal
 * when requested and removing the previous tab only after the new session starts.
 */
export async function startFreshProjectTerminal(
  projectId: string | null,
  terminal: TerminalDescriptor,
): Promise<TerminalDescriptor> {
  if (projectId) {
    terminalsRegistry.getEntry(projectId).requestId += 1
  }

  const replaceTerminalId = isTerminalActive(terminal.status) ? terminal.terminalId : undefined
  const created = await startTerminal(terminal.ticketId, {
    provider: terminal.provider,
    profileId: terminal.profileId ?? undefined,
    model: terminal.model ?? undefined,
    effort: terminal.effort ?? undefined,
    permissionMode: terminal.permissionMode,
    role: terminal.role,
    replaceTerminalId,
  })
  const pid = projectId ?? created.projectId
  await acceptLaunch(pid, created, replaceTerminalId)
  return created
}

export function sendProjectTerminalInput(realtime: Realtime | null, terminalId: string, data: string): void {
  if (realtime) {
    void realtime.sendTerminalInput(terminalId, data).then((sent) => {
      if (!sent) {
        void sendTerminalInput(terminalId, data).catch(() => undefined)
      }
    })
    return
  }

  void sendTerminalInput(terminalId, data).catch(() => undefined)
}

export function resizeProjectTerminal(
  realtime: Realtime | null,
  terminalId: string,
  cols: number,
  rows: number,
): void {
  if (realtime) {
    void realtime.resizeTerminal(terminalId, cols, rows).then((sent) => {
      if (!sent) {
        void resizeTerminal(terminalId, cols, rows).catch(() => undefined)
      }
    })
    return
  }

  void resizeTerminal(terminalId, cols, rows).catch(() => undefined)
}

export async function handBackProjectTerminal(
  projectId: string | null,
  terminalId: string,
): Promise<TerminalDescriptor> {
  if (projectId) {
    terminalsRegistry.getEntry(projectId).requestId += 1
  }

  const updated = await handBackTerminal(terminalId)
  upsertProjectTerminal(projectId, updated)
  return updated
}

export async function stopProjectTerminal(
  projectId: string | null,
  terminalId: string,
): Promise<TerminalDescriptor> {
  if (projectId) {
    terminalsRegistry.getEntry(projectId).requestId += 1
  }

  const updated = await stopTerminal(terminalId)
  upsertProjectTerminal(projectId, updated)
  return updated
}

/** Keeps the project-scoped terminals store synced with REST + SignalR without re-rendering the caller. */
export function useSyncProjectTerminals(
  projectId: string | null,
  realtime: Realtime | null,
  fallbackTickets?: readonly TicketCard[],
): void {
  const fallbackKeyMapRef = useRef<ReadonlyMap<string, string>>(new Map())

  useEffect(() => {
    if (!fallbackTickets || fallbackTickets.length === 0) {
      fallbackKeyMapRef.current = new Map()
      return
    }

    const map = new Map<string, string>()

    for (const ticket of fallbackTickets) {
      map.set(ticket.id, ticket.issueKey)
    }

    fallbackKeyMapRef.current = map
  }, [fallbackTickets])

  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    const { isFirst, release } = terminalsRegistry.acquire(projectId)

    if (isFirst) {
      const persisted = loadPersistedDockState(projectId)

      if (persisted.activeTab) {
        const entry = terminalsRegistry.getEntry(projectId)
        entry.store.setState((prev) => ({
          ...prev,
          activeTab: persisted.activeTab!,
        }))
      }

      loadProjectTerminals(projectId)
    }

    return release
  }, [projectId])

  useEffect(() => {
    if (!realtime || !projectId) {
      return undefined
    }

    const leave = realtime.subscribeProject(projectId)
    const unsubscribe = realtime.subscribe((batch: EventEnvelope[]) => {
      const nextActivities: ActivityEntry[] = []
      const updatedTerminals: TerminalDescriptor[] = []
      const dismissedFromServer: string[] = []
      let providerChanged = false
      let ticketKeys: ReadonlyMap<string, string> | null = null

      for (const envelope of batch) {
        if (envelope.type === 'ProviderChanged') {
          providerChanged = true
          continue
        }

        if (envelope.projectId && envelope.projectId !== projectId) {
          continue
        }

        if (ACTIVITY_EVENTS.has(envelope.type)) {
          if (!ticketKeys) {
            ticketKeys = resolveTicketKeys(projectId, fallbackKeyMapRef.current)
          }

          const entry = eventToActivity(envelope, ticketKeys)

          if (entry) {
            nextActivities.push(entry)
          }
        }

        if (envelope.type === 'TerminalDismissed') {
          const dismissedId = extractDismissedTerminalId(envelope.payload)

          if (dismissedId) {
            dismissedFromServer.push(dismissedId)
          }
        } else if (envelope.type === 'TerminalChanged' && isTerminalChangedPayload(envelope.payload)) {
          const normalized = normalizeTerminalDescriptor(envelope.payload.terminal)

          if (envelope.payload.action === 'dismissed') {
            dismissedFromServer.push(normalized.terminalId)
          } else {
            updatedTerminals.push(normalized)
          }
        }
      }

      if (providerChanged) {
        loadProjectTerminals(projectId)
      }

      if (nextActivities.length === 0 && updatedTerminals.length === 0 && dismissedFromServer.length === 0) {
        return
      }

      const storeEntry = terminalsRegistry.getEntry(projectId)
      let persistedTab: string | null = null
      storeEntry.store.setState((prev) => {
        const dismissedIds = new Set(prev.dismissedIds)
        let activeTab = prev.activeTab

        for (const id of dismissedFromServer) {
          activeTab = nextActiveTabAfterRemoval(prev.terminals, dismissedIds, id, activeTab)
          dismissedIds.add(id)
        }

        if (activeTab !== prev.activeTab) {
          persistedTab = activeTab
        }

        let nextTerminals = prev.terminals

        if (updatedTerminals.length > 0 || dismissedFromServer.length > 0) {
          const map = new Map<string, TerminalDescriptor>()

          for (const item of prev.terminals) {
            if (!dismissedIds.has(item.terminalId)) {
              map.set(item.terminalId, item)
            }
          }

          for (const item of updatedTerminals) {
            if (!dismissedIds.has(item.terminalId)) {
              const existing = map.get(item.terminalId)

              if (existing && shouldKeepExistingOverUpdate(existing, item)) {
                continue
              }

              map.set(item.terminalId, item)
            }
          }

          const sorted = orderTabs(prev.terminals, Array.from(map.values()))
          nextTerminals = preserveArrayItems(prev.terminals, sorted, (t) => t.terminalId)
        }

        return {
          ...prev,
          dismissedIds,
          activeTab,
          terminals: nextTerminals,
          activities: nextActivities.length > 0 ? mergeActivityEntries(prev.activities, nextActivities) : prev.activities,
        }
      })

      if (persistedTab !== null) {
        savePersistedDockState(projectId, { activeTab: persistedTab })
      }
    })

    const offReconnected = realtime.onReconnected(() => {
      loadProjectTerminals(projectId)
    })

    return () => {
      unsubscribe()
      offReconnected()
      leave()
    }
  }, [realtime, projectId])
}

export function useVisibleTerminals(projectId: string | null): TerminalDescriptor[] {
  const store = terminalsRegistry.getStore(projectId)
  return useStore(store, (s) => s.terminals)
}

export function useProjectTerminalsLoading(projectId: string | null): boolean {
  const store = terminalsRegistry.getStore(projectId)
  return useStore(store, (s) => s.loading)
}

export function useProjectActivities(projectId: string | null): ActivityEntry[] {
  const store = terminalsRegistry.getStore(projectId)
  return useStore(store, (s) => s.activities)
}

export function useActiveTerminalTab(projectId: string | null): string {
  const store = terminalsRegistry.getStore(projectId)
  return useStore(store, (s) => s.activeTab)
}

export function useTerminalFocusRequest(projectId: string | null): number {
  const store = terminalsRegistry.getStore(projectId)
  return useStore(store, (s) => s.focusRequest)
}

export function useTicketTerminal(projectId: string | null, ticketId: string | null): TerminalDescriptor | null {
  const store = terminalsRegistry.getStore(projectId)
  const select = useCallback(
    (s: ProjectTerminalsStoreState) => (ticketId ? (selectTicketTerminalFromList(s.terminals, ticketId) ?? null) : null),
    [ticketId],
  )
  return useStore(store, select)
}

/** Strictly scoped per-ticket terminal selector: NEVER returns terminals belonging to another ticket. */
export function useTicketTerminals(projectId: string | null, ticketId: string | null): TerminalDescriptor[] {
  const store = terminalsRegistry.getStore(projectId)
  const select = useCallback(
    (s: ProjectTerminalsStoreState) => {
      if (!ticketId) {
        return EMPTY_TERMINALS
      }

      return s.terminals.filter((t) => t.ticketId === ticketId && t.hiddenAt == null)
    },
    [ticketId],
  )
  return useStore(store, select, shallowEqual)
}

export interface ProjectTerminalsState {
  terminals: TerminalDescriptor[]
  activities: ActivityEntry[]
  activeTab: string
  setActiveTab: (tabId: string) => void
  focusRequest: number
  focusTab: (tabId: string) => void
  findTicketTerminal: (ticketId: string) => TerminalDescriptor | undefined
  openNewTerminal: (ticketId: string, body: StartTerminalRequest) => Promise<TerminalDescriptor>
  restartTerminal: (terminal: TerminalDescriptor, overrides?: RestartTerminalOverrides) => Promise<TerminalDescriptor>
  sendInput: (terminalId: string, data: string) => void
  resize: (terminalId: string, cols: number, rows: number) => void
  handBack: (terminalId: string) => Promise<TerminalDescriptor>
  stop: (terminalId: string) => Promise<TerminalDescriptor>
  dismiss: (terminalId: string) => void
}

/**
 * Manages the project's ConPTY terminal tabs and live Activity feed over REST + SignalR.
 * Backed by a project-scoped external store with referentially stable action callbacks.
 */
export function useProjectTerminals(
  projectId: string | null,
  tickets: readonly TicketCard[],
  realtime: Realtime | null,
): ProjectTerminalsState {
  useSyncProjectTerminals(projectId, realtime, tickets)

  const terminals = useVisibleTerminals(projectId)
  const activities = useProjectActivities(projectId)
  const activeTab = useActiveTerminalTab(projectId)
  const focusRequest = useTerminalFocusRequest(projectId)

  const setActiveTab = useCallback(
    (tabId: string) => {
      setProjectActiveTab(projectId, tabId)
    },
    [projectId],
  )

  const focusTab = useCallback(
    (tabId: string) => {
      focusProjectTab(projectId, tabId)
    },
    [projectId],
  )

  const findTicketTerminal = useCallback(
    (ticketId: string) => findProjectTicketTerminal(projectId, ticketId),
    [projectId],
  )

  const openNewTerminal = useCallback(
    (ticketId: string, body: StartTerminalRequest) => openNewProjectTerminal(projectId, ticketId, body),
    [projectId],
  )

  const dismiss = useCallback(
    (terminalId: string) => {
      dismissProjectTerminal(projectId, terminalId)
    },
    [projectId],
  )

  const restartTerminal = useCallback(
    (terminal: TerminalDescriptor, overrides?: RestartTerminalOverrides) =>
      restartProjectTerminal(projectId, terminal, overrides),
    [projectId],
  )

  const sendInput = useCallback(
    (terminalId: string, data: string) => {
      sendProjectTerminalInput(realtime, terminalId, data)
    },
    [realtime],
  )

  const resize = useCallback(
    (terminalId: string, cols: number, rows: number) => {
      resizeProjectTerminal(realtime, terminalId, cols, rows)
    },
    [realtime],
  )

  const handBack = useCallback(
    (terminalId: string) => handBackProjectTerminal(projectId, terminalId),
    [projectId],
  )

  const stop = useCallback(
    (terminalId: string) => stopProjectTerminal(projectId, terminalId),
    [projectId],
  )

  return useMemo(
    () => ({
      terminals,
      activities,
      activeTab,
      setActiveTab,
      focusRequest,
      focusTab,
      findTicketTerminal,
      openNewTerminal,
      restartTerminal,
      sendInput,
      resize,
      handBack,
      stop,
      dismiss,
    }),
    [
      terminals,
      activities,
      activeTab,
      setActiveTab,
      focusRequest,
      focusTab,
      findTicketTerminal,
      openNewTerminal,
      restartTerminal,
      sendInput,
      resize,
      handBack,
      stop,
      dismiss,
    ],
  )
}
