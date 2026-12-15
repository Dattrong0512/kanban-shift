import { useState, type FormEvent } from 'react'
import { HelpCircle, Scale, Send } from 'lucide-react'
import { Markdown } from '../../components/Markdown'
import type { ReviewAnswer, ReviewResult } from '../../lib/workflow'

interface Props {
  review: ReviewResult
  busy: boolean
  onAnswer: (answers: ReviewAnswer[]) => Promise<boolean>
}

/**
 * D11: questions only the user can answer — a reviewer question, or the implementer and reviewer disagreeing on a finding.
 * Every question needs an answer; the planner/implementer and the next review both receive them as the user's decisions.
 */
export function ReviewQuestions({ review, busy, onAnswer }: Props) {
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
    <form onSubmit={(e) => void submit(e)} aria-label="Review questions" className="flex flex-col gap-2 border-b border-border p-3">
      <h3 className="text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">
        {review.kind === 'plan' ? 'Plan review' : 'Code review'} needs your answer
      </h3>
      {review.questions.map((q) => {
        const Icon = q.kind === 'disagreement' ? Scale : HelpCircle
        const id = `answer-${q.id}`
        return (
          <div key={q.id} className="flex flex-col gap-1 rounded-card border border-border p-2 text-[12px]">
            <p className="flex items-center gap-1.5 font-semibold">
              <Icon aria-hidden="true" className="size-3.5 text-warning" />
              {q.kind === 'disagreement' ? 'Agents disagree' : 'Question'}
              <span className="font-mono font-normal text-muted-foreground">{q.id}</span>
            </p>
            <Markdown text={q.text} />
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
              className="w-full resize-y rounded-card border border-input bg-background px-2 py-1.5 text-[13px] placeholder:text-muted-foreground"
            />
          </div>
        )
      })}
      <div>
        <button
          type="submit"
          disabled={busy || missing}
          className="inline-flex items-center gap-1.5 rounded-badge bg-primary px-2.5 py-1 text-[13px] font-medium text-primary-foreground disabled:opacity-50"
        >
          <Send aria-hidden="true" className="size-3.5" /> Send answers
        </button>
      </div>
    </form>
  )
}
