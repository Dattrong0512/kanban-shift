import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { TicketCard } from '../../lib/jira'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import {
  dismissTerminal,
  handBackTerminal,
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
} from '../../lib/terminals'
import { eventToActivity, mergeActivityEntries, type ActivityEntry } from './activityFeed'
import { ACTIVITY_TAB_ID } from './AgentDock'

const ACTIVITY_EVENTS = new Set([
  'TerminalChanged',
  'WorkflowChanged',
  'WorkflowWaitingChanged',
  'WorkflowDeliveryChanged',
  'SessionChanged',
])

interface ProjectState {
  projectId: string | null
  terminals: TerminalDescriptor[]
  dismissedIds: Set<string>
  activities: ActivityEntry[]
  activeTab: string
}

const EMPTY_STATE: ProjectState = {
  projectId: null,
  terminals: [],
  dismissedIds: new Set<string>(),
  activities: [],
  activeTab: ACTIVITY_TAB_ID,
}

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

  const visibleBefore = terminals.filter((t) => !dismissedIds.has(t.terminalId))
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

export interface ProjectTerminalsState {
  terminals: TerminalDescriptor[]
  activities: ActivityEntry[]
  activeTab: string
  setActiveTab: (tabId: string) => void
  focusRequest: number
  focusTab: (tabId: string) => void
  findTicketTerminal: (ticketId: string) => TerminalDescriptor | undefined
  openNewTerminal: (ticketId: string, body: StartTerminalRequest) => Promise<TerminalDescriptor>
  restartTerminal: (terminal: TerminalDescriptor) => Promise<TerminalDescriptor>
  sendInput: (terminalId: string, data: string) => void
  resize: (terminalId: string, cols: number, rows: number) => void
  handBack: (terminalId: string) => Promise<TerminalDescriptor>
  stop: (terminalId: string) => Promise<TerminalDescriptor>
  dismiss: (terminalId: string) => void
}

/**
 * Manages the project's ConPTY terminal tabs and live Activity feed over REST + SignalR.
 * Uses a project-scoped snapshot so switching projects clears previous data immediately without effects.
 */
