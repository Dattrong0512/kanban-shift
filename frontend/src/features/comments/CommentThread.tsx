import { useState } from 'react'
import {
  AlertTriangle,
  Bot,
  CheckCircle2,
  CircleDot,
  ExternalLink,
  GitPullRequest,
  Pencil,
  RotateCcw,
  Send,
  Sparkles,
  Trash2,
  User,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { Markdown } from '../../shared/ui/Markdown'
import { CommentForm } from './CommentForm'
import type { CommentSource, CommentState, ReviewComment } from './commentsApi'

export interface CommentThreadProps {
  comment: ReviewComment
  onEdit?: (id: string, body: string) => Promise<void> | void
  onSetState?: (id: string, state: CommentState) => Promise<void> | void
  onDelete?: (id: string) => Promise<void> | void
  onFixWithAi?: (comment: ReviewComment) => Promise<void> | void
  onJumpToLine?: (comment: ReviewComment) => void
}

function sourceMeta(source: CommentSource): { label: string; icon: typeof User; tone: ChipTone } {
  switch (source) {
    case 'ai':
      return { label: 'AI', icon: Bot, tone: 'running' }
    case 'remote':
      return { label: 'Remote', icon: GitPullRequest, tone: 'primary' }
    default:
      return { label: 'User', icon: User, tone: 'neutral' }
  }
}

function stateMeta(state: CommentState): { label: string; icon: typeof CircleDot; tone: ChipTone } {
  switch (state) {
    case 'sent':
      return { label: 'Sent', icon: Send, tone: 'running' }
    case 'resolved':
      return { label: 'Resolved', icon: CheckCircle2, tone: 'success' }
    default:
      return { label: 'Open', icon: CircleDot, tone: 'warning' }
  }
}

function isSafeExternalUrl(raw: string | null | undefined): raw is string {
  if (!raw) {
    return false
  }

  try {
    const parsed = new URL(raw)
    return parsed.protocol === 'https:' || parsed.protocol === 'http:'
  } catch {
    return false
  }
}

export function CommentThread({
  comment,
  onEdit,
  onSetState,
  onDelete,
  onFixWithAi,
  onJumpToLine,
}: CommentThreadProps) {
  const [editing, setEditing] = useState(false)
  const [busy, setBusy] = useState(false)

  const source = sourceMeta(comment.source)
  const state = stateMeta(comment.state)
  const lineRange = comment.endLine > comment.line ? `L${comment.line}–${comment.endLine}` : `L${comment.line}`
  const safeRemoteUrl = comment.remote && isSafeExternalUrl(comment.remote.url) ? comment.remote.url : null

  const runAction = async (fn: () => Promise<void> | void) => {
    setBusy(true)

    try {
      await fn()
    } finally {
      setBusy(false)
    }
  }

  return (
    <article
      aria-label={`Comment by ${comment.author} on ${comment.path} ${lineRange}`}
      className="flex flex-col gap-2 rounded-card border border-border bg-card p-3"
    >
      <header className="flex flex-wrap items-center justify-between gap-2">
        <div className="flex flex-wrap items-center gap-1.5">
          <span className="text-ui font-semibold text-foreground">{comment.author}</span>
          <Chip tone={source.tone} icon={source.icon}>
            {source.label}
          </Chip>
          <Chip tone={state.tone} icon={state.icon}>
            {state.label}
          </Chip>
          {comment.outdated && (
            <Chip tone="warning" icon={AlertTriangle}>
              Outdated
            </Chip>
          )}
        </div>

        <div className="flex items-center gap-2 text-meta text-muted-foreground">
          {onJumpToLine ? (
            <button
              type="button"
              onClick={() => onJumpToLine(comment)}
              className="cursor-pointer font-mono text-code text-link underline-offset-2 hover:underline"
            >
              {lineRange}
            </button>
          ) : (
            <code className="font-mono text-code text-muted-foreground">{lineRange}</code>
          )}
          {safeRemoteUrl && (
            <a
              href={safeRemoteUrl}
              target="_blank"
              rel="noreferrer noopener"
              aria-label="Open remote comment"
              className="inline-flex items-center gap-1 text-link hover:underline"
            >
              <span>Remote</span>
              <ExternalLink aria-hidden="true" className="size-3" />
            </a>
          )}
        </div>
      </header>

      {comment.snippet && (
        <pre className="overflow-x-auto rounded-control border border-border bg-surface px-2.5 py-1.5 font-mono text-code text-muted-foreground">
          {comment.snippet}
        </pre>
      )}

      {editing ? (
        <CommentForm
          initialBody={comment.body}
          submitLabel="Save"
          autoFocus
          onCancel={() => setEditing(false)}
          onSubmit={async (nextBody) => {
            await onEdit?.(comment.id, nextBody)
            setEditing(false)
          }}
        />
      ) : (
        <div className="text-ui">
          <Markdown text={comment.body} />
        </div>
      )}

      {!editing && (
        <footer className="flex flex-wrap items-center gap-1.5 pt-1">
          {onFixWithAi && comment.state !== 'resolved' && (
            <Button
              variant="secondary"
              disabled={busy}
              onClick={() => void runAction(() => onFixWithAi(comment))}
              className="h-7 px-2.5 text-meta"
            >
              <Sparkles aria-hidden="true" className="size-3.5 text-primary" />
              <span>Fix with AI</span>
            </Button>
          )}
          {/* A thread of the pull request is resolved in the Pull request tab, where the host learns about it too. */}
          {onSetState && comment.source !== 'remote' && (
            <Button
              variant="ghost"
              disabled={busy}
              onClick={() =>
                void runAction(() => onSetState(comment.id, comment.state === 'resolved' ? 'open' : 'resolved'))
              }
              className="h-7 px-2 text-meta"
            >
              {comment.state === 'resolved' ? (
                <>
                  <RotateCcw aria-hidden="true" className="size-3.5" />
                  <span>Reopen</span>
                </>
              ) : (
                <>
                  <CheckCircle2 aria-hidden="true" className="size-3.5" />
                  <span>Resolve</span>
                </>
              )}
            </Button>
          )}
          {onEdit && comment.source === 'user' && (
            <Button
              variant="ghost"
              disabled={busy}
              onClick={() => setEditing(true)}
              aria-label="Edit comment"
              className="h-7 px-2 text-meta"
            >
              <Pencil aria-hidden="true" className="size-3.5" />
              <span>Edit</span>
            </Button>
          )}
          {onDelete && comment.source !== 'remote' && (
            <Button
              variant="ghost"
              disabled={busy}
              onClick={() => void runAction(() => onDelete(comment.id))}
              aria-label="Delete comment"
              className="h-7 px-2 text-meta text-danger hover:text-danger"
            >
              <Trash2 aria-hidden="true" className="size-3.5" />
              <span>Delete</span>
            </Button>
          )}
        </footer>
      )}
    </article>
  )
}
