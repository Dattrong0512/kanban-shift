import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { createContext, useContext, useEffect, useState } from 'react'
import type { TerminalOutputChunk } from '../features/agents/terminalApi'

export const RealtimeContext = createContext<Realtime | null>(null)

export function useRealtime(): Realtime | null {
  return useContext(RealtimeContext)
}

/** Event envelope as serialized by the backend (camelCase, nulls omitted). */
export interface EventEnvelope<T = unknown> {
  id: string
  type: string
  at: number
  payload: T
  projectId?: string
  ticketId?: string
  sessionId?: string
  workflowRunId?: string
  seq?: number
}

export interface SystemStatus {
  version: string
  startedAt: number
  workingSetMb: number
  activeAgents: number
  queueLength: number
}

export type ConnectionStatus = 'connecting' | 'connected' | 'reconnecting' | 'disconnected' | 'unauthorized'

type Listener = (events: EventEnvelope[]) => void
type TerminalOutputListener = (chunk: TerminalOutputChunk) => void

/** One SignalR connection per tab; events arrive batched (50 ms, P-4). */
export class Realtime {
  private readonly connection: HubConnection
  private readonly listeners = new Set<Listener>()
  private readonly terminalListeners = new Map<string, Set<TerminalOutputListener>>()
  private readonly statusListeners = new Set<(s: ConnectionStatus) => void>()
  private readonly reconnectedListeners = new Set<() => void>()
  status: ConnectionStatus = 'disconnected'
  lastSystemStatus: SystemStatus | null = null
  private reconnectPending = false

  constructor(url = '/hubs/app', connection?: HubConnection) {
    this.connection =
      connection ??
      new HubConnectionBuilder()
        .withUrl(url, { withCredentials: true })
        .withAutomaticReconnect([0, 1000, 2000, 5000, 10000, 30000])
        .configureLogging(LogLevel.Warning)
        .build()
    this.connection.on('events', (batch: EventEnvelope[]) => {
      for (let i = batch.length - 1; i >= 0; i--) {
        const event = batch[i]

        if (event?.type === 'SystemStatus') {
          this.lastSystemStatus = event.payload as SystemStatus
          break
        }
      }

      this.listeners.forEach((l) => {
        l(batch)
      })
    })
    this.connection.on('terminalOutput', (chunk: TerminalOutputChunk) => {
      const listeners = this.terminalListeners.get(chunk.terminalId)

      if (!listeners) {
        return
      }

      listeners.forEach((listener) => {
        listener(chunk)
      })
    })
    this.connection.onreconnecting(() => {
      this.reconnectPending = true
      this.setStatus('reconnecting')
    })
    this.connection.onreconnected(() => {
      this.reconnectPending = false
      this.setStatus('connected')
      void this.resubscribeAndNotify()
    })
    // Automatic reconnect gave up (e.g. server restarted): keep retrying until stopped or unauthorized.
    this.connection.onclose(() => {
      this.reconnectPending = true
      this.setStatus('disconnected')
      this.scheduleRetry()
    })
  }

  private stopped = false
  private readonly projects = new Map<string, number>()
  private readonly tickets = new Map<string, number>()
  private readonly terminals = new Map<string, number>()
  private retry: ReturnType<typeof setTimeout> | undefined

  private scheduleRetry() {
    if (this.stopped || this.retry) {
      return
    }

    this.retry = setTimeout(() => {
      this.retry = undefined
      void this.start()
    }, 3000)
  }

  async start() {
    this.stopped = false

    if (this.connection.state !== HubConnectionState.Disconnected) {
      return
    }

    const reconnected = this.reconnectPending
    this.setStatus('connecting')

    try {
      await this.connection.start()
      this.reconnectPending = false
      this.setStatus('connected')
      await this.resubscribe()

      if (reconnected && !this.stopped && this.isConnected()) {
        this.notifyReconnected()
      }
    } catch (err) {
      // Sessions are in-memory (D12): after a server restart the cookie is no longer valid.
      if (String(err).includes("Status code '401'")) {
        this.stopped = true
        this.setStatus('unauthorized')
        return
      }

      this.reconnectPending = true
      this.setStatus('disconnected')
      this.scheduleRetry()
    }
  }

  stop() {
    this.stopped = true
    clearTimeout(this.retry)
    this.retry = undefined
    return this.connection.stop()
  }

