import { useCallback, useState } from 'react'
import { ChevronDown, ChevronRight, MessageSquare } from 'lucide-react'
import { CommentList } from '../features/comments/CommentList'
import type { ReviewComment } from '../features/comments/commentsApi'
import { reloadComments, useComments } from '../features/comments/useComments'
import { useRealtime, useRealtimeEvents } from '../lib/realtime'

/** Every review comment of a ticket below its changes: from the user, the AI review and the pull request. */
export function ReviewCommentsPanel({ ticketId, onJumpToLine }: { ticketId: string; onJumpToLine: (comment: ReviewComment) => void }) {
  const { comments, loading, error, reload, edit, setCommentState, remove, send } = useComments(ticketId)
  const [open, setOpen] = useState(false)
  // A review that ended has new findings.
  useRealtimeEvents(
    useRealtime(),
    ['WorkflowChanged'],
    null,
    useCallback(
      (events) => {
        if (!events || events.some((event) => event.ticketId === ticketId)) {
          void reloadComments(ticketId)
        }
      },
      [ticketId],
    ),
  )
  const openCount = comments.filter((comment) => comment.state === 'open').length

  if (comments.length === 0 && !error) {
    return null
  }

  return (
    <section aria-label="Review comments of this ticket" className="flex max-h-[45%] shrink-0 flex-col border-t border-border bg-surface">
      <button
        type="button"
        aria-expanded={open}
        onClick={() => setOpen((prev) => !prev)}
        className="flex h-9 shrink-0 cursor-pointer items-center gap-1.5 px-3 text-left text-ui font-medium text-foreground hover:bg-muted/60"
      >
        {open ? <ChevronDown aria-hidden="true" className="size-3.5" /> : <ChevronRight aria-hidden="true" className="size-3.5" />}
        <MessageSquare aria-hidden="true" className="size-3.5 text-muted-foreground" />
        <span>Comments</span>
        <span className="text-meta font-normal text-muted-foreground">
          {openCount} open of {comments.length}
        </span>
      </button>
      {open && (
        <div className="min-h-0 overflow-y-auto p-3 pt-0">
          <CommentList
            comments={comments}
            loading={loading}
            error={error}
            onRetry={() => void reload()}
            onEdit={edit}
            onSetState={setCommentState}
            onDelete={remove}
            onSend={(ids) => send(ids)}
            onJumpToLine={onJumpToLine}
          />
        </div>
      )}
    </section>
  )
}
