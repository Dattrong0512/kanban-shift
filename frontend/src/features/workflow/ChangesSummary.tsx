import { useState } from 'react'
import { ChevronRight, XCircle } from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import type { StartTerminalRequest } from '../agents/terminalApi'
import { InlineRework } from './InlineRework'
import { ReviewQuestions } from './ReviewQuestions'
import { codeReviewRowStatus, testsRowStatus } from './SummaryRows'
import { useTicketWorkflow } from './useTicketWorkflow'
import { answerReview, markFinding, workflowAction, type ReviewResult, type StepRun } from './workflowApi'
import { ReviewRunList, TestRunList } from './WorkflowResults'

interface Props {
  projectId: string
  ticketId: string
  realtime: Realtime | null
  requestingChanges: boolean
  onRequestingChangesChange: (open: boolean) => void
  onResumeSessionInTerminal?: (request: StartTerminalRequest) => void
}

/** Test and code review results above the diff. It opens by itself when they need the user. */
export function ChangesSummary({ projectId, ticketId, realtime, requestingChanges, onRequestingChangesChange, onResumeSessionInTerminal }: Props) {
  const { workflow, busy, error, run } = useTicketWorkflow(projectId, ticketId, realtime)
  const [toggled, setToggled] = useState<{ key: string; open: boolean } | null>(null)

  if (!workflow) {
    return null
  }

  const reviews = workflow.reviews.filter((r) => r.kind === 'code')
  const can = (action: string) => workflow.allowedActions.includes(action as never)
  const questions = can('answer') ? reviews.find((r) => r.questions.length > 0 && !r.answers) ?? null : null
  const canRequest = can('changeCode')
  const requesting = requestingChanges && canRequest

  if (reviews.length === 0 && workflow.tests.length === 0 && !requesting) {
    return null
  }

  const attention = questions !== null || requesting || (workflow.reason === 'retryBudgetExhausted' && workflow.column !== 'planReview')
  const key = `${workflow.revision}:${workflow.column}:${workflow.substate}:${requesting}`
  const open = toggled?.key === key ? toggled.open : attention
  const statuses = [
    { name: 'Tests', status: testsRowStatus(workflow) },
    { name: 'Code review', status: codeReviewRowStatus(workflow) },
  ]

  const openReview = (_review: ReviewResult, step: StepRun) => {
    if (step.sessionId) {
      onResumeSessionInTerminal?.({
        provider: workflow.reviewProvider ?? workflow.codeProvider ?? undefined,
        role: 'review',
        permissionMode: 'readOnly',
        resumeSessionId: step.sessionId,
      })
    }
  }

  return (
    <section aria-label="Test and review results" className="flex max-h-[55%] shrink-0 flex-col border-b border-border bg-background">
      <button
        type="button"
        aria-expanded={open}
        onClick={() => setToggled({ key, open: !open })}
        className="flex min-h-10 w-full shrink-0 cursor-pointer flex-wrap items-center gap-x-5 gap-y-1 px-4 py-2 text-left text-[14px] transition-colors duration-150 hover:bg-muted/60"
      >
        <ChevronRight
          aria-hidden="true"
          className={`size-4 shrink-0 text-muted-foreground transition-transform duration-150 ${open ? 'rotate-90' : ''}`}
        />
        {statuses.map(({ name, status }) => (
          <span key={name} className="inline-flex items-center gap-1.5">
            <span className="font-medium text-foreground">{name}</span>
            <status.icon
              aria-hidden="true"
              className={`size-4 shrink-0 ${status.tone} ${status.spin ? 'animate-spin motion-reduce:animate-none' : ''}`}
            />
            <span className="text-muted-foreground">{status.label}</span>
          </span>
        ))}
      </button>

      {open && (
        <div className="flex min-h-0 flex-col gap-4 overflow-y-auto border-t border-border px-4 py-4">
          {error && (
            <p role="alert" className="flex items-center gap-2 text-[14px] text-danger">
              <XCircle aria-hidden="true" className="size-4 shrink-0" />
              <span>{error}</span>
            </p>
          )}

          {questions && (
            <ReviewQuestions key={questions.id} review={questions} busy={busy} onAnswer={(answers) => run(() => answerReview(ticketId, answers))} />
          )}

          {requesting && (
            <InlineRework
              autoFocus
              busy={busy}
              onCancel={() => onRequestingChangesChange(false)}
              onSend={async (scope, text) => {
                const sent = await run(() => workflowAction(ticketId, scope ? 'changeScope' : 'changeCode', text))

                if (sent) {
                  onRequestingChangesChange(false)
                }

                return sent
              }}
            />
          )}

          {reviews.length > 0 && (
            <ReviewRunList
              ticketId={ticketId}
              reviews={reviews}
              steps={workflow.steps}
              busy={busy}
              onMark={(reviewId, findingId, resolved) => void run(() => markFinding(ticketId, reviewId, findingId, resolved))}
              onOpenReviewInTerminal={onResumeSessionInTerminal ? openReview : undefined}
            />
          )}

          {workflow.tests.length > 0 && <TestRunList tests={workflow.tests} />}
        </div>
      )}
    </section>
  )
}
