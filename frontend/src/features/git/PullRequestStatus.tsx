import { CircleHelp, GitPullRequest, RefreshCw } from 'lucide-react'
import { useCallback, useEffect, useRef, useState } from 'react'
import { api, apiErrorMessage } from '../../lib/api'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'

interface Snapshot {
  repository: string
  branch: string
  number?: number
  url?: string
  state?: string
  review?: string
  head?: string
  checks: string
  failed?: { name: string; url?: string }[]
  error?: string
}

interface Props {
  project: string
  ticket: string
  branch: string
  checkout: string
}

export function PullRequestStatus({ project, ticket, branch, checkout }: Props) {
  const path = `/api/tickets/${encodeURIComponent(ticket)}/pull-request`
  const [snapshot, setSnapshot] = useState<Snapshot | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState('')
  const sequence = useRef(0)
  const load = useCallback((signal?: AbortSignal) => {
    const request = ++sequence.current
    return api<{ snapshot?: Snapshot }>(path + '?branch=' + encodeURIComponent(branch), { signal })
      .then((data) => {
        if (!signal?.aborted && request === sequence.current) {
          setSnapshot(data.snapshot ?? null)
          setError('')
        }
      })
      .catch((e: unknown) => {
        if (!signal?.aborted && request === sequence.current) {
          setError(apiErrorMessage(e, 'Could not load pull request.'))
        }
      })
  }, [path, branch])

  useEffect(() => {
    const controller = new AbortController()
    void load(controller.signal)
    return () => controller.abort()
  }, [load])
  useRealtimeEvents(useRealtime(), ['PullRequestChanged'], project, useCallback(events => {
    if (!events || events.some(e => e.ticketId === ticket)) {
      void load()
    }
  }, [load, ticket]))

  async function refresh(createDraft: boolean) {
    setBusy(true)
    setError('')
    const request = ++sequence.current
    try {
      const data = await api<{ snapshot: Snapshot }>(path, { method: 'POST', body: { checkoutId: checkout, createDraft } })
      if (request === sequence.current) {
        setSnapshot(data.snapshot)
      }
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not refresh pull request.'))
    } finally {
      setBusy(false)
    }
  }

  return (
    <section aria-label="GitHub pull request" className="flex flex-col gap-1 text-meta">
      <div className="flex flex-wrap items-center gap-2">
        <GitPullRequest aria-hidden="true" className="size-3.5" />
        {snapshot?.number && <a className="underline" href={snapshot.url} target="_blank" rel="noreferrer">PR #{snapshot.number} · {snapshot.state}</a>}
        {snapshot?.review && <span>{snapshot.review}</span>}
        {snapshot?.number && <span title={snapshot.head}>Checks · {snapshot.checks}</span>}
        <button type="button" disabled={busy} onClick={() => void refresh(false)} className="inline-flex items-center gap-1 underline">
          <RefreshCw aria-hidden="true" className="size-3" />{snapshot ? 'Refresh PR' : 'Find pull request'}
        </button>
        {snapshot && !snapshot.number && !snapshot.error && (
          <button type="button" disabled={busy} onClick={() => void refresh(true)} className="underline">Create draft PR</button>
        )}
      </div>
      {snapshot?.failed?.map((check, i) => <p key={i}>
        {check.url ? <a className="underline" href={check.url} target="_blank" rel="noreferrer">{check.name} logs</a> : check.name}
      </p>)}
      {(error || snapshot?.error) && <p role="status" className="flex items-center gap-1">
        <CircleHelp aria-hidden="true" className="size-3.5" />{error || snapshot?.error}
      </p>}
    </section>
  )
}
