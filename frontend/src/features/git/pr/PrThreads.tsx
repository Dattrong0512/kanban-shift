import { useCallback, useEffect, useState } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  ExternalLink,
  Loader2,
  MessageSquare,
  RefreshCw,
  RotateCcw,
  Send,
  Sparkles,
} from 'lucide-react'
import { apiErrorMessage } from '../../../lib/api'
import { Button } from '../../../shared/ui/Button'
import { CalmError } from '../../../shared/ui/CalmError'
import { Chip } from '../../../shared/ui/Chip'
import { Markdown } from '../../../shared/ui/Markdown'
import { listComments, sendComments, updateComment } from '../../comments/commentsApi'
import { reloadComments } from '../../comments/useComments'
import { listPrThreads, replyPrThread, resolvePrThread, type PrThread } from './prApi'

function isSafeHttpsUrl(raw: string | null): raw is string {
  if (!raw) {
    return false
  }

  try {
    return new URL(raw).protocol === 'https:'
  } catch {
    return false
  }
}

export interface PrThreadsProps {
  ticketId: string
  checkoutId: string
  /** Opens the file a thread is about. */
  onOpenFile?: (path: string) => void
  className?: string
}

export function PrThreads({ ticketId, checkoutId, onOpenFile, className }: PrThreadsProps) {
  const [threads, setThreads] = useState<PrThread[]>([])
  const [resolvedKey, setResolvedKey] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [replyDrafts, setReplyDrafts] = useState<Record<string, string>>({})
  const [busyThreadId, setBusyThreadId] = useState<string | null>(null)

  const [notice, setNotice] = useState<string | null>(null)

  const key = `${ticketId}:${checkoutId}`

  const reload = useCallback(async () => {
    try {
      const response = await listPrThreads(ticketId, checkoutId)
      setThreads(response.threads)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load review threads.'))
    } finally {
      setResolvedKey(key)
    }
  }, [checkoutId, key, ticketId])

  useEffect(() => {
    const controller = new AbortController()

    void listPrThreads(ticketId, checkoutId, controller.signal)
      .then((response) => {
        if (!controller.signal.aborted) {
          setThreads(response.threads)
          setError(null)
          setResolvedKey(key)
          // The server put the threads into the comments of the ticket.
          void reloadComments(ticketId)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load review threads.'))
          setResolvedKey(key)
        }
      })

    return () => controller.abort()
  }, [checkoutId, key, ticketId])

  const handleReply = async (threadId: string) => {
    const body = (replyDrafts[threadId] ?? '').trim()

    if (!body) {
      return
    }

    setBusyThreadId(threadId)
    setError(null)

    try {
      await replyPrThread(ticketId, checkoutId, threadId, body)
      setReplyDrafts((prev) => ({ ...prev, [threadId]: '' }))
      await reload()
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not post reply.'))
    } finally {
      setBusyThreadId(null)
    }
  }

  const handleResolveToggle = async (thread: PrThread) => {
    setBusyThreadId(thread.id)
    setError(null)

    try {
      await resolvePrThread(ticketId, checkoutId, thread.id, !thread.resolved)
      await reload()
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not update thread state.'))
    } finally {
      setBusyThreadId(null)
    }
  }

  const handleFix = async (threadId: string) => {
    setBusyThreadId(threadId)
    setError(null)
    setNotice(null)

    try {
      const { comments } = await listComments(ticketId)
      const comment = comments.find((one) => one.remote?.threadId === threadId)

      if (!comment) {
        setError('This thread is not in the comments of the ticket yet. Refresh the threads.')
        return
      }

      if (comment.state === 'sent') {
        await updateComment(ticketId, comment.id, { state: 'open' })
      }

      const { outcome } = await sendComments(ticketId, { ids: [comment.id] })
      setNotice(outcome === 'sent' ? 'Sent to the agent.' : outcome === 'queued' ? 'Queued for the agent.' : 'Choose in the chat how to go on.')
      void reloadComments(ticketId)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not send the thread to the agent.'))
    } finally {
      setBusyThreadId(null)
    }
  }

  const loading = resolvedKey !== key

  return (
    <section aria-label="Pull request review threads" className={`flex flex-col gap-3 ${className ?? ''}`}>
      <header className="flex items-center justify-between gap-2">
        <h3 className="flex items-center gap-1.5 text-ui font-semibold text-foreground">
          <MessageSquare aria-hidden="true" className="size-4 text-primary" />
          <span>Review threads</span>
        </h3>
        <Button variant="ghost" aria-label="Refresh threads" onClick={() => void reload()} className="h-7 px-2 text-meta">
          <RefreshCw aria-hidden="true" className="size-3.5" />
          <span>Refresh</span>
        </Button>
      </header>

      {error && (
        <CalmError
          message={error}
          actionLabel="Retry"
          actionIcon={RefreshCw}
          onAction={() => void reload()}
        />
      )}

      {notice && <p role="status" className="text-meta text-success">{notice}</p>}

      {loading ? (
        <div role="status" className="flex items-center gap-2 rounded-card border border-border bg-surface p-4 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading threads…</span>
        </div>
      ) : threads.length === 0 && !error ? (
        <p className="rounded-card border border-border bg-surface p-4 text-center text-ui text-muted-foreground">
          No review threads yet.
        </p>
      ) : (
        <div className="flex flex-col gap-3">
          {threads.map((thread) => {
            const busy = busyThreadId === thread.id
            const draft = replyDrafts[thread.id] ?? ''
            const safeUrl = isSafeHttpsUrl(thread.url) ? thread.url : null

            return (
              <article key={thread.id} className="flex flex-col gap-2 rounded-card border border-border bg-card p-3">
                <header className="flex flex-wrap items-center justify-between gap-2">
                  <div className="flex flex-wrap items-center gap-2">
                    {onOpenFile && !thread.outdated ? (
                      <button
                        type="button"
                        onClick={() => onOpenFile(thread.path)}
                        className="cursor-pointer font-mono text-code text-link hover:underline"
                      >
                        {thread.path}:{thread.line}
                      </button>
                    ) : (
                      <code className="font-mono text-code text-foreground">
                        {thread.path}:{thread.line}
                      </code>
                    )}
                    {thread.resolved && (
                      <Chip tone="success" icon={CheckCircle2}>
                        Resolved
                      </Chip>
                    )}
                    {thread.outdated && (
                      <Chip tone="warning" icon={AlertTriangle}>
                        Outdated
                      </Chip>
                    )}
                  </div>

                  <div className="flex items-center gap-2">
                    {!thread.resolved && (
                      <Button variant="ghost" disabled={busy} onClick={() => void handleFix(thread.id)} className="h-7 px-2 text-meta">
                        <Sparkles aria-hidden="true" className="size-3.5 text-primary" />
                        <span>Fix with AI</span>
                      </Button>
                    )}
                    <Button
                      variant="ghost"
                      disabled={busy}
                      onClick={() => void handleResolveToggle(thread)}
                      className="h-7 px-2 text-meta"
                    >
                      {thread.resolved ? (
                        <>
                          <RotateCcw aria-hidden="true" className="size-3.5" />
                          <span>Unresolve</span>
                        </>
                      ) : (
                        <>
                          <CheckCircle2 aria-hidden="true" className="size-3.5" />
                          <span>Resolve</span>
                        </>
                      )}
                    </Button>
                    {safeUrl && (
                      <a
                        href={safeUrl}
                        target="_blank"
                        rel="noreferrer noopener"
                        aria-label="Open thread"
                        className="inline-flex items-center gap-1 text-meta text-link hover:underline"
                      >
                        <span>Open</span>
                        <ExternalLink aria-hidden="true" className="size-3" />
                      </a>
                    )}
                  </div>
                </header>

                <ul className="flex flex-col divide-y divide-border/70">
                  {thread.comments.map((comment) => (
                    <li key={comment.id} className="flex flex-col gap-1 py-2 first:pt-0 last:pb-0">
                      <span className="text-meta font-semibold text-foreground">{comment.author}</span>
                      <div className="text-ui">
                        <Markdown text={comment.body} />
                      </div>
                    </li>
                  ))}
                </ul>

                <form
                  onSubmit={(event) => {
                    event.preventDefault()
                    void handleReply(thread.id)
                  }}
                  className="flex items-center gap-2 border-t border-border pt-2"
                >
                  <input
                    type="text"
                    value={draft}
                    disabled={busy}
                    onChange={(event) =>
                      setReplyDrafts((prev) => ({ ...prev, [thread.id]: event.target.value }))
                    }
                    placeholder="Write a reply…"
                    aria-label={`Reply to thread on ${thread.path}:${thread.line}`}
                    className="h-8 min-w-0 flex-1 rounded-input border border-field bg-background px-2.5 text-ui text-foreground placeholder:text-muted-foreground"
                  />
                  <Button
                    type="submit"
                    variant="secondary"
                    disabled={busy || !draft.trim()}
                    className="h-8 px-3 text-meta"
                  >
                    <Send aria-hidden="true" className="size-3.5" />
                    <span>Reply</span>
                  </Button>
                </form>
              </article>
            )
          })}
        </div>
      )}
    </section>
  )
}
