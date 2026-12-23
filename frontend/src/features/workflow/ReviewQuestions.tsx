import { useState, type FormEvent } from 'react'
import { HelpCircle, Scale, Send } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Markdown } from '../../shared/ui/Markdown'
import type { AnswerTarget, ReviewAnswer, ReviewResult } from './workflowApi'

interface Props {
  review: ReviewResult
  busy: boolean
  formId?: string
  primarySubmit?: boolean
  onAnswer: (answers: ReviewAnswer[], target?: AnswerTarget) => Promise<boolean>
}

// Keep in-progress decisions across tab changes, scoped by immutable review ID.
const drafts = new Map<string, Record<string, ReviewAnswer>>()

export function ReviewQuestions({ review, busy, formId, primarySubmit = true, onAnswer }: Props) {
  const [answers, setAnswers] = useState<Record<string, ReviewAnswer>>(() => drafts.get(review.id) ?? {})
  const update = (item: ReviewAnswer) => {
    const next = { ...answers, [item.findingId]: item }
    drafts.set(review.id, next)
    setAnswers(next)
  }
  const missing = review.questions.some((q) => {
    const value = answers[q.id]
    const ids = value?.optionIds ?? []
    const count = ids.length + (value?.answer.trim() ? 1 : 0)
    if (q.options?.some((o) => o.exclusive && ids.includes(o.id))) {
      return count !== 1
    }
    return !count || (q.format === 'multiple' && (count < (q.minChoices ?? 1) || count > (q.maxChoices ?? Infinity)))
  })

  const submit = async (e: FormEvent) => {
    e.preventDefault()
    if (missing || busy) {
      return
    }
    const ready = review.questions.flatMap((q) => answers[q.id] ?? [])
    const accepted = review.kind === 'plan' && review.planVersion != null
      ? await onAnswer(ready, { ticketVersion: review.ticketVersion, revision: review.revision, planVersion: review.planVersion, reviewId: review.id })
      : await onAnswer(ready)
    if (accepted) {
      drafts.delete(review.id)
    }
  }

  return (
    <form id={formId} onSubmit={(e) => void submit(e)} aria-label="Review questions" className="flex flex-col gap-2.5">
      <p className="text-ui font-medium text-foreground">
        {review.kind === 'plan' ? 'Plan review' : 'Code review'} needs your answer
      </p>
      {review.questions.map((q) => {
        const options = q.options ?? []
        const value = answers[q.id] ?? { findingId: q.id, answer: '', optionIds: options.length ? [] : undefined }
        const ids = value.optionIds ?? []
        const choose = (choice: string) => {
          if (q.format !== 'multiple') {
            update({ ...value, answer: '', optionIds: choice ? [choice] : [] })
            return
          }
          const exclusive = options.some((o) => o.id === choice && o.exclusive)
          const kept = ids.filter((x) => !options.some((o) => o.id === x && o.exclusive))
          update({ ...value, answer: exclusive ? '' : value.answer, optionIds: ids.includes(choice)
            ? ids.filter((x) => x !== choice) : exclusive ? [choice] : [...kept, choice] })
        }
        const Icon = q.kind === 'disagreement' ? Scale : HelpCircle
        const id = `answer-${q.id}`
        return (
          <div key={q.id} className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3 text-ui">
            <p className="flex items-center gap-1.5 font-medium text-foreground">
              <Icon aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>{q.kind === 'disagreement' ? 'Agents disagree' : 'Question'}</span>
              <span className="font-mono text-code font-normal text-muted-foreground">{q.id}</span>
            </p>
            <Markdown text={q.text} className="text-ui" />
            {review.kind === 'plan' && !formId && (
              <button type="button" className="self-start text-meta text-link" onClick={() => {
                window.dispatchEvent(new CustomEvent('kanbanshift:ask-plan', { detail: { reviewId: review.id, question: q } }))
              }}>Ask about this</button>
            )}
            {q.rationale && <p className="text-meta text-muted-foreground">{q.rationale}</p>}
            {q.format === 'select' ? (
              <select aria-label={q.text} value={ids[0] ?? ''} disabled={busy} onChange={(e) => choose(e.target.value)}
                className="rounded-input border border-input bg-card p-2">
                <option value="">Choose an answer</option>
                {options.map((o) => <option key={o.id} value={o.id}>{o.label}{o.recommended ? ' (recommended)' : ''}</option>)}
              </select>
            ) : options.map((o) => (
              <label key={o.id} className="flex items-baseline gap-2">
                <input name={id} type={q.format === 'multiple' ? 'checkbox' : 'radio'} disabled={busy}
                  checked={ids.includes(o.id)} onChange={() => choose(o.id)} />
                <span>{o.label}{o.recommended && ' (recommended)'}
                  {o.detail && <span className="block text-meta text-muted-foreground">{o.detail}</span>}
                </span>
              </label>
            ))}
            {(!options.length || q.allowOther) && <>
            <label htmlFor={id} className="sr-only">
              Answer to {q.id}
            </label>
            <textarea
              id={id}
              rows={2}
              value={value.answer}
              disabled={busy}
              onChange={(e) => update({
                ...value,
                answer: e.target.value,
                optionIds: q.format === 'multiple' ? ids.filter((x) => !options.some((o) => o.id === x && o.exclusive)) : options.length ? [] : undefined,
              })}
              placeholder={options.length ? 'Other…' : q.kind === 'disagreement' ? 'Fix it, or accept it as it is (and why)…' : 'Your answer…'}
              className="w-full resize-y rounded-input border border-input bg-card px-2.5 py-1.5 text-ui text-foreground placeholder:text-muted-foreground"
            />
            </>}
          </div>
        )
      })}
      <div className="flex justify-end pt-1">
        <Button variant={primarySubmit ? 'primary' : 'secondary'} type="submit" disabled={busy || missing}>
          <Send aria-hidden="true" className="size-3.5" /> {review.kind === 'plan' && review.planVersion != null ? 'Answer & implement' : 'Answer'}
        </Button>
      </div>
    </form>
  )
}
