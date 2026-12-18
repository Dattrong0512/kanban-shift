import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import type { TicketCard } from '../../lib/jira'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import {
  handBackTerminal,
  isTerminalActive,
  listProjectTerminals,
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

export interface ProjectTerminalsState {
  terminals: TerminalDescriptor[]
  activities: ActivityEntry[]
  activeTab: string
  setActiveTab: (tabId: string) => void
  focusRequest: number
  focusTab: (tabId: string) => void
  findTicketTerminal: (ticketId: string) => TerminalDescriptor | undefined
  openNewTerminal: (ticketId: string, body: StartTerminalRequest) => Promise<TerminalDescriptor>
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
            terminals: [...list].sort((a, b) => a.createdAt - b.createdAt),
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

        if (envelope.type === 'TerminalChanged' && isTerminalChangedPayload(envelope.payload)) {
          updatedTerminals.push(envelope.payload.terminal)
        }
      }

      if (nextActivities.length === 0 && updatedTerminals.length === 0) {
        return
      }

      updateProjectState(projectId, (prev) => {
        let nextTerminals = prev.terminals

        if (updatedTerminals.length > 0) {
          const map = new Map<string, TerminalDescriptor>()

          for (const item of prev.terminals) {
            map.set(item.terminalId, item)
          }

          for (const item of updatedTerminals) {
            map.set(item.terminalId, item)
          }

          nextTerminals = Array.from(map.values()).sort((a, b) => a.createdAt - b.createdAt)
        }

        return {
          ...prev,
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
    () => current.terminals.filter((t) => isTerminalActive(t.status) || !current.dismissedIds.has(t.terminalId)),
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
      const pid = projectId ?? next.projectId

      updateProjectState(pid, (prev) => {
        const dismissedIds = new Set(prev.dismissedIds)
        dismissedIds.delete(next.terminalId)

        const idx = prev.terminals.findIndex((t) => t.terminalId === next.terminalId)
        const nextTerminals =
          idx === -1
            ? [...prev.terminals, next]
            : prev.terminals.map((item, i) => (i === idx ? next : item))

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
      const created = await startTerminal(ticketId, body)
      upsertTerminal(created)
      focusTab(created.terminalId)
      return created
    },
    [upsertTerminal, focusTab],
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
      const updated = await handBackTerminal(terminalId)
      upsertTerminal(updated)
      return updated
    },
    [upsertTerminal],
  )

  const stop = useCallback(
    async (terminalId: string) => {
      const updated = await stopTerminal(terminalId)
      upsertTerminal(updated)
      return updated
    },
    [upsertTerminal],
  )

  const dismiss = useCallback(
    (terminalId: string) => {
      if (!projectId) {
        return
      }

      updateProjectState(projectId, (prev) => {
        const dismissedIds = new Set(prev.dismissedIds)
        dismissedIds.add(terminalId)
        return {
          ...prev,
          dismissedIds,
          activeTab: prev.activeTab === terminalId ? ACTIVITY_TAB_ID : prev.activeTab,
        }
      })
    },
    [projectId, updateProjectState],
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
    sendInput,
    resize,
    handBack,
    stop,
    dismiss,
  }
}