  /** Join the project's realtime group (GitChanged, project events). Reference-counted; survives reconnects. */
  subscribeProject(projectId: string) {
    const count = this.projects.get(projectId) ?? 0
    this.projects.set(projectId, count + 1)

    if (count === 0 && this.connection.state === HubConnectionState.Connected) {
      void this.connection.invoke('SubscribeProject', projectId).catch(() => undefined)
    }

    return () => {
      const left = (this.projects.get(projectId) ?? 1) - 1

      if (left > 0) {
        this.projects.set(projectId, left)
        return
      }

      this.projects.delete(projectId)

      if (this.connection.state === HubConnectionState.Connected) {
        void this.connection.invoke('UnsubscribeProject', projectId).catch(() => undefined)
      }
    }
  }

  /** Join the ticket's group (chat stream: SessionEvent). Reference-counted; survives reconnects. */
  subscribeTicket(ticketId: string) {
    const count = this.tickets.get(ticketId) ?? 0
    this.tickets.set(ticketId, count + 1)

    if (count === 0 && this.connection.state === HubConnectionState.Connected) {
      void this.connection.invoke('SubscribeTicket', ticketId).catch(() => undefined)
    }

    return () => {
      const left = (this.tickets.get(ticketId) ?? 1) - 1

      if (left > 0) {
        this.tickets.set(ticketId, left)
        return
      }

      this.tickets.delete(ticketId)

      if (this.connection.state === HubConnectionState.Connected) {
        void this.connection.invoke('UnsubscribeTicket', ticketId).catch(() => undefined)
      }
    }
  }

  /** Join a terminal's raw output group (`terminal:{id}`). Reference-counted; survives reconnects. */
  subscribeTerminal(terminalId: string, listener: TerminalOutputListener) {
    let set = this.terminalListeners.get(terminalId)

    if (!set) {
      set = new Set<TerminalOutputListener>()
      this.terminalListeners.set(terminalId, set)
    }

    set.add(listener)
    const count = this.terminals.get(terminalId) ?? 0
    this.terminals.set(terminalId, count + 1)

    if (count === 0 && this.connection.state === HubConnectionState.Connected) {
      void this.connection.invoke('SubscribeTerminal', terminalId).catch(() => undefined)
    }

    return () => {
      const activeSet = this.terminalListeners.get(terminalId)

      if (activeSet) {
        activeSet.delete(listener)

        if (activeSet.size === 0) {
          this.terminalListeners.delete(terminalId)
        }
      }

      const left = (this.terminals.get(terminalId) ?? 1) - 1

      if (left > 0) {
        this.terminals.set(terminalId, left)
        return
      }

      this.terminals.delete(terminalId)

      if (this.connection.state === HubConnectionState.Connected) {
        void this.connection.invoke('UnsubscribeTerminal', terminalId).catch(() => undefined)
      }
    }
  }

  /** Returns true when the underlying SignalR HubConnection is currently connected. */
  isHubConnected(): boolean {
    return this.connection.state === HubConnectionState.Connected
  }

  /**
   * Sends raw keystrokes over the active SignalR connection using fire-and-forget `connection.send`.
   * Returns `false` ONLY when SignalR is currently disconnected so callers may fall back to REST.
   * Never signals REST fallback after a connected send error to avoid duplicate keystrokes.
   */
  async sendTerminalInput(terminalId: string, data: string): Promise<boolean> {
    if (this.connection.state !== HubConnectionState.Connected) {
      return false
    }

    try {
      await this.connection.send('SendTerminalInput', terminalId, data)
      return true
    } catch {
      return true
    }
  }

  /** Notify the backend ConPTY of a terminal size change over SignalR when connected. */
  async resizeTerminal(terminalId: string, cols: number, rows: number): Promise<boolean> {
    if (this.connection.state !== HubConnectionState.Connected) {
      return false
    }

    try {
      await this.connection.invoke('ResizeTerminal', terminalId, cols, rows)
      return true
    } catch {
      return false
    }
  }

  private async resubscribe() {
    for (const id of this.projects.keys()) {
      await this.connection.invoke('SubscribeProject', id).catch(() => undefined)
    }

    for (const id of this.tickets.keys()) {
      await this.connection.invoke('SubscribeTicket', id).catch(() => undefined)
    }

    for (const id of this.terminals.keys()) {
      await this.connection.invoke('SubscribeTerminal', id).catch(() => undefined)
    }
  }

  private isConnected(): boolean {
    return this.connection.state === HubConnectionState.Connected
  }

