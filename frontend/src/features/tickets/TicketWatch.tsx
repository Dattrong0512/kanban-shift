import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Bell, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { api } from '../../lib/api'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

const JIRA_EVENTS = ['JiraConnectionChanged'] as const

export interface TicketWatchSettings {
  mode: 'disabled' | 'notify' | 'auto'
  autoWrite?: boolean
  paused?: string | null
  minutes: number
  dailyLimit: number
  outcome?: string | null
  lastCheck?: number | null
  nextCheck?: number | null
}

interface Props {
  ticketId: string
  realtime?: Realtime | null
  onReconnectChange?: (needsReconnect: boolean) => void
}

/** Jira ticket watcher settings (D23). Preserves PR #2 live JiraConnectionChanged sync and Reconnect required alerts. */
export function TicketWatch({ ticketId, realtime = null, onReconnectChange }: Props) {
  const path = `/api/tickets/${encodeURIComponent(ticketId)}/workflow/watch`
  const [settings, setSettings] = useState<TicketWatchSettings | null>(null)
  const [draft, setDraft] = useState<TicketWatchSettings | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const mounted = useRef(true)
  const latest = useRef(0)

  const refresh = useCallback(() => {
    const request = ++latest.current
    void api<TicketWatchSettings>(path)
      .then((value) => {
        if (mounted.current && request === latest.current) {
          setSettings(value)
          setError('')
          onReconnectChange?.(value?.outcome === 'Reconnect required')
        }
      })
      .catch(() => {
        if (mounted.current && request === latest.current) {
          setError('Could not load watcher settings.')
        }
      })
  }, [path, onReconnectChange])

  useEffect(() => {
    mounted.current = true
    refresh()
    const id = setInterval(refresh, 60000)

    return () => {
      mounted.current = false
      clearInterval(id)
    }
  }, [refresh])

  useRealtimeEvents(realtime, JIRA_EVENTS, null, refresh)

  const value = draft ?? settings
  if (!value) {
    return error ? (
      <p role="alert" className="flex items-center gap-1.5 text-meta text-danger">
        <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
        <span>{error}</span>
      </p>
    ) : null
  }

  const save = async () => {
    setBusy(true)
    setError('')

    try {
      const { mode, minutes, dailyLimit } = value
      const saved = await api<TicketWatchSettings>(path, { method: 'PUT', body: { mode, minutes, dailyLimit, autoWrite: mode === 'auto' && !!value.autoWrite } })
      setSettings(saved)
      setDraft(null)
      onReconnectChange?.(saved?.outcome === 'Reconnect required')
    } catch {
      setError('Could not save. Check the interval and daily limit.')
    } finally {
      setBusy(false)
    }
  }

  const needsReconnect = settings?.outcome === 'Reconnect required'

  return (
    <details className="rounded-card border border-border bg-card p-3 text-meta">
      <summary className="cursor-pointer font-medium text-foreground">
        <span className="inline-flex flex-wrap items-center gap-1.5 align-middle">
          <Bell aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
          <span>Jira watcher · {settings?.autoWrite ? 'Auto change code' : settings?.mode}</span>
          {needsReconnect && (
            <span
              role="alert"
              className="inline-flex items-center gap-1 rounded-pill bg-warning/10 px-2 py-0.5 font-semibold text-warning"
            >
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> Reconnect required
            </span>
          )}
        </span>
      </summary>
      <fieldset disabled={busy} className="mt-2.5 flex flex-col gap-2">
        <select
          aria-label="Watch mode"
          className="h-9 rounded-input border border-input bg-card px-2.5 text-ui text-foreground"
          value={value.autoWrite ? 'write' : value.mode}
          onChange={(e) => setDraft({ ...value, autoWrite: e.target.value === 'write', mode: e.target.value === 'write' ? 'auto' : e.target.value as TicketWatchSettings['mode'] })}
        >
          <option value="disabled">Disabled</option>
          <option value="notify">Manual · Notify only</option>
          <option value="auto">Auto update through Plan Review</option>
          <option value="write">Auto change code</option>
        </select>
        {value.mode !== 'disabled' && (
          <label className="flex items-center gap-2 text-ui">
            <span>Check every</span>
            <input
              type="number"
              min={1}
              max={1440}
              className="h-8 w-20 rounded-input border border-input bg-card px-2 text-ui"
              value={value.minutes}
              onChange={(e) => setDraft({ ...value, minutes: Number(e.target.value) })}
            />
            <span>minutes</span>
          </label>
        )}
        {value.mode === 'auto' && (
          <>
            <p className="text-meta text-warning">{value.autoWrite ? 'Applies Jira changes after plan review, then tests and reviews the code. Git delivery stays manual.' : 'Uses agent quota after 15 minutes without changes. Code changes still need your approval.'}</p>
            <label className="flex items-center gap-2 text-ui">
              <span>Maximum plans per UTC day</span>
              <input
                type="number"
                min={1}
                max={20}
                className="h-8 w-16 rounded-input border border-input bg-card px-2 text-ui"
                value={value.dailyLimit}
                onChange={(e) => setDraft({ ...value, dailyLimit: Number(e.target.value) })}
              />
            </label>
          </>
        )}
        <Button variant="secondary" className="h-8 self-start px-3 text-meta" disabled={!draft} onClick={() => void save()}>
          Save watcher
        </Button>
        {needsReconnect ? (
          <p className="flex items-center gap-1.5 text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> Reconnect required
          </p>
        ) : settings?.lastCheck ? (
          <p className="text-muted-foreground">
            Last check {new Date(settings.lastCheck).toLocaleString()}
            {settings.outcome ? ` · ${settings.outcome}` : ''}
          </p>
        ) : settings?.outcome ? (
          <p className="text-muted-foreground">{settings.outcome}</p>
        ) : null}
        {settings?.paused && <p role="status">{settings.paused}</p>}
        {settings?.nextCheck && <p className="text-muted-foreground">Next check {new Date(settings.nextCheck).toLocaleString()}</p>}
        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-danger">
            <XCircle aria-hidden="true" className="size-3.5 shrink-0" /> {error}
          </p>
        )}
      </fieldset>
    </details>
  )
}
