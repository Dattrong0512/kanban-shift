import { useId, useState } from 'react'
import { Loader2, Save } from 'lucide-react'
import { apiErrorMessage } from '../../../lib/api'
import { Button } from '../../../shared/ui/Button'
import { CalmError } from '../../../shared/ui/CalmError'
import { FIELD_INPUT_CLASS, Field } from '../../../shared/ui/Field'
import { editPullRequest, type EditPullRequestBody } from './prApi'

export interface PrEditFormProps {
  ticketId: string
  checkoutId: string
  initialTitle: string
  initialBody: string
  initialReviewers?: string[]
  initialDraft?: boolean
  initialState?: 'open' | 'closed'
  onSaved?: () => void
  onCancel?: () => void
}

export function PrEditForm({
  ticketId,
  checkoutId,
  initialTitle,
  initialBody,
  initialReviewers = [],
  initialDraft = false,
  initialState = 'open',
  onSaved,
  onCancel,
}: PrEditFormProps) {
  const id = useId()
  const [title, setTitle] = useState(initialTitle)
  const [body, setBody] = useState(initialBody)
  const [reviewersText, setReviewersText] = useState(initialReviewers.join(', '))
  const [draft, setDraft] = useState(initialDraft)
  const [state, setState] = useState<'open' | 'closed'>(initialState)
  const [saving, setSaving] = useState(false)
  const [titleError, setTitleError] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  const handleSubmit = async (event: React.FormEvent) => {
    event.preventDefault()

    const trimmedTitle = title.trim()

    if (!trimmedTitle) {
      setTitleError('Enter a pull request title.')
      return
    }

    const reviewers = reviewersText
      .split(',')
      .map((name) => name.trim())
      .filter((name) => name.length > 0)

    // Only what the user changed is sent, so an edit somebody made on the web meanwhile stays.
    const edit: EditPullRequestBody = {
      ...(trimmedTitle !== initialTitle && { title: trimmedTitle }),
      ...(body !== initialBody && { body }),
      ...(reviewers.join() !== initialReviewers.join() && { reviewers }),
      ...(draft !== initialDraft && { draft }),
      ...(state !== initialState && { state }),
    }

    if (Object.keys(edit).length === 0) {
      onCancel?.()
      return
    }

    setSaving(true)
    setTitleError(null)
    setError(null)

    try {
      await editPullRequest(ticketId, checkoutId, edit)
      onSaved?.()
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not save pull request changes.'))
    } finally {
      setSaving(false)
    }
  }

  return (
    <form onSubmit={(event) => void handleSubmit(event)} className="flex flex-col gap-3 rounded-card border border-border bg-card p-4">
      {error && <CalmError message={error} />}

      <Field id={`${id}-title`} label="Title" error={titleError} required>
        <input
          id={`${id}-title`}
          type="text"
          value={title}
          onChange={(event) => {
            setTitle(event.target.value)

            if (titleError) {
              setTitleError(null)
            }
          }}
          className={FIELD_INPUT_CLASS}
        />
      </Field>

      <Field id={`${id}-body`} label="Description">
        <textarea
          id={`${id}-body`}
          rows={5}
          value={body}
          onChange={(event) => setBody(event.target.value)}
          className="w-full resize-y rounded-input border border-field bg-card px-3 py-2 text-ui text-foreground placeholder:text-muted-foreground"
        />
      </Field>

      <Field id={`${id}-reviewers`} label="Reviewers" hint="Comma-separated usernames.">
        <input
          id={`${id}-reviewers`}
          type="text"
          value={reviewersText}
          onChange={(event) => setReviewersText(event.target.value)}
          placeholder="alice, bob"
          className={FIELD_INPUT_CLASS}
        />
      </Field>

      <div className="flex flex-wrap items-center gap-4">
        <label className="inline-flex cursor-pointer items-center gap-2 text-ui text-foreground">
          <input
            type="checkbox"
            checked={draft}
            onChange={(event) => setDraft(event.target.checked)}
          />
          <span>Mark as draft</span>
        </label>

        <Field id={`${id}-state`} label="State" className="min-w-36">
          <select
            id={`${id}-state`}
            value={state}
            onChange={(event) => setState(event.target.value as 'open' | 'closed')}
            className={FIELD_INPUT_CLASS}
          >
            <option value="open">Open</option>
            <option value="closed">Closed</option>
          </select>
        </Field>
      </div>

      <div className="flex items-center justify-end gap-2 pt-1">
        {onCancel && (
          <Button variant="secondary" disabled={saving} onClick={onCancel}>
            Cancel
          </Button>
        )}
        <Button type="submit" variant="primary" disabled={saving}>
          {saving ? (
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          ) : (
            <Save aria-hidden="true" className="size-4" />
          )}
          <span>{saving ? 'Saving…' : 'Save changes'}</span>
        </Button>
      </div>
    </form>
  )
}
