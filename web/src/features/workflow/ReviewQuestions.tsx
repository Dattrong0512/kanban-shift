import { useState, type FormEvent } from 'react'
import { HelpCircle, Scale, Send } from 'lucide-react'
import { Button } from '../../components/Button'
import { Markdown } from '../../components/Markdown'
import type { ReviewAnswer, ReviewResult } from '../../lib/workflow'

interface Props {
  review: ReviewResult
  busy: boolean
  formId?: string
  primarySubmit?: boolean
  onAnswer: (answers: ReviewAnswer[]) => Promise<boolean>
}

/**
 * D11: questions only the user can answer — a reviewer question, or the implementer and reviewer disagreeing on a finding.
 * Every question needs an answer; the planner/implementer and the next review both receive them as the user's decisions.
 */
export function ReviewQuestions({ review, busy, formId, primarySubmit = true, onAnswer }: Props) {
  const [answers, setAnswers] = useState<Record<string, string>>({})
  const missing = review.questions.some((q) => !(answers[q.id] ?? '').trim())

  const submit = async (e: FormEvent) => {
    e.preventDefault()

    if (missing) {
      return
    }

    await onAnswer(review.questions.map((q) => ({ findingId: q.id, answer: (answers[q.id] ?? '').trim() })))
  }

  return (
    <form id={formId} onSubmit={(e) => void submit(e)} aria-label="Review questions" className="flex flex-col gap-2.5">
      <p className="text-[13px] font-medium text-foreground">
        {review.kind === 'plan' ? 'Plan review' : 'Code review'} needs your answer
      </p>
      {review.questions.map((q) => {
        const Icon = q.kind === 'disagreement' ? Scale : HelpCircle
        const id = `answer-${q.id}`
        return (
          <div key={q.id} className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3 text-[13px]">
            <p className="flex items-center gap-1.5 font-medium text-foreground">
              <Icon aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>{q.kind === 'disagreement' ? 'Agents disagree' : 'Question'}</span>
              <span className="font-mono text-[12.5px] font-normal text-muted-foreground">{q.id}</span>
            </p>
            <Markdown text={q.text} className="text-[13px]" />
            <label htmlFor={id} className="sr-only">
              Answer to {q.id}
            </label>
            <textarea
              id={id}
              rows={2}
              value={answers[q.id] ?? ''}
              disabled={busy}
              onChange={(e) => setAnswers((a) => ({ ...a, [q.id]: e.target.value }))}
              placeholder={q.kind === 'disagreement' ? 'Fix it, or accept it as it is (and why)…' : 'Your answer…'}
              className="w-full resize-y rounded-input border border-input bg-card px-2.5 py-1.5 text-[13px] text-foreground placeholder:text-subtle-foreground"
            />
          </div>
        )
      })}
      <div className="flex justify-end pt-1">
        <Button variant={primarySubmit ? 'primary' : 'secondary'} type="submit" disabled={busy || missing}>
          <Send aria-hidden="true" className="size-3.5" /> Answer
        </Button>
      </div>
    </form>
  )
}
