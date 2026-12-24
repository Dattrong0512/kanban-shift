import { useEffect, useState } from 'react'
import { AlertTriangle, RefreshCw } from 'lucide-react'
import { api, apiErrorMessage } from '../../lib/api'
import { Button, Card } from '../../shared/ui'

interface DeadLetter {
  id: number
  type: string
  attempts: number
  error: string
  failedAt: number
}

export function DeadLetters() {
  const [rows, setRows] = useState<DeadLetter[]>([])
  const [after, setAfter] = useState(0)
  const [revision, setRevision] = useState(0)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  useEffect(() => {
    const controller = new AbortController()
    api<DeadLetter[]>('/api/system/dead-letters?after=' + after, { signal: controller.signal })
      .then((result) => {
        if (!controller.signal.aborted) {
          setRows(result)
          setError('')
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load failed events.'))
        }
      })
    return () => controller.abort()
  }, [after, revision])

  async function retry(id: number) {
    setBusy(true)
    try {
      await api('/api/system/dead-letters/' + id + '/retry', { method: 'POST' })
      setRevision((r) => r + 1)
    } catch (err) {
      setError(apiErrorMessage(err, 'Could not retry the event.'))
    } finally {
      setBusy(false)
    }
  }

  const last = rows.at(-1)
  return (
    <Card as="section" aria-label="Failed events" className="flex flex-col gap-3 p-4">
      <header className="flex items-center justify-between">
        <h2 className="text-ui font-semibold">Failed events</h2>
        <Button variant="icon" aria-label="Refresh failed events" title="Refresh failed events" onClick={() => setRevision((r) => r + 1)}>
          <RefreshCw className="size-4" />
        </Button>
      </header>
      {error && <p role="alert">{error}</p>}
      {!error && rows.length === 0 && <p className="text-ui text-muted-foreground">No failed events on this page.</p>}
      {rows.map((row) => (
        <div key={row.id} className="flex items-start justify-between gap-3 border-t border-border pt-2">
          <div>
            <p className="flex items-center gap-2"><AlertTriangle className="size-4" />{row.type}</p>
            <p className="text-meta text-muted-foreground">{new Date(row.failedAt).toLocaleString()} · {row.attempts} attempts</p>
            <p className="break-all font-mono text-code">{row.error}</p>
          </div>
          <Button variant="secondary" disabled={busy} onClick={() => void retry(row.id)}>Retry</Button>
        </div>
      ))}
      <div className="flex gap-2">
        {after > 0 && <Button variant="secondary" onClick={() => setAfter(0)}>First page</Button>}
        {rows.length === 50 && last && <Button variant="secondary" onClick={() => setAfter(last.id)}>Next page</Button>}
      </div>
    </Card>
  )
}
