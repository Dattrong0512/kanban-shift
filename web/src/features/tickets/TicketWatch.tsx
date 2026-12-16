import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Bell, XCircle } from 'lucide-react'
import { api } from '../../lib/api'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'

const JIRA_EVENTS = ['JiraConnectionChanged'] as const

interface Watch {
  mode: 'disabled' | 'notify' | 'auto'
  minutes: number
  dailyLimit: number
  outcome?: string | null
  lastCheck?: number | null
  nextCheck?: number | null
}

export function TicketWatch({ ticketId, realtime = null }: { ticketId: string; realtime?: Realtime | null }) {
  const path = `/api/tickets/${encodeURIComponent(ticketId)}/workflow/watch`
  const [settings, setSettings] = useState<Watch | null>(null)
  const [draft, setDraft] = useState<Watch | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)
  const mounted = useRef(true)
  const latest = useRef(0)

  const refresh = useCallback(() => {
    const request = ++latest.current
    void api<Watch>(path)
      .then((value) => {
        if (mounted.current && request === latest.current) {
          setSettings(value)
          setError('')
        }
      })
      .catch(() => {
        if (mounted.current && request === latest.current) {
          setError('Could not load watcher settings.')
        }
      })
  }, [path])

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
      <p role="alert" className="flex items-center gap-1 p-3 text-danger">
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
      setSettings(await api<Watch>(path, { method: 'PUT', body: { mode, minutes, dailyLimit } }))
      setDraft(null)
    } catch {
      setError('Could not save. Check the interval and daily limit.')
    } finally {
      setBusy(false)
    }
  }

  const needsReconnect = settings?.outcome === 'Reconnect required'

  return (
    <details className="border-b border-border p-3 text-[12px]">
      <summary className="cursor-pointer">
        <span className="inline-flex flex-wrap items-center gap-1.5 align-middle">
          <Bell aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Jira watcher · {settings?.mode}</span>
          {needsReconnect && (
            <span role="alert" className="inline-flex items-center gap-1 rounded-badge bg-warning/10 px-1.5 py-0.5 font-semibold text-warning">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> Reconnect required
            </span>
          )}
        </span>
      </summary>
      <fieldset disabled={busy} className="mt-2 flex flex-col gap-2">
        <select
          aria-label="Watch mode"
          className="h-8 rounded-card border border-input bg-background"
          value={value.mode}
          onChange={(e) => setDraft({ ...value, mode: e.target.value as Watch['mode'] })}
        >
          <option value="disabled">Disabled</option>
          <option value="notify">Notify only</option>
          <option value="auto">Auto update through Plan Review</option>
        </select>
        {value.mode !== 'disabled' && (
          <label>
            Check every{' '}
            <input
              type="number"
              min={1}
              max={1440}
              className="w-16 rounded-card border border-input bg-background px-1"
              value={value.minutes}
              onChange={(e) => setDraft({ ...value, minutes: Number(e.target.value) })}
            />{' '}
            minutes
          </label>
        )}
        {value.mode === 'auto' && (
          <>
            <p className="text-warning">Uses agent quota after 15 minutes without another requirement change. Code changes need your approval.</p>
            <label>
              Maximum plans per UTC day{' '}
              <input
                type="number"
                min={1}
                max={20}
                className="w-14 rounded-card border border-input bg-background px-1"
                value={value.dailyLimit}
                onChange={(e) => setDraft({ ...value, dailyLimit: Number(e.target.value) })}
              />
            </label>
          </>
        )}
        <button
          type="button"
          className="self-start rounded-card border border-border px-2 py-1 disabled:opacity-50"
          disabled={!draft}
          onClick={() => void save()}
        >
          Save watcher
        </button>
        {needsReconnect ? (
          <p className="flex items-center gap-1 text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> Reconnect required
          </p>
        ) : settings?.lastCheck ? (
          <p>
            Last check {new Date(settings.lastCheck).toLocaleString()}
            {settings.outcome ? ` · ${settings.outcome}` : ''}
          </p>
        ) : settings?.outcome ? (
          <p>{settings.outcome}</p>
        ) : null}
        {settings?.nextCheck && <p>Next check {new Date(settings.nextCheck).toLocaleString()}</p>}
        {error && (
          <p role="alert" className="flex items-center gap-1 text-danger">
            <XCircle aria-hidden="true" className="size-3.5 shrink-0" /> {error}
          </p>
        )}
      </fieldset>
    </details>
  )
}
