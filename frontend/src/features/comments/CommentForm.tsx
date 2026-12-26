import { useId, useState } from 'react'
import { Loader2, Send } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { Field } from '../../shared/ui/Field'
import type { CommentSide } from './commentsApi'

export interface CommentFormProps {
  path?: string
  side?: CommentSide
  line?: number
  endLine?: number
  initialBody?: string
  submitLabel?: string
  onSubmit: (body: string) => Promise<void> | void
  onCancel?: () => void
  autoFocus?: boolean
}

export function CommentForm({
  path,
  side,
  line,
  endLine,
  initialBody = '',
  submitLabel = 'Add comment',
  onSubmit,
  onCancel,
  autoFocus = false,
}: CommentFormProps) {
  const id = useId()
  const [body, setBody] = useState(initialBody)
  const [submitting, setSubmitting] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const submit = async () => {
    const trimmed = body.trim()

    if (!trimmed) {
      setError('Enter a comment before saving.')
      return
    }

    setSubmitting(true)
    setError(null)

    try {
      await onSubmit(trimmed)
      setBody('')
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not save comment.'))
    } finally {
      setSubmitting(false)
    }
  }

  const lineLabel =
    line !== undefined ? (endLine !== undefined && endLine > line ? `lines ${line}–${endLine}` : `line ${line}`) : null

  return (
    <form
      onSubmit={(event) => {
        event.preventDefault()
        void submit()
      }}
      className="flex flex-col gap-2 rounded-card border border-border bg-card p-3"
    >
      {path && (
        <div className="flex flex-wrap items-center gap-1.5 text-meta text-muted-foreground">
          <code className="font-mono text-code text-foreground">{path}</code>
          {lineLabel && (
            <span>
              · {lineLabel}
              {side ? ` (${side === 'old' ? 'removed' : 'added'})` : ''}
            </span>
          )}
        </div>
      )}

      <Field id={id} label="Comment" error={error}>
        <textarea
          id={id}
          autoFocus={autoFocus}
          rows={3}
          value={body}
          onChange={(event) => {
            setBody(event.target.value)

            if (error) {
              setError(null)
            }
          }}
          onKeyDown={(event) => {
            if ((event.ctrlKey || event.metaKey) && event.key === 'Enter') {
              event.preventDefault()
              void submit()
            }
          }}
          placeholder="Write a review comment…"
          className="w-full resize-y rounded-input border border-input bg-background px-3 py-2 text-ui text-foreground placeholder:text-muted-foreground"
        />
      </Field>

      <div className="flex items-center justify-end gap-2">
        {onCancel && (
          <Button variant="ghost" disabled={submitting} onClick={onCancel} className="h-8 px-3 text-meta">
            Cancel
          </Button>
        )}
        <Button type="submit" variant="primary" disabled={submitting} className="h-8 px-3 text-meta">
          {submitting ? (
            <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
          ) : (
            <Send aria-hidden="true" className="size-3.5" />
          )}
          <span>{submitting ? 'Saving…' : submitLabel}</span>
        </Button>
      </div>
    </form>
  )
}
