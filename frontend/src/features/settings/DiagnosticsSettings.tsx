import { DeadLetters } from './DeadLetters'
import { Activity, Wifi, WifiOff } from 'lucide-react'
import { Card, CardHeader, CardTitle, Chip, Disclosure } from '../../shared/ui'
import { useSystemStatus, type ConnectionStatus, type Realtime, type SystemStatus } from '../../lib/realtime'

const CONNECTION_LABELS: Record<ConnectionStatus, string> = {
  connected: 'Connected',
  connecting: 'Connecting…',
  reconnecting: 'Reconnecting…',
  disconnected: 'Disconnected',
  unauthorized: 'Signed out',
}

interface Props {
  connection: ConnectionStatus
  realtime?: Realtime | null
  system?: SystemStatus | null
}

/** Settings -> Diagnostics: runtime telemetry lives strictly here so the main app never re-renders on 5s heartbeats (D3). */
export function DiagnosticsSettings({ connection, realtime = null, system: systemProp = null }: Props) {
  const liveSystem = useSystemStatus(realtime)
  const system = liveSystem ?? systemProp
  const connected = connection === 'connected'

  return (
    <div className="flex flex-col gap-5">
      <Card as="section" aria-label="Diagnostics" padding="none">
        <CardHeader>
          <div className="flex flex-col gap-0.5">
            <span className="inline-flex items-center gap-2">
              <Activity aria-hidden="true" className="size-4 text-muted-foreground" />
              <CardTitle serif>Diagnostics</CardTitle>
            </span>
            <p className="text-ui text-muted-foreground">Live local server telemetry, active agent sessions, and queue depth.</p>
          </div>
          <Chip tone={connected ? 'success' : 'warning'} icon={connected ? Wifi : WifiOff}>
            {CONNECTION_LABELS[connection]}
          </Chip>
        </CardHeader>
        <div className="@container flex flex-col gap-4 p-4">
          {system ? (
            <dl className="grid gap-3 @[380px]:grid-cols-2 @[600px]:grid-cols-4">
              <div className="min-w-0 rounded-card border border-border bg-surface p-3">
                <dt className="text-ui font-semibold text-muted-foreground">Memory</dt>
                <dd className="mt-1 font-mono text-body text-foreground">RAM {system.workingSetMb.toFixed(0)} MB</dd>
              </div>
              <div className="min-w-0 rounded-card border border-border bg-surface p-3">
                <dt className="text-ui font-semibold text-muted-foreground">Active agents</dt>
                <dd className="mt-1 font-mono text-body text-foreground">Agents: {system.activeAgents}</dd>
              </div>
              <div className="min-w-0 rounded-card border border-border bg-surface p-3">
                <dt className="text-ui font-semibold text-muted-foreground">Session queue</dt>
                <dd className="mt-1 font-mono text-body text-foreground">Queue: {system.queueLength}</dd>
              </div>
              <div className="min-w-0 rounded-card border border-border bg-surface p-3">
                <dt className="text-ui font-semibold text-muted-foreground">Version</dt>
                <dd className="mt-1 font-mono text-body text-foreground">v{system.version}</dd>
              </div>
            </dl>
          ) : (
            <p className="text-ui text-muted-foreground">Waiting for runtime telemetry from the local server…</p>
          )}
        </div>
      </Card>

      <DeadLetters />

      <Disclosure title="Runtime details" summary={system ? 'Heartbeat every 5s' : undefined}>
        <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-2 text-ui">
          <dt className="font-semibold text-muted-foreground">Realtime status</dt>
          <dd className="text-foreground">{CONNECTION_LABELS[connection]}</dd>
          <dt className="font-semibold text-muted-foreground">Started</dt>
          <dd className="font-mono text-foreground">
            {system && system.startedAt > 0 ? new Date(system.startedAt).toLocaleString() : 'Unavailable'}
          </dd>
          <dt className="font-semibold text-muted-foreground">Heartbeat</dt>
          <dd className="text-muted-foreground">Updated every 5 seconds over the loopback SignalR channel.</dd>
        </dl>
      </Disclosure>
    </div>
  )
}
