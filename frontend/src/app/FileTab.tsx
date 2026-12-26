import { useCallback, useEffect, useState } from 'react'
import { useRealtime, useRealtimeEvents } from '../lib/realtime'
import { CalmError } from '../shared/ui/CalmError'
import { CommentForm } from '../features/comments/CommentForm'
import { CommentThread } from '../features/comments/CommentThread'
import type { CommentSide, ReviewComment } from '../features/comments/commentsApi'
import { useComments } from '../features/comments/useComments'
import { DiffEditor } from '../features/editor/DiffEditor'
import { FileEditor } from '../features/editor/FileEditor'
import type { GitCheckout } from '../features/git/checkoutApi'
import { checkoutDiffKey, useCheckoutList } from '../features/git/checkoutStore'
import { canLoadPaths, loadOmittedFileContent, loadTicketChanges, useWorkspaceChanges } from '../features/git/diffStore'
import type { PaneTab } from '../features/panes/paneTree'

type OpenFileTab = Extract<PaneTab, { kind: 'file' | 'diff' }>

/** A file of a checkout: plain, or next to its older version with the review comments on its lines. */
export function FileTab({ tab, projectId }: { tab: OpenFileTab; projectId: string }) {
  const { list, error } = useCheckoutList(projectId)
  const checkout = list?.find((c) => c.id === tab.checkoutId)

  if (!checkout) {
    return (
      <p className="p-4 text-ui text-muted-foreground">
        {error ?? (list ? 'This file belongs to a workspace that is gone. Close this tab.' : 'Loading file…')}
      </p>
    )
  }

  return tab.kind === 'file' ? (
    <FileEditor projectId={projectId} checkoutId={checkout.id} path={tab.path} />
  ) : (
    <FileDiff projectId={projectId} checkout={checkout} path={tab.path} against={tab.against} />
  )
}

function FileDiff({ projectId, checkout, path, against }: {
  projectId: string
  checkout: GitCheckout
  path: string
  against: 'head' | 'base'
}) {
  const viewKey = checkoutDiffKey(projectId, checkout, against === 'base' ? 'base' : 'current')
  const { changes, files, loading, error, loadingPaths } = useWorkspaceChanges(viewKey)
  const file = files.find((f) => f.path === path)
  const omitted = Boolean(file?.contentOmitted && canLoadPaths(viewKey))
  const review = useComments(checkout.ticketId)
  const { reload } = review
  const [target, setTarget] = useState<{ side: CommentSide; line: number } | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  useEffect(() => {
    void loadTicketChanges(viewKey)
  }, [viewKey])

  useEffect(() => {
    if (omitted) {
      void loadOmittedFileContent(viewKey, path)
    }
  }, [omitted, viewKey, path])

  // The lines of the comments move with the file.
  useRealtimeEvents(useRealtime(), ['GitChanged'], projectId, useCallback(() => void reload(), [reload]))

  const startComment = ({ side, line }: { side: CommentSide; line: number }) => {
    // The server knows the old side as the last commit.
    if (side === 'old' && against === 'base') {
      setNotice('Comment on the new side here, or open the diff against the last commit.')
      return
    }

    setNotice(null)
    setTarget({ side, line })
  }

  if (!changes || (omitted && loadingPaths.has(path))) {
    return error && !loading ? (
      <div className="p-4">
        <CalmError message={error} actionLabel="Retry" onAction={() => void loadTicketChanges(viewKey)} />
      </div>
    ) : (
      <p className="p-4 text-ui text-muted-foreground">Loading diff…</p>
    )
  }

  if (file && file.newContent === null && file.status === 'deleted') {
    return <p className="p-4 text-ui text-muted-foreground">{path} was deleted. The Changes tab shows its old lines.</p>
  }

  const comments = review.comments.filter((comment) => comment.path === path)

  return (
    <div className="flex min-h-0 min-w-0 flex-1 flex-col">
      <DiffEditor
        projectId={projectId}
        checkoutId={checkout.id}
        path={path}
        originalContent={file ? (file.oldContent ?? '') : null}
        comments={comments}
        onStartComment={checkout.ticketId ? startComment : undefined}
      />
      {(target || notice || comments.length > 0) && (
        <section aria-label={`Comments on ${path}`} className="flex max-h-[45%] shrink-0 flex-col gap-2 overflow-y-auto border-t border-border bg-surface p-3">
          {notice && <p role="status" className="text-meta text-muted-foreground">{notice}</p>}
          {target && (
            <CommentForm
              key={`${target.side}:${target.line}`}
              path={path}
              side={target.side}
              line={target.line}
              autoFocus
              onCancel={() => setTarget(null)}
              onSubmit={async (body) => {
                await review.add({ path, side: target.side, line: target.line, endLine: target.line, body })
                setTarget(null)
              }}
            />
          )}
          {comments.map((comment: ReviewComment) => (
            <CommentThread
              key={comment.id}
              comment={comment}
              onEdit={review.edit}
              onSetState={review.setCommentState}
              onDelete={review.remove}
              onFixWithAi={async (one) => {
                const { outcome } = await review.send([one.id])
                setNotice(outcome === 'sent' ? 'Sent to the agent.' : outcome === 'queued' ? 'Queued for the agent.' : 'Choose in the chat how to go on.')
              }}
            />
          ))}
        </section>
      )}
    </div>
  )
}
