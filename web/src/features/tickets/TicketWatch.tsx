import { useEffect, useState } from 'react'
import { AlertTriangle, Bell, XCircle } from 'lucide-react'
import { api } from '../../lib/api'

interface Watch {
  mode: 'disabled' | 'notify' | 'auto'
  minutes: number
  dailyLimit: number
  outcome?: string | null
  lastCheck?: number | null
  nextCheck?: number | null
}

export function TicketWatch({ ticketId }: { ticketId: string }) {
  const path = `/api/tickets/${encodeURIComponent(ticketId)}/workflow/watch`
  const [settings, setSettings] = useState<Watch | null>(null)
  const [draft, setDraft] = useState<Watch | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    let active = true
    const refresh = () => api<Watch>(path).then((value) => {
      if (active) {
        setSettings(value)
      }
    }).catch(() => {
      if (active) {
        setError('Could not load watcher settings.')
      }
    })
    void refresh()
    const id = setInterval(() => void refresh(), 60000)
    return () => {
      active = false
      clearInterval(id)
    }
  }, [path])

  const value = draft ?? settings
  if (!value) {
    return error ? <p role="alert" className="p-3 text-danger">{error}</p> : null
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

  return (
    <details className="border-b border-border p-3 text-[12px]">
      <summary className="cursor-pointer"><Bell aria-hidden="true" className="inline size-3.5" /> Jira watcher · {settings?.mode}</summary>
      <fieldset disabled={busy} className="mt-2 flex flex-col gap-2">
        <select aria-label="Watch mode" className="h-8 rounded-card border border-input bg-background"
          value={value.mode} onChange={(e) => setDraft({ ...value, mode: e.target.value as Watch['mode'] })}>
          <option value="disabled">Disabled</option>
          <option value="notify">Notify only</option>
          <option value="auto">Auto update through Plan Review</option>
        </select>
        {value.mode !== 'disabled' && <label>Check every <input type="number" min={1} max={1440} className="w-16 rounded-card border border-input bg-background px-1"
          value={value.minutes} onChange={(e) => setDraft({ ...value, minutes: Number(e.target.value) })} /> minutes</label>}
        {value.mode === 'auto' && <>
          <p className="text-warning">Uses agent quota after 15 minutes without another requirement change. Code changes need your approval.</p>
          <label>Maximum plans per UTC day <input type="number" min={1} max={20} className="w-14 rounded-card border border-input bg-background px-1"
            value={value.dailyLimit} onChange={(e) => setDraft({ ...value, dailyLimit: Number(e.target.value) })} /></label>
        </>}
        <button type="button" className="self-start rounded-card border border-border px-2 py-1 disabled:opacity-50" disabled={!draft} onClick={() => void save()}>Save watcher</button>
        {settings?.outcome === 'Reconnect required' ? (
          <p role="alert" className="flex items-center gap-1 text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" /> Reconnect required
          </p>
        ) : settings?.lastCheck ? (
          <p>Last check {new Date(settings.lastCheck).toLocaleString()} · {settings.outcome}</p>
        ) : settings?.outcome ? (
          <p>{settings.outcome}</p>
        ) : null}
        {settings?.nextCheck && <p>Next check {new Date(settings.nextCheck).toLocaleString()}</p>}
        {error && <p role="alert" className="text-danger"><XCircle aria-hidden="true" className="inline size-3" /> {error}</p>}
      </fieldset>
    </details>
  )
}
