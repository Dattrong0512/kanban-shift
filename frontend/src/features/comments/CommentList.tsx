import { useMemo, useState } from 'react'
import { CheckCircle2, FileCode2, Loader2, MessageSquare, RefreshCw, Send } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { CommentThread } from './CommentThread'
import type { CommentSource, CommentState, ReviewComment, SendCommentsResponse } from './commentsApi'

type SourceFilter = 'all' | CommentSource

const FILTERS: readonly { id: SourceFilter; label: string }[] = [
  { id: 'all', label: 'All' },
  { id: 'user', label: 'User' },
  { id: 'ai', label: 'AI' },
  { id: 'remote', label: 'Remote' },
]

export interface CommentListProps {
  comments: readonly ReviewComment[]
  loading?: boolean
  error?: string | null
  onRetry?: () => void
  onEdit?: (id: string, body: string) => Promise<void> | void
  onSetState?: (id: string, state: CommentState) => Promise<void> | void
  onDelete?: (id: string) => Promise<void> | void
  onSend?: (ids?: string[]) => Promise<SendCommentsResponse>
  onJumpToLine?: (comment: ReviewComment) => void
  className?: string
}

function outcomeMessage(result: SendCommentsResponse): string {
  const noun = result.count === 1 ? 'comment' : 'comments'

  if (result.outcome === 'queued') {
    return `${result.count} ${noun} queued for the agent.`
  }

  if (result.outcome === 'needsDecision') {
    return `Waiting for your choice before sending ${result.count} ${noun}.`
  }

  return `Sent ${result.count} ${noun} to the agent.`
}

export function CommentList({
  comments,
  loading = false,
  error = null,
  onRetry,
  onEdit,
  onSetState,
  onDelete,
  onSend,
  onJumpToLine,
  className,
}: CommentListProps) {
  const [sourceFilter, setSourceFilter] = useState<SourceFilter>('all')
  const [sending, setSending] = useState(false)
  const [sendStatus, setSendStatus] = useState<string | null>(null)
  const [sendError, setSendError] = useState<string | null>(null)

  const openCount = useMemo(
    () => comments.filter((c) => c.state === 'open').length,
    [comments],
  )

  const filtered = useMemo(
    () => (sourceFilter === 'all' ? comments : comments.filter((c) => c.source === sourceFilter)),
    [comments, sourceFilter],
  )

  const grouped = useMemo(() => {
    const map = new Map<string, ReviewComment[]>()

    for (const comment of filtered) {
      const existing = map.get(comment.path)

      if (existing) {
        existing.push(comment)
      } else {
        map.set(comment.path, [comment])
      }
    }

    return [...map.entries()].sort(([a], [b]) => a.localeCompare(b))
  }, [filtered])

  const handleSendAll = async () => {
    if (!onSend || openCount === 0) {
      return
    }

    setSending(true)
    setSendError(null)
    setSendStatus(null)

    try {
      const result = await onSend()
      setSendStatus(outcomeMessage(result))
    } catch (err: unknown) {
      setSendError(apiErrorMessage(err, 'Could not send comments to the agent.'))
    } finally {
      setSending(false)
    }
  }

  const handleFixOne = async (comment: ReviewComment) => {
    if (!onSend) {
      return
    }

    setSendError(null)
    setSendStatus(null)

    try {
      const result = await onSend([comment.id])
      setSendStatus(outcomeMessage(result))
    } catch (err: unknown) {
      setSendError(apiErrorMessage(err, 'Could not send comment to the agent.'))
    }
  }

  return (
    <section aria-label="Review comments" className={`flex min-h-0 flex-col gap-3 ${className ?? ''}`}>
      <header className="flex flex-wrap items-center justify-between gap-2">
        <div role="group" aria-label="Filter comments by source" className="flex flex-wrap items-center gap-1">
          {FILTERS.map((filter) => {
            const active = sourceFilter === filter.id
            return (
              <button
                key={filter.id}
                type="button"
                aria-pressed={active}
                onClick={() => setSourceFilter(filter.id)}
                className={`h-7 cursor-pointer rounded-pill border px-2.5 text-meta font-medium transition-colors duration-150 ${
                  active
                    ? 'border-primary bg-primary text-primary-foreground'
                    : 'border-border bg-card text-muted-foreground hover:bg-muted hover:text-foreground'
                }`}
              >
                {filter.label}
              </button>
            )
          })}
        </div>

        {onSend && (
          <Button
            variant="primary"
            disabled={sending || openCount === 0}
            onClick={() => void handleSendAll()}
            className="h-8 px-3 text-meta"
          >
            {sending ? (
              <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
            ) : (
              <Send aria-hidden="true" className="size-3.5" />
            )}
            <span>Send all to agent ({openCount})</span>
          </Button>
        )}
      </header>

      {sendStatus && (
        <p role="status" className="flex items-center gap-1.5 text-meta text-success">
          <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{sendStatus}</span>
        </p>
      )}

      {sendError && <CalmError message={sendError} />}

      {loading ? (
        <div role="status" className="flex items-center justify-center gap-2 rounded-card border border-border bg-surface p-6 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading comments…</span>
        </div>
      ) : error ? (
        <CalmError
          message={error}
          actionLabel={onRetry ? 'Retry' : undefined}
          actionIcon={onRetry ? RefreshCw : undefined}
          onAction={onRetry}
        />
      ) : comments.length === 0 ? (
        <div className="flex flex-col items-center justify-center gap-2 rounded-card border border-border bg-surface p-6 text-center text-ui text-muted-foreground">
          <MessageSquare aria-hidden="true" className="size-5 text-muted-foreground" />
          <p>No review comments yet.</p>
        </div>
      ) : grouped.length === 0 ? (
        <div className="flex flex-col items-center justify-center gap-2 rounded-card border border-border bg-surface p-6 text-center text-ui text-muted-foreground">
          <MessageSquare aria-hidden="true" className="size-5 text-muted-foreground" />
          <p>No {sourceFilter} comments.</p>
        </div>
      ) : (
        <div className="flex flex-col gap-4">
          {grouped.map(([filePath, items]) => (
            <section key={filePath} aria-label={`Comments for ${filePath || 'no file'}`} className="flex flex-col gap-2">
              <h3 className="flex items-center gap-1.5 text-meta font-semibold text-muted-foreground">
                <FileCode2 aria-hidden="true" className="size-3.5 shrink-0" />
                <code className="truncate font-mono text-code text-foreground">{filePath || 'No file'}</code>
                <span>({items.length})</span>
              </h3>
              <div className="flex flex-col gap-2">
                {items.map((comment) => (
                  <CommentThread
                    key={comment.id}
                    comment={comment}
                    onEdit={onEdit}
                    onSetState={onSetState}
                    onDelete={onDelete}
                    onFixWithAi={onSend ? handleFixOne : undefined}
                    onJumpToLine={onJumpToLine}
                  />
                ))}
              </div>
            </section>
          ))}
        </div>
      )}
    </section>
  )
}
