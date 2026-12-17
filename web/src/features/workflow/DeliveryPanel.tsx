import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Check, ClipboardCopy, GitCommitHorizontal, Loader2, RefreshCw, Upload, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { Card } from '../../components/Card'
import { Disclosure } from '../../components/Disclosure'
import { InlineCodeText } from '../../components/InlineCodeText'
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
  /** Optional callback to keep the sticky header primary action synchronized with current delivery state. */
  onDeliveryChange?: (delivery: Delivery | null) => void
  /** When false, Commit uses secondary styling because the sticky header already owns the primary button. */
  primaryCommit?: boolean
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
export function DeliveryPanel({
  ticketId,
  refreshKey,
  realtime = null,
  onDeliveryChange,
  primaryCommit = true,
}: Props) {
  const [delivery, setDelivery] = useState<Delivery | null>(null)
  const [excluded, setExcluded] = useState<Set<string>>(new Set())
  const [message, setMessage] = useState<string | null>(null)
  const [reviewed, setReviewed] = useState<Delivery | null>(null)
  const latest = useRef(0)
  const lastDeliveryEventId = useRef<string | null>(null)
  const [busy, setBusy] = useState<'commit' | 'push' | 'load' | null>(null)
  const [failure, setFailure] = useState<Failure | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  const publishState = useCallback(
    (next: Delivery | null) => {
      setDelivery(next)
      onDeliveryChange?.(next)
    },
    [onDeliveryChange],
  )

  const load = useCallback(
    (preserveFailure = false) => {
      const request = ++latest.current
      getDelivery(ticketId)
        .then((d) => {
          if (request === latest.current) {
            publishState(d)
            if (!preserveFailure) {
              setFailure(null)
            }
          }
        })
        .catch((e: unknown) => {
          if (request === latest.current) {
            publishState(null)
            setFailure(toFailure(e, 'Could not read the workspace.'))
          }
        })
        .finally(() => {
          if (request === latest.current) {
            setBusy((b) => (b === 'load' ? null : b))
          }
        })
    },
    [ticketId, publishState],
  )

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
      <Card as="section" padding="md" aria-label="Git delivery" className="text-[13px] text-danger">
        <p role="alert" className="flex items-center gap-1.5">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>
            <InlineCodeText text={failure.message} />
          </span>
        </p>
        <Button variant="secondary" onClick={reload} disabled={busy !== null} className="mt-2 h-8 px-3 text-[13px]">
          Retry
        </Button>
      </Card>
    ) : null
  }

  const selected = delivery.files.map((f) => f.path).filter((p) => !excluded.has(p))
  // The template stays in sync with the workflow until the user edits it.
  const text = message ?? delivery.commitMessage
  // Consent applies only to the preview that was reviewed, never to a later refresh or commit.
  const secretsReviewed = reviewed === delivery
  const hasSecretAlert = delivery.secretWarnings.length > 0 || Boolean(delivery.secretScanFailed)
  const needsAck = hasSecretAlert && !secretsReviewed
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
      publishState(r.delivery)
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
      const r = await pushDelivery(ticketId, secretsReviewed, delivery.previewToken ?? null)
      publishState(r.delivery)
      setNotice(`Pushed ${r.delivery.branch ?? ''}`.trim())
    } catch (e) {
      setFailure(toFailure(e, 'The push did not go through.'))
      if (e instanceof ApiError && e.code === 'preview_stale') {
        setReviewed(null)
        load(true)
      }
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
    <Card as="section" id="git-delivery" padding="md" aria-label="Git delivery" className="flex flex-col gap-3 text-[13px]">
      <header className="flex items-center gap-2">
        <h3 className="text-[13px] font-semibold text-muted-foreground">Git delivery</h3>
        {delivery.status && <DeliveryChip status={delivery.status} />}
        <Button
          variant="icon"
          onClick={reload}
          disabled={busy !== null}
          aria-label="Refresh delivery status"
          className="ml-auto"
        >
          <RefreshCw aria-hidden="true" className={`size-4 ${busy === 'load' ? 'animate-spin motion-reduce:animate-none' : ''}`} />
        </Button>
      </header>

      <p className="text-[12px] text-muted-foreground">
        Branch <span className="font-mono text-[12.5px] text-foreground">{delivery.branch ?? 'detached HEAD'}</span>; nothing is committed or pushed until you click.
      </p>

      {delivery.stepRunning && (
        <p className="flex items-center gap-1.5 text-[12px] text-warning">
          <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Wait for the running step to finish before committing or pushing.</span>
        </p>
      )}

      {delivery.files.length > 0 ? (
        <fieldset className="flex flex-col gap-2">
          <legend className="mb-1 text-[12px] font-medium text-muted-foreground">
            Files to commit ({selected.length} of {delivery.files.length})
          </legend>
          <ul className="flex max-h-40 flex-col gap-1 overflow-auto rounded-card border border-border bg-surface p-2">
            {delivery.files.map((f) => (
              <li key={f.path}>
                <label className="flex cursor-pointer items-center gap-2 font-mono text-[12.5px]">
                  <input type="checkbox" checked={!excluded.has(f.path)} onChange={() => toggle(f.path)} />
                  <span className="break-all" title={f.originalPath ? `${f.originalPath} → ${f.path}` : f.path}>
                    {f.originalPath ? `${f.originalPath} → ${f.path}` : f.path}
                  </span>
                  <span className="ml-auto shrink-0 font-sans text-[12px] text-muted-foreground">{f.kind}</span>
                </label>
              </li>
            ))}
          </ul>
          <label className="flex flex-col gap-1">
            <span className="text-[12px] font-medium text-muted-foreground">Commit message</span>
            <textarea
              value={text}
              onChange={(e) => setMessage(e.target.value)}
              rows={3}
              className="rounded-input border border-input bg-card p-2.5 font-mono text-[12.5px] text-foreground"
            />
          </label>
          {selected.length > 0 ? (
            <Button
              variant={primaryCommit ? 'primary' : 'secondary'}
              onClick={() => void commit()}
              disabled={busy !== null || delivery.stepRunning || !text.trim()}
            >
              {busy === 'commit' ? (
                <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
              ) : (
                <GitCommitHorizontal aria-hidden="true" className="size-4" />
              )}
              Commit {selected.length} file{selected.length === 1 ? '' : 's'}
            </Button>
          ) : (
            <p className="text-[12px] text-muted-foreground">Select at least one file to commit.</p>
          )}
        </fieldset>
      ) : (
        <p className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
          <Check aria-hidden="true" className="size-3.5 shrink-0 text-success" />
          <span>No uncommitted changes.</span>
        </p>
      )}

      <div className="flex flex-col gap-2">
        {delivery.pushProblem ? (
          <p className="flex flex-wrap items-center gap-1.5 text-[12px] text-muted-foreground">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
            <span>
              <InlineCodeText text={delivery.pushProblem} />
            </span>
          </p>
        ) : (
          delivery.pushCommand && (
            <p className="text-[12px] text-muted-foreground">
              {delivery.commitsToPush > 0 ? `${delivery.commitsToPush} commit${delivery.commitsToPush === 1 ? '' : 's'} to push` : 'Nothing to push'}:{' '}
              <code className="font-mono text-[12.5px]">{delivery.pushCommand}</code>
            </p>
          )
        )}

        {hasSecretAlert && (
          <div role="alert" className="flex flex-col gap-1.5 rounded-card border border-warning/40 bg-warning/8 p-2.5 text-[12px] text-warning">
            <p className="flex items-center gap-1.5 font-medium">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{delivery.secretScanFailed ? 'Could not verify outgoing commits for secrets:' : 'Outgoing commits may contain secrets:'}</span>
            </p>
            {delivery.secretWarnings.length > 0 && (
              <ul className="font-mono text-[12.5px]">
                {delivery.secretWarnings.map((w) => (
                  <li key={w} className="break-all">
                    {w}
                  </li>
                ))}
              </ul>
            )}
            <label className="flex cursor-pointer items-center gap-2 text-foreground">
              <input type="checkbox" checked={secretsReviewed} onChange={(e) => setReviewed(e.target.checked ? delivery : null)} /> I reviewed these, push anyway
            </label>
          </div>
        )}

        <div className="flex flex-wrap gap-2">
          <Button variant="secondary" onClick={() => void push()} disabled={busy !== null || !canPush || needsAck} className="h-8 px-3 text-[13px]">
            {busy === 'push' ? (
              <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
            ) : (
              <Upload aria-hidden="true" className="size-3.5" />
            )}
            {delivery.upstream ? 'Push' : 'Publish branch'}
          </Button>
          <Button variant="ghost" onClick={() => void copy()} className="h-8 px-3 text-[13px]">
            <ClipboardCopy aria-hidden="true" className="size-3.5" /> Copy PR description
          </Button>
        </div>

        <Disclosure title="Preview PR description">
          <pre className="max-h-60 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2.5 font-mono text-[12.5px] text-foreground">
            {delivery.prDescription}
          </pre>
        </Disclosure>
      </div>

      {notice && (
        <p role="status" className="flex items-center gap-1.5 text-[12px] text-success">
          <Check aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{notice}</span>
        </p>
      )}
      {failure && (
        <div role="alert" className="flex flex-col gap-1.5 text-[12px] text-danger">
          <p className="flex flex-wrap items-center gap-1.5">
            <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>
              <InlineCodeText text={failure.message} />
            </span>
          </p>
          {failure.detail && (
            <pre className="max-h-40 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2.5 font-mono text-[12.5px] text-foreground">
              {failure.detail}
            </pre>
          )}
        </div>
      )}
    </Card>
  )
}
