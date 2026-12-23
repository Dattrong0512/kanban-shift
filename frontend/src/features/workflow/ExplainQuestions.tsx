import { useState } from 'react'
import { ArrowRight, CheckCircle2, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import type { ExplainResult } from './workflowApi'

interface Props {
  explain: ExplainResult
  busy: boolean
  error: string | null
  /** Resolves to false when the ticket did not move. */
  onMoveToPlan: (answers?: string) => Promise<boolean>
}

// Keep half-written answers while the pane is closed, scoped by the immutable Explain id.
const drafts = new Map<string, Record<number, string>>()

/** D16: Explain never moves on by itself. Answers to its questions go to the plan with the same click. */
export function ExplainQuestions({ explain, busy, error, onMoveToPlan }: Props) {
  const [answers, setAnswers] = useState<Record<number, string>>(() => drafts.get(explain.id) ?? {})
  const count = explain.questions.length

  const update = (index: number, answer: string) => {
    const next = { ...answers, [index]: answer }
    drafts.set(explain.id, next)
    setAnswers(next)
  }

  const move = async () => {
    const text = explain.questions
      .map((question, index) => ({ question, answer: answers[index]?.trim() ?? '' }))
      .filter((item) => item.answer.length > 0)
      .map((item) => `${item.question}\n${item.answer}`)
      .join('\n\n')

    if (await onMoveToPlan(text || undefined)) {
      drafts.delete(explain.id)
    }
  }

  return (
    <section aria-label="Move to Plan" className="flex flex-col gap-4">
      <header className="flex flex-col gap-1">
        <h3 className="flex items-center gap-2 text-heading font-semibold leading-snug text-foreground">
          <CheckCircle2 aria-hidden="true" className="size-5 shrink-0 text-success" /> Explain is ready
        </h3>
        <p className="text-ui text-muted-foreground">
          {count > 0
            ? `${count} open ${count === 1 ? 'question' : 'questions'}. Your answers go to the plan.`
            : 'Move the ticket to Plan when you are ready.'}
        </p>
      </header>
      {count > 0 && (
        <ol aria-label="Explain questions" className="flex flex-col gap-4">
          {explain.questions.map((question, index) => {
            const id = `explain-answer-${explain.id}-${index}`
            return (
              <li key={question} className="flex flex-col gap-1.5">
                <label htmlFor={id} className="text-ui text-foreground">
                  {question}
                </label>
                <textarea
                  id={id}
                  rows={2}
                  value={answers[index] ?? ''}
                  disabled={busy}
                  onChange={(e) => update(index, e.target.value)}
                  placeholder="Your answer (optional)"
                  className="w-full resize-y rounded-input border border-input bg-card px-3 py-1.5 text-ui text-foreground placeholder:text-muted-foreground"
                />
              </li>
            )
          })}
        </ol>
      )}
      {error && (
        <p role="alert" className="flex items-center gap-2 text-ui text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>{error}</span>
        </p>
      )}
      <Button variant="primary" disabled={busy} onClick={() => void move()} className="self-end">
        Move to Plan <ArrowRight aria-hidden="true" className="size-4" />
      </Button>
    </section>
  )
}
