import { useState } from 'react'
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
    <div className="mb-3 flex flex-col gap-2">
      <div className="flex gap-2">
        {(['From', 'To'] as const).map((label) => (
          <select key={label} aria-label={label + ' version'} disabled={busy} className="rounded-card border border-input bg-background px-2"
            value={label === 'From' ? from : to} onChange={(e) => {
              const select = label === 'From' ? setFrom : setTo
              select(Number(e.target.value))
              setResult(null)
            }}>
            {ticket.versions.map((v) => <option value={v.number} key={v.number}>v{v.number}</option>)}
          </select>
        ))}
        <button type="button" className="rounded-card border border-border px-2 py-1 disabled:opacity-50" disabled={busy || from === to}
          onClick={() => void compare()}>Compare</button>
      </div>
      {error && <p role="alert">{error}</p>}
      {result && <>
        <h4>Requirements, criteria and plan</h4>
        <pre className="max-h-64 overflow-auto whitespace-pre-wrap text-[12px]">{changes(result) || 'Unchanged'}</pre>
        <h4>Code and documentation</h4>
        <pre className="max-h-64 overflow-auto whitespace-pre-wrap text-[12px]">{result.warning || result.patch || 'Unchanged'}</pre>
      </>}
    </div>
  )
}
