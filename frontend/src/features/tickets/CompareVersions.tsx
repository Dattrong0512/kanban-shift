import { useState } from 'react'
import { XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { api } from '../../lib/api'
import type { TicketDetail } from '../../lib/jira'

interface Snapshot {
  requirement: { title: string; description: string; criteria: { key: string; text: string }[] }
  plan: string | null
}

interface Comparison {
  before: Snapshot
  after: Snapshot
  patch: string | null
  warning: string | null
}

function documentLines(snapshot: Snapshot) {
  const { title, description, criteria } = snapshot.requirement
  return [title, description, ...criteria.map((ac) => ac.key + ' ' + ac.text), snapshot.plan ?? ''].join('\n').split(/\r?\n/)
}

function changes({ before, after }: Comparison) {
  const a = documentLines(before)
  const b = documentLines(after)
  let left = 0
  let right = 0

  while (left < Math.min(a.length, b.length) && a[left] === b[left]) {
    left++
  }

  while (right < Math.min(a.length, b.length) - left && a[a.length - right - 1] === b[b.length - right - 1]) {
    right++
  }

  return [...a.slice(left, a.length - right).map((line) => '- ' + line), ...b.slice(left, b.length - right).map((line) => '+ ' + line)].join('\n')
}

export function CompareVersions({ ticket }: { ticket: TicketDetail }) {
  const [from, setFrom] = useState(ticket.version - 1)
  const [to, setTo] = useState(ticket.version)
  const [result, setResult] = useState<Comparison | null>(null)
  const [error, setError] = useState('')
  const [busy, setBusy] = useState(false)

  const compare = async () => {
    setBusy(true)
    setError('')

    try {
      setResult(await api<Comparison>(`/api/tickets/${encodeURIComponent(ticket.id)}/workflow/compare?from=${from}&to=${to}`))
    } catch {
      setError('Could not compare these versions.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="mb-3 flex flex-col gap-2 text-[12px]">
      <div className="flex flex-wrap items-center gap-2">
        {(['From', 'To'] as const).map((label) => (
          <select
            key={label}
            aria-label={label + ' version'}
            disabled={busy}
            className="h-8 rounded-input border border-input bg-card px-2 font-mono text-[12.5px] text-foreground"
            value={label === 'From' ? from : to}
            onChange={(e) => {
              const select = label === 'From' ? setFrom : setTo
              select(Number(e.target.value))
              setResult(null)
            }}
          >
            {ticket.versions.map((v) => (
              <option value={v.number} key={v.number}>
                v{v.number}
              </option>
            ))}
          </select>
        ))}
        <Button variant="secondary" className="h-8 px-3 text-[12px]" disabled={busy || from === to} onClick={() => void compare()}>
          Compare
        </Button>
      </div>
      {error && (
        <p role="alert" className="flex items-center gap-1.5 text-danger">
          <XCircle aria-hidden="true" className="size-3.5 shrink-0" /> {error}
        </p>
      )}
      {result && (
        <div className="flex flex-col gap-2">
          <h4 className="text-[12px] font-semibold text-muted-foreground">Requirements, criteria and plan</h4>
          <pre className="max-h-64 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2.5 font-mono text-[12.5px]">
            {changes(result) || 'Unchanged'}
          </pre>
          <h4 className="text-[12px] font-semibold text-muted-foreground">Code and documentation</h4>
          <pre className="max-h-64 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2.5 font-mono text-[12.5px]">
            {result.warning || result.patch || 'Unchanged'}
          </pre>
        </div>
      )}
    </div>
  )
}