  private async resubscribeAndNotify() {
    await this.resubscribe()

    if (!this.stopped && this.isConnected()) {
      this.notifyReconnected()
    }
  }

  private notifyReconnected() {
    this.reconnectedListeners.forEach((l) => {
      l()
    })
  }

  subscribe(listener: Listener) {
    this.listeners.add(listener)
    return () => {
      this.listeners.delete(listener)
    }
  }

  onStatus(listener: (s: ConnectionStatus) => void) {
    this.statusListeners.add(listener)
    return () => {
      this.statusListeners.delete(listener)
    }
  }

  /** Fires after a reconnect (automatic or retry) finishes rejoining all active SignalR groups. */
  onReconnected(listener: () => void) {
    this.reconnectedListeners.add(listener)
    return () => {
      this.reconnectedListeners.delete(listener)
    }
  }

  private setStatus(s: ConnectionStatus) {
    this.status = s
    this.statusListeners.forEach((l) => {
      l(s)
    })
  }
}

export function useConnectionStatus(rt: Realtime | null): ConnectionStatus {
  const [status, setStatus] = useState<ConnectionStatus>(rt?.status ?? 'disconnected')
  useEffect(() => (rt ? rt.onStatus(setStatus) : undefined), [rt])
  return status
}

export function useSystemStatus(rt: Realtime | null): SystemStatus | null {
  const [status, setStatus] = useState<SystemStatus | null>(() => rt?.lastSystemStatus ?? null)
  useEffect(() => {
    if (!rt) {
      return undefined
    }

    return rt.subscribe((batch) => {
      for (let i = batch.length - 1; i >= 0; i--) {
        const e = batch[i]

        if (e?.type === 'SystemStatus') {
          setStatus(e.payload as SystemStatus)
          return
        }
      }
    })
  }, [rt])
  return status
}

/**
 * Calls `onChange` (debounced/throttled by the server) whenever the matching project or ticket workspace changes on disk.
 * Filters on `payload.workspaceId` when present (`workspaceId` defaults to `projectId` for the main repository checkout).
 */
export function useGitChanged(
  rt: Realtime | null,
  projectId: string | null,
  onChange: (paths: readonly string[] | null) => void,
  workspaceId?: string,
) {
  useEffect(() => {
    if (!rt || !projectId) {
      return undefined
    }

    const expectedWorkspaceId = workspaceId ?? projectId
    const leave = rt.subscribeProject(projectId)
    const unsubscribe = rt.subscribe((batch) => {
      const paths = new Set<string>()
      for (const event of batch) {
        if (event.type !== 'GitChanged' || event.projectId !== projectId) {
          continue
        }

        const payload = event.payload as { workspaceId?: string; paths?: readonly string[] | null } | undefined
        if (payload?.workspaceId && payload.workspaceId !== expectedWorkspaceId) {
          continue
        }

        if (!payload?.paths) {
          onChange(null)
          return
        }

        for (const path of payload.paths) {
          paths.add(path)
        }
      }

      if (paths.size > 0) {
        onChange([...paths])
      }
    })
    const offReconnected = rt.onReconnected?.(() => {
      onChange(null)
    })

    return () => {
      unsubscribe()
      offReconnected?.()
      leave()
    }
  }, [rt, projectId, workspaceId, onChange])
}

/**
 * Calls `onEvent` when a batch contains one of `types`. With a project id, joins that project's group and only
 * reacts to its events; without one, listens to global events (e.g. JiraConnectionChanged).
 * Passes the matching events for live updates, or `undefined` after a SignalR reconnect so callers can resync.
 */
export function useRealtimeEvents(
  rt: Realtime | null,
  types: readonly string[],
  projectId: string | null,
  onEvent: (events?: EventEnvelope[]) => void,
) {
  const key = types.join('|')

  useEffect(() => {
    if (!rt) {
      return undefined
    }

    const wanted = new Set(key.split('|'))
    const leave = projectId ? rt.subscribeProject(projectId) : undefined
    const unsubscribe = rt.subscribe((batch) => {
      const matched = batch.filter((e) => wanted.has(e.type) && (!projectId || e.projectId === projectId))

      if (matched.length > 0) {
        onEvent(matched)
      }
    })
    const offReconnected = rt.onReconnected?.(() => {
      onEvent(undefined)
    })

    return () => {
      unsubscribe()
      offReconnected?.()
      leave?.()
    }
  }, [rt, key, projectId, onEvent])
}