export function useProjectTerminals(
  projectId: string | null,
  tickets: readonly TicketCard[],
  realtime: Realtime | null,
): ProjectTerminalsState {
  const [state, setState] = useState<ProjectState>(EMPTY_STATE)
  const [focusRequest, setFocusRequest] = useState<number>(0)
  const latestLoad = useRef(0)

  const current = projectId !== null && state.projectId === projectId ? state : EMPTY_STATE

  const ticketKeyById = useMemo(() => {
    const map = new Map<string, string>()

    for (const ticket of tickets) {
      map.set(ticket.id, ticket.issueKey)
    }

    return map
  }, [tickets])

  const ticketKeyRef = useRef(ticketKeyById)
  useEffect(() => {
    ticketKeyRef.current = ticketKeyById
  }, [ticketKeyById])

  const updateProjectState = useCallback(
    (pid: string, updater: (prev: ProjectState) => ProjectState) => {
      setState((prev) => {
        const base: ProjectState =
          prev.projectId === pid
            ? prev
            : {
                projectId: pid,
                terminals: [],
                dismissedIds: new Set<string>(),
                activities: [],
                activeTab: ACTIVITY_TAB_ID,
              }
        return updater(base)
      })
    },
    [],
  )

  const loadTerminals = useCallback(
    (pid: string) => {
      const request = ++latestLoad.current

      listProjectTerminals(pid, true)
        .then((list) => {
          if (request !== latestLoad.current || !Array.isArray(list)) {
            return
          }

          updateProjectState(pid, (prev) => ({
            ...prev,
            terminals: list
              .map(normalizeTerminalDescriptor)
              .filter((t) => !prev.dismissedIds.has(t.terminalId))
              .sort((a, b) => a.createdAt - b.createdAt),
          }))
        })
        .catch(() => undefined)
    },
    [updateProjectState],
  )

  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    loadTerminals(projectId)
    return undefined
  }, [projectId, loadTerminals])

  useEffect(() => {
    if (!realtime || !projectId) {
      return undefined
    }

    const leave = realtime.subscribeProject(projectId)
    const unsubscribe = realtime.subscribe((batch: EventEnvelope[]) => {
      const nextActivities: ActivityEntry[] = []
      const updatedTerminals: TerminalDescriptor[] = []
      const dismissedFromServer: string[] = []

      for (const envelope of batch) {
        if (envelope.projectId && envelope.projectId !== projectId) {
          continue
        }

        if (ACTIVITY_EVENTS.has(envelope.type)) {
          const entry = eventToActivity(envelope, ticketKeyRef.current)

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

      if (nextActivities.length === 0 && updatedTerminals.length === 0 && dismissedFromServer.length === 0) {
        return
      }

      updateProjectState(projectId, (prev) => {
        const dismissedIds = new Set(prev.dismissedIds)
        let activeTab = prev.activeTab

        for (const id of dismissedFromServer) {
          activeTab = nextActiveTabAfterRemoval(prev.terminals, dismissedIds, id, activeTab)
          dismissedIds.add(id)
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

          nextTerminals = Array.from(map.values()).sort((a, b) => a.createdAt - b.createdAt)
        }

        return {
          ...prev,
          dismissedIds,
          activeTab,
          terminals: nextTerminals,
          activities: nextActivities.length > 0 ? mergeActivityEntries(prev.activities, nextActivities) : prev.activities,
        }
      })
    })

    const offReconnected = realtime.onReconnected(() => {
      loadTerminals(projectId)
    })

    return () => {
      unsubscribe()
      offReconnected()
      leave()
    }
  }, [realtime, projectId, loadTerminals, updateProjectState])

  const visibleTerminals = useMemo(
    () => current.terminals.filter((t) => !current.dismissedIds.has(t.terminalId)),
    [current.terminals, current.dismissedIds],
  )

  const setActiveTab = useCallback(
    (tabId: string) => {
      if (!projectId) {
        return
      }

      updateProjectState(projectId, (prev) => ({ ...prev, activeTab: tabId }))
    },
    [projectId, updateProjectState],
  )

  const focusTab = useCallback(
    (tabId: string) => {
      setActiveTab(tabId)
      setFocusRequest((n) => n + 1)
    },
    [setActiveTab],
  )

  const findTicketTerminal = useCallback(
    (ticketId: string) => {
      const active = visibleTerminals.find((t) => t.ticketId === ticketId && isTerminalActive(t.status))

      if (active) {
        return active
      }

      return visibleTerminals.find((t) => t.ticketId === ticketId)
    },
    [visibleTerminals],
  )

  const upsertTerminal = useCallback(
    (next: TerminalDescriptor) => {
      const normalized = normalizeTerminalDescriptor(next)
      const pid = projectId ?? normalized.projectId

      updateProjectState(pid, (prev) => {
        const dismissedIds = new Set(prev.dismissedIds)
        dismissedIds.delete(normalized.terminalId)

        const idx = prev.terminals.findIndex((t) => t.terminalId === normalized.terminalId)
        const nextTerminals =
          idx === -1
            ? [...prev.terminals, normalized]
            : prev.terminals.map((item, i) => (i === idx ? normalized : item))

        return {
          ...prev,
          dismissedIds,
          terminals: nextTerminals,
        }
      })
    },
    [projectId, updateProjectState],
  )

  const openNewTerminal = useCallback(
    async (ticketId: string, body: StartTerminalRequest) => {
      latestLoad.current += 1
      const created = await startTerminal(ticketId, body)
      upsertTerminal(created)
      focusTab(created.terminalId)
      return created
    },
    [upsertTerminal, focusTab],
  )

  const dismiss = useCallback(
    (terminalId: string) => {
      latestLoad.current += 1

      if (projectId) {
        updateProjectState(projectId, (prev) => {
          const nextTab = nextActiveTabAfterRemoval(prev.terminals, prev.dismissedIds, terminalId, prev.activeTab)
          const dismissedIds = new Set(prev.dismissedIds)
          dismissedIds.add(terminalId)

          return {
            ...prev,
            dismissedIds,
            terminals: prev.terminals.filter((t) => t.terminalId !== terminalId),
            activeTab: nextTab,
          }
        })
      }

      void dismissTerminal(terminalId)
    },
    [projectId, updateProjectState],
  )

  const restartTerminal = useCallback(
    async (terminal: TerminalDescriptor) => {
      latestLoad.current += 1

      // If the current terminal is still active, stop it first (without removing the tab) so the ticket slot opens
      // for the replacement launch while preserving the old tab if starting the replacement fails (B04).
      if (isTerminalActive(terminal.status)) {
        const stopped = await stopTerminal(terminal.terminalId, 'restarted')
        upsertTerminal(stopped)
      }

      const cliSessionId = terminal.cliSessionId?.trim() || undefined
      const created = await startTerminal(terminal.ticketId, {
        provider: terminal.provider,
        profileId: terminal.profileId ?? undefined,
        model: terminal.model ?? undefined,
        effort: terminal.effort ?? undefined,
        permissionMode: terminal.permissionMode,
        role: terminal.role,
        cliSessionId,
        resumeSessionId: !cliSessionId ? (terminal.resumedFromSessionId ?? undefined) : undefined,
      })

      upsertTerminal(created)
      focusTab(created.terminalId)

      // Only dismiss/remove the previous tab AFTER the replacement terminal starts successfully.
      if (projectId) {
        updateProjectState(projectId, (prev) => {
          const dismissedIds = new Set(prev.dismissedIds)
          dismissedIds.add(terminal.terminalId)
          return {
            ...prev,
            dismissedIds,
            terminals: prev.terminals.filter((t) => t.terminalId !== terminal.terminalId),
          }
        })
      }

      await dismissTerminal(terminal.terminalId)
      return created
    },
    [projectId, updateProjectState, upsertTerminal, focusTab],
  )

  const sendInput = useCallback(
    (terminalId: string, data: string) => {
      if (realtime) {
        void realtime.sendTerminalInput(terminalId, data).then((sent) => {
          if (!sent) {
            void sendTerminalInput(terminalId, data).catch(() => undefined)
          }
        })
        return
      }

      void sendTerminalInput(terminalId, data).catch(() => undefined)
    },
    [realtime],
  )

  const resize = useCallback(
    (terminalId: string, cols: number, rows: number) => {
      if (realtime) {
        void realtime.resizeTerminal(terminalId, cols, rows).then((sent) => {
          if (!sent) {
            void resizeTerminal(terminalId, cols, rows).catch(() => undefined)
          }
        })
        return
      }

      void resizeTerminal(terminalId, cols, rows).catch(() => undefined)
    },
    [realtime],
  )

  const handBack = useCallback(
    async (terminalId: string) => {
      latestLoad.current += 1
      const updated = await handBackTerminal(terminalId)
      upsertTerminal(updated)
      return updated
    },
    [upsertTerminal],
  )

  const stop = useCallback(
    async (terminalId: string) => {
      latestLoad.current += 1
      const updated = await stopTerminal(terminalId)
      upsertTerminal(updated)
      return updated
    },
    [upsertTerminal],
  )

  return {
    terminals: visibleTerminals,
    activities: current.activities,
    activeTab: current.activeTab,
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
  }
}
