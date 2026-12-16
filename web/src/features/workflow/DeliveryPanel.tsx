import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Check, ClipboardCopy, GitCommitHorizontal, Loader2, RefreshCw, Upload, XCircle } from 'lucide-react'
import { ApiError } from '../../lib/api'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { commitDelivery, getDelivery, pushDelivery, type Delivery } from '../../lib/workflow'
import { DeliveryChip } from './DeliveryChip'

interface Props {
  ticketId: string
  /** Changes whenever the workflow moves, so the panel re-reads the workspace. */
  refreshKey: string
  /** SignalR connection so the open panel refreshes on WorkflowDeliveryChanged for this ticket. */
  realtime?: Realtime | null
}

interface Failure {
  message: string
  detail?: string | null
}

function toFailure(e: unknown, fallback: string): Failure {
  if (e instanceof ApiError) {
    return { message: e.message, detail: e.detail }
  }

  return { message: fallback }
}

/** D26 Git delivery of the ticket's own workspace: commit selected files, push (never forced), copy a PR description. */
export function DeliveryPanel({ ticketId, refreshKey, realtime = null }: Props) {
  const [delivery, setDelivery] = useState<Delivery | null>(null)
  const [excluded, setExcluded] = useState<Set<string>>(new Set())
  const [message, setMessage] = useState<string | null>(null)
  const [reviewed, setReviewed] = useState<Delivery | null>(null)
  const latest = useRef(0)
  const lastDeliveryEventId = useRef<string | null>(null)
  const [busy, setBusy] = useState<'commit' | 'push' | 'load' | null>(null)
  const [failure, setFailure] = useState<Failure | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  const load = useCallback(() => {
    const request = ++latest.current
    getDelivery(ticketId)
      .then((d) => {
        if (request === latest.current) {
          setDelivery(d)
          setFailure(null)
        }
      })
      .catch((e: unknown) => {
        if (request === latest.current) {
          setDelivery(null)
          setFailure(toFailure(e, 'Could not read the workspace.'))
        }
      })
      .finally(() => {
        if (request === latest.current) {
          setBusy((b) => (b === 'load' ? null : b))
        }
      })
  }, [ticketId])

  useEffect(() => {
    load()
  }, [load, refreshKey])

  useEffect(() => {
    if (!realtime) {
      return undefined
    }

    const leave = realtime.subscribeTicket(ticketId)
    const unsubscribe = realtime.subscribe((batch: EventEnvelope[]) => {
      let latestMatch: EventEnvelope | null = null

      for (const e of batch) {
        if (e.type === 'WorkflowDeliveryChanged' && e.ticketId === ticketId) {
          latestMatch = e
        }
      }

      if (latestMatch && latestMatch.id !== lastDeliveryEventId.current) {
        lastDeliveryEventId.current = latestMatch.id
        load()
      }
    })

    return () => {
      unsubscribe()
      leave()
    }
  }, [realtime, ticketId, load])

  const reload = () => {
    setBusy('load')
    load()
  }

  if (!delivery) {
    return failure ? (
      <section aria-label="Git delivery" className="p-3 text-[12px] text-danger">
        <p role="alert" className="flex items-center gap-1">
          <XCircle aria-hidden="true" className="size-3.5" /> {failure.message}
        </p>
        <button type="button" onClick={reload} disabled={busy !== null} className="mt-2 rounded-card border border-border px-2 py-1 text-foreground">
          Retry
        </button>
      </section>
    ) : null
  }

  const selected = delivery.files.map((f) => f.path).filter((p) => !excluded.has(p))
  // The template stays in sync with the workflow until the user edits it.
  const text = message ?? delivery.commitMessage
  // Consent applies only to the preview that was reviewed, never to a later refresh or commit.
  const secretsReviewed = reviewed === delivery
  const needsAck = delivery.secretWarnings.length > 0 && !secretsReviewed
  const canPush = !delivery.pushProblem && delivery.pushCommand !== null && delivery.commitsToPush > 0 && !delivery.stepRunning

  const toggle = (path: string) => {
    setExcluded((prev) => {
      const next = new Set(prev)

      if (next.has(path)) {
        next.delete(path)
      } else {
        next.add(path)
      }

      return next
    })
  }

  const commit = async () => {
    if (!text.trim() || selected.length === 0) {
      return
    }

    latest.current++
    setBusy('commit')
    setFailure(null)
    setNotice(null)

    try {
      const r = await commitDelivery(ticketId, text, selected)
      setDelivery(r.delivery)
      setMessage(null)
      setExcluded(new Set())
      setNotice(`Committed ${r.sha?.slice(0, 7) ?? ''}`.trim())
    } catch (e) {
      setFailure(toFailure(e, 'The commit did not go through.'))
    } finally {
      setBusy(null)
    }
  }

  const push = async () => {
    latest.current++
    setBusy('push')
    setFailure(null)
    setNotice(null)

    try {
      const r = await pushDelivery(ticketId, secretsReviewed)
      setDelivery(r.delivery)
      setNotice(`Pushed ${r.delivery.branch ?? ''}`.trim())
    } catch (e) {
      setFailure(toFailure(e, 'The push did not go through.'))
    } finally {
      setBusy(null)
    }
  }

  const copy = async () => {
    try {
      await navigator.clipboard.writeText(delivery.prDescription)
      setNotice('PR description copied')
    } catch {
      setFailure({ message: 'Could not copy to the clipboard.' })
    }
  }

  return (
    <section aria-label="Git delivery" className="flex flex-col gap-2 border-t border-border p-3 text-[13px]">
      <header className="flex items-center gap-2">
        <h3 className="text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Git delivery</h3>
        {delivery.status && <DeliveryChip status={delivery.status} />}
        <button type="button" onClick={reload} disabled={busy !== null} aria-label="Refresh delivery status"
          className="ml-auto inline-flex size-7 items-center justify-center rounded-card hover:bg-muted disabled:opacity-50">
          <RefreshCw aria-hidden="true" className={`size-3.5 ${busy === 'load' ? 'animate-spin motion-reduce:animate-none' : ''}`} />
        </button>
      </header>
      <p className="text-[12px] text-muted-foreground">
        <span className="font-mono">{delivery.branch ?? 'detached HEAD'}</span> in <span className="break-all font-mono">{delivery.workspacePath}</span>.
        Nothing is committed or pushed until you click.
      </p>
      {delivery.stepRunning && (
        <p className="flex items-center gap-1 text-[12px] text-warning">
          <AlertTriangle aria-hidden="true" className="size-3.5" /> Wait for the running step to finish before committing or pushing.
        </p>
      )}

      {delivery.files.length > 0 ? (
        <fieldset className="flex flex-col gap-1">
          <legend className="mb-1 text-[12px] text-muted-foreground">Files to commit ({selected.length} of {delivery.files.length})</legend>
          <ul className="flex max-h-40 flex-col gap-0.5 overflow-auto">
            {delivery.files.map((f) => (
              <li key={f.path}>
                <label className="flex items-center gap-2 font-mono text-[12px]">
                  <input type="checkbox" checked={!excluded.has(f.path)} onChange={() => toggle(f.path)} />
                  <span className="break-all">{f.path}</span>
                  <span className="ml-auto shrink-0 font-sans text-muted-foreground">{f.kind}</span>
                </label>
              </li>
            ))}
          </ul>
          <label className="flex flex-col gap-1">
            <span className="text-[12px] text-muted-foreground">Commit message</span>
            <textarea value={text} onChange={(e) => setMessage(e.target.value)} rows={4}
              className="rounded-card border border-border bg-background p-2 font-mono text-[12px]" />
          </label>
          <button type="button" onClick={() => void commit()} disabled={busy !== null || delivery.stepRunning || selected.length === 0 || !text.trim()}
            className="inline-flex h-8 items-center justify-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground disabled:opacity-50">
            {busy === 'commit' ? <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> : <GitCommitHorizontal aria-hidden="true" className="size-3.5" />}
            Commit {selected.length} file{selected.length === 1 ? '' : 's'}
          </button>
        </fieldset>
      ) : (
        <p className="flex items-center gap-1 text-[12px] text-muted-foreground">
          <Check aria-hidden="true" className="size-3.5" /> No uncommitted changes.
        </p>
      )}

      <div className="flex flex-col gap-1">
        {delivery.pushProblem ? (
          <p className="flex items-center gap-1 text-[12px] text-muted-foreground">
            <AlertTriangle aria-hidden="true" className="size-3.5" /> {delivery.pushProblem}
          </p>
        ) : (
          delivery.pushCommand && (
            <p className="text-[12px] text-muted-foreground">
              {delivery.commitsToPush > 0 ? `${delivery.commitsToPush} commit${delivery.commitsToPush === 1 ? '' : 's'} to push` : 'Nothing to push'}:{' '}
              <code className="font-mono">{delivery.pushCommand}</code>
            </p>
          )
        )}
        {delivery.secretWarnings.length > 0 && (
          <div role="alert" className="flex flex-col gap-1 text-[12px] text-warning">
            <p className="flex items-center gap-1">
              <AlertTriangle aria-hidden="true" className="size-3.5" /> The commits to push look like they contain secrets:
            </p>
            <ul className="font-mono">
              {delivery.secretWarnings.map((w) => (
                <li key={w} className="break-all">{w}</li>
              ))}
            </ul>
            <label className="flex items-center gap-2 text-foreground">
              <input type="checkbox" checked={secretsReviewed} onChange={(e) => setReviewed(e.target.checked ? delivery : null)} /> I reviewed these, push anyway
            </label>
          </div>
        )}
        <div className="flex flex-wrap gap-2">
          <button type="button" onClick={() => void push()} disabled={busy !== null || !canPush || needsAck}
            className="inline-flex h-8 items-center gap-1.5 rounded-card border border-border px-3 font-semibold disabled:opacity-50">
            {busy === 'push' ? <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> : <Upload aria-hidden="true" className="size-3.5" />}
            {delivery.upstream ? 'Push' : 'Publish branch'}
          </button>
          <button type="button" onClick={() => void copy()}
            className="inline-flex h-8 items-center gap-1.5 rounded-card border border-border px-3 font-semibold">
            <ClipboardCopy aria-hidden="true" className="size-3.5" /> Copy PR description
          </button>
        </div>
        <details>
          <summary className="cursor-pointer text-[12px] text-muted-foreground">Preview PR description</summary>
          <pre className="mt-1 max-h-60 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2 font-mono text-[12px]">{delivery.prDescription}</pre>
        </details>
      </div>

      {notice && (
        <p role="status" className="flex items-center gap-1 text-[12px] text-success">
          <Check aria-hidden="true" className="size-3.5" /> {notice}
        </p>
      )}
      {failure && (
        <div role="alert" className="flex flex-col gap-1 text-[12px] text-danger">
          <p className="flex items-center gap-1">
            <XCircle aria-hidden="true" className="size-3.5" /> {failure.message}
          </p>
          {failure.detail && <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2 font-mono text-foreground">{failure.detail}</pre>}
        </div>
      )}
    </section>
  )
}
