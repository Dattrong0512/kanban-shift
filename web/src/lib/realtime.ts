import { HubConnectionBuilder, HubConnectionState, LogLevel, type HubConnection } from '@microsoft/signalr'
import { useEffect, useState } from 'react'

/** Event envelope (plan §12.1) as serialized by the backend (camelCase, nulls omitted). */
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

/** One SignalR connection per tab; events arrive batched (50 ms, P-4). */
export class Realtime {
  private readonly connection: HubConnection
  private readonly listeners = new Set<Listener>()
  private readonly statusListeners = new Set<(s: ConnectionStatus) => void>()
  status: ConnectionStatus = 'disconnected'

  constructor(url = '/hubs/app') {
    this.connection = new HubConnectionBuilder()
      .withUrl(url, { withCredentials: true })
      .withAutomaticReconnect([0, 1000, 2000, 5000, 10000, 30000])
      .configureLogging(LogLevel.Warning)
      .build()
    this.connection.on('events', (batch: EventEnvelope[]) => this.listeners.forEach((l) => l(batch)))
    this.connection.onreconnecting(() => this.setStatus('reconnecting'))
    this.connection.onreconnected(() => this.setStatus('connected'))
    // Automatic reconnect gave up (e.g. server restarted): keep retrying until stopped or unauthorized.
    this.connection.onclose(() => {
      this.setStatus('disconnected')
      this.scheduleRetry()
    })
  }

  private stopped = false
  private retry: ReturnType<typeof setTimeout> | undefined

  private scheduleRetry() {
    if (this.stopped || this.retry) return
    this.retry = setTimeout(() => {
      this.retry = undefined
      void this.start()
    }, 3000)
  }

  async start() {
    this.stopped = false
    if (this.connection.state !== HubConnectionState.Disconnected) return
    this.setStatus('connecting')
    try {
      await this.connection.start()
      this.setStatus('connected')
    } catch (err) {
      // Sessions are in-memory (D12): after a server restart the cookie is no longer valid.
      if (String(err).includes("Status code '401'")) {
        this.stopped = true
        this.setStatus('unauthorized')
        return
      }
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

  subscribe(listener: Listener) {
    this.listeners.add(listener)
    return () => void this.listeners.delete(listener)
  }

  onStatus(listener: (s: ConnectionStatus) => void) {
    this.statusListeners.add(listener)
    return () => void this.statusListeners.delete(listener)
  }

  private setStatus(s: ConnectionStatus) {
    this.status = s
    this.statusListeners.forEach((l) => l(s))
  }
}

export function useConnectionStatus(rt: Realtime | null): ConnectionStatus {
  const [status, setStatus] = useState<ConnectionStatus>(rt?.status ?? 'disconnected')
  useEffect(() => (rt ? rt.onStatus(setStatus) : undefined), [rt])
  return status
}

export function useSystemStatus(rt: Realtime | null): SystemStatus | null {
  const [status, setStatus] = useState<SystemStatus | null>(null)
  useEffect(() => {
    if (!rt) return undefined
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
