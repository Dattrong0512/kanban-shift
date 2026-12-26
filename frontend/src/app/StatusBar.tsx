import { memo, useCallback, useEffect, useState } from 'react'
import { LogOut, Monitor, Moon, Sun, WifiOff, type LucideIcon } from 'lucide-react'
import { UpdateButton } from '../features/system/UpdateButton'
import { getUsage, type ProviderQuotaSummary } from '../features/usage/usageApi'
import type { ConnectionStatus } from '../lib/realtime'
import type { Theme } from '../lib/theme'
import { AgentIcon } from '../shared/ui/AgentIcon'

const QUOTA_REFRESH_MS = 5 * 60 * 1000

const NEXT_THEME: Record<Theme, { next: Theme; label: string; icon: LucideIcon }> = {
  light: { next: 'dark', label: 'Switch to dark theme', icon: Sun },
  dark: { next: 'system', label: 'Use system theme', icon: Moon },
  system: { next: 'light', label: 'Switch to light theme', icon: Monitor },
}

const CONNECTION_TEXT: Record<ConnectionStatus, string> = {
  connected: 'Connected',
  connecting: 'Connecting…',
  reconnecting: 'Reconnecting…',
  disconnected: 'Disconnected',
  unauthorized: 'Signed out',
}

const ITEM = 'inline-flex h-5 cursor-pointer items-center gap-1 rounded-control px-1.5 text-meta text-muted-foreground hover:bg-muted hover:text-foreground'

/** How much of each subscription is used, as the agents last reported it. */
const Quotas = memo(function Quotas({ onOpen }: { onOpen: () => void }) {
  const [quotas, setQuotas] = useState<readonly ProviderQuotaSummary[]>([])

  const load = useCallback((signal?: AbortSignal) => {
    getUsage(1, signal).then(
      (usage) => setQuotas(Array.isArray(usage?.quotas) ? usage.quotas : []),
      () => undefined,
    )
  }, [])

  useEffect(() => {
    const controller = new AbortController()
    load(controller.signal)
    const timer = window.setInterval(() => load(controller.signal), QUOTA_REFRESH_MS)
    return () => {
      controller.abort()
      window.clearInterval(timer)
    }
  }, [load])

  const shown = quotas.flatMap(({ provider, displayName, quota }) => {
    const used = quota?.windows.map((w) => w.usedPercent) ?? []
    return used.length > 0 ? [{ provider, displayName, percent: Math.min(100, Math.round(Math.max(...used))) }] : []
  })

  if (shown.length === 0) {
    return null
  }

  return (
    <button type="button" onClick={onOpen} title="Used quota. Open Usage" className={ITEM}>
      <span>Used</span>
      {shown.map(({ provider, displayName, percent }) => (
        <span key={provider} aria-label={`${displayName} ${percent}%`} className="ml-1 inline-flex items-center gap-1 tabular-nums">
          <AgentIcon provider={provider} name={displayName} className="size-3" />
          <span className={percent >= 90 ? 'text-danger' : percent >= 70 ? 'text-warning' : ''}>{percent}%</span>
        </span>
      ))}
    </button>
  )
})

export interface StatusBarProps {
  connection: ConnectionStatus
  theme: Theme
  onThemeChange: (theme: Theme) => void
  onOpenUsage: () => void
  onLogout?: () => void
}

export const StatusBar = memo(function StatusBar({ connection, theme, onThemeChange, onOpenUsage, onLogout }: StatusBarProps) {
  const themeAction = NEXT_THEME[theme]
  const ThemeIcon = themeAction.icon
  const text = CONNECTION_TEXT[connection]
  const connected = connection === 'connected'

  return (
    <footer aria-label="Status bar" className="flex items-center gap-1 border-t border-border bg-surface px-2">
      <span role="status" aria-label="Connection" title={text} className="inline-flex items-center gap-1.5 px-1.5 text-meta text-muted-foreground">
        {connected ? <span aria-hidden="true" className="size-2 rounded-full bg-success" /> : <WifiOff aria-hidden="true" className="size-3 text-warning" />}
        <span className={connected ? 'sr-only' : ''}>{text}</span>
      </span>
      <Quotas onOpen={onOpenUsage} />
      <div className="ml-auto flex items-center gap-1">
        <UpdateButton />
        <button type="button" aria-label={themeAction.label} title={themeAction.label} onClick={() => onThemeChange(themeAction.next)} className={ITEM}>
          <ThemeIcon aria-hidden="true" className="size-3.5" />
        </button>
        {onLogout && (
          <button type="button" aria-label="Sign out" title="Sign out" onClick={onLogout} className={ITEM}>
            <LogOut aria-hidden="true" className="size-3.5" />
          </button>
        )}
      </div>
    </footer>
  )
})
