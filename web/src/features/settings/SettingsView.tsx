import { Activity, Monitor, Moon, Sun, Wifi, WifiOff, type LucideIcon } from 'lucide-react'
import { Card, CardHeader, CardTitle, Chip, Disclosure, TabPanel, Tabs, type TabItem } from '../../components'
import type { ConnectionStatus, Realtime, SystemStatus } from '../../lib/realtime'
import type { Theme } from '../../lib/theme'
import { ProvidersSettings } from '../providers/ProvidersSettings'

export type SettingsTab = 'providers' | 'appearance' | 'diagnostics'

const SETTINGS_TABS: readonly [TabItem<'providers'>, TabItem<'appearance'>, TabItem<'diagnostics'>] = [
  { id: 'providers', label: 'Providers' },
  { id: 'appearance', label: 'Appearance' },
  { id: 'diagnostics', label: 'Diagnostics' },
]

const THEME_OPTIONS: { id: Theme; label: string; description: string; icon: LucideIcon }[] = [
  { id: 'light', label: 'Light', description: 'Warm paper surfaces (default).', icon: Sun },
  { id: 'dark', label: 'Dark', description: 'Warm charcoal surfaces for low-light work.', icon: Moon },
  { id: 'system', label: 'System', description: 'Follow your operating system color preference.', icon: Monitor },
]

const CONNECTION_LABELS: Record<ConnectionStatus, string> = {
  connected: 'Connected',
  connecting: 'Connecting…',
  reconnecting: 'Reconnecting…',
  disconnected: 'Disconnected',
  unauthorized: 'Signed out',
}

interface Props {
  realtime?: Realtime | null
  connection: ConnectionStatus
  system: SystemStatus | null
  theme: Theme
  onThemeChange: (theme: Theme) => void
  tab: SettingsTab
  onTabChange: (tab: SettingsTab) => void
}

/**
 * Workspace Settings view (plan §17.2): Providers, Appearance (Light/Dark/System), and Diagnostics telemetry.
 */
export function SettingsView({ realtime = null, connection, system, theme, onThemeChange, tab, onTabChange }: Props) {
  return (
    <div className="flex h-full flex-col overflow-auto">
      <div className="flex max-w-4xl flex-col gap-5 p-6">
        <header className="flex flex-col gap-3">
          <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Settings</h1>
          <Tabs label="Settings sections" idPrefix="settings" items={SETTINGS_TABS} value={tab} onChange={onTabChange} />
        </header>

        <TabPanel idPrefix="settings" tabId="providers" active={tab === 'providers'}>
          <ProvidersSettings realtime={realtime} embedded />
        </TabPanel>

        <TabPanel idPrefix="settings" tabId="appearance" active={tab === 'appearance'}>
          <AppearanceSection theme={theme} onThemeChange={onThemeChange} />
        </TabPanel>

        <TabPanel idPrefix="settings" tabId="diagnostics" active={tab === 'diagnostics'}>
          <DiagnosticsSection connection={connection} system={system} />
        </TabPanel>
      </div>
    </div>
  )
}

function AppearanceSection({ theme, onThemeChange }: { theme: Theme; onThemeChange: (theme: Theme) => void }) {
  return (
    <Card as="section" aria-label="Appearance" padding="none">
      <CardHeader>
        <CardTitle serif>Appearance</CardTitle>
      </CardHeader>
      <div className="flex flex-col gap-3 p-4">
        <p className="text-[14px] text-muted-foreground">Choose how KanbanShift adapts to your workspace lighting.</p>
        <div role="radiogroup" aria-label="Theme" className="grid gap-3 sm:grid-cols-3">
          {THEME_OPTIONS.map((option) => {
            const selected = theme === option.id
            const Icon = option.icon

            return (
              <button
                key={option.id}
                type="button"
                role="radio"
                aria-checked={selected}
                onClick={() => onThemeChange(option.id)}
                className={`flex cursor-pointer flex-col items-start gap-1.5 rounded-card border p-4 text-left transition-[border-color,background-color,box-shadow] duration-150 ease-out ${
                  selected
                    ? 'border-primary bg-card shadow-card inset-shadow-[2px_0_0_var(--primary)]'
                    : 'border-border bg-surface hover:bg-muted/60'
                }`}
              >
                <span className="inline-flex items-center gap-2 text-[14px] font-semibold text-foreground">
                  <Icon aria-hidden="true" className={`size-4 ${selected ? 'text-primary' : 'text-muted-foreground'}`} />
                  {option.label}
                </span>
                <span className="text-[13px] text-muted-foreground">{option.description}</span>
              </button>
            )
          })}
        </div>
      </div>
    </Card>
  )
}

function DiagnosticsSection({ connection, system }: { connection: ConnectionStatus; system: SystemStatus | null }) {
  const connected = connection === 'connected'

  return (
    <div className="flex flex-col gap-4">
      <Card as="section" aria-label="Diagnostics" padding="none">
        <CardHeader>
          <span className="inline-flex items-center gap-2">
            <Activity aria-hidden="true" className="size-4 text-muted-foreground" />
            <CardTitle serif>Diagnostics</CardTitle>
          </span>
          <Chip tone={connected ? 'success' : 'warning'} icon={connected ? Wifi : WifiOff}>
            {CONNECTION_LABELS[connection]}
          </Chip>
        </CardHeader>
        <div className="flex flex-col gap-4 p-4">
          {system ? (
            <dl className="grid gap-4 sm:grid-cols-2 lg:grid-cols-4">
              <div className="rounded-card border border-border bg-surface p-3">
                <dt className="text-[13px] font-semibold text-muted-foreground">Memory</dt>
                <dd className="mt-1 font-mono text-[15px] text-foreground">RAM {system.workingSetMb.toFixed(0)} MB</dd>
              </div>
              <div className="rounded-card border border-border bg-surface p-3">
                <dt className="text-[13px] font-semibold text-muted-foreground">Active agents</dt>
                <dd className="mt-1 font-mono text-[15px] text-foreground">Agents: {system.activeAgents}</dd>
              </div>
              <div className="rounded-card border border-border bg-surface p-3">
                <dt className="text-[13px] font-semibold text-muted-foreground">Session queue</dt>
                <dd className="mt-1 font-mono text-[15px] text-foreground">Queue: {system.queueLength}</dd>
              </div>
              <div className="rounded-card border border-border bg-surface p-3">
                <dt className="text-[13px] font-semibold text-muted-foreground">Version</dt>
                <dd className="mt-1 font-mono text-[15px] text-foreground">v{system.version}</dd>
              </div>
            </dl>
          ) : (
            <p className="text-[14px] text-muted-foreground">Waiting for runtime telemetry from the local server…</p>
          )}
        </div>
      </Card>

      <Disclosure title="Runtime details" summary={system ? 'Heartbeat every 5s' : undefined}>
        <dl className="grid grid-cols-[max-content_1fr] gap-x-4 gap-y-2 text-[13px]">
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
