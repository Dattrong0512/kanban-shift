import { useEffect } from 'react'
import { CheckCircle2, FileText, Loader2, XCircle } from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { terminalProviderLabel, type StartTerminalRequest } from '../agents/terminalApi'
import { ExplainQuestions } from './ExplainQuestions'
import { InlineRework } from './InlineRework'
import { PlanSection } from './PlanSection'
import { ReviewQuestions } from './ReviewQuestions'
import { planRowStatus } from './SummaryRows'
import { useTicketWorkflow } from './useTicketWorkflow'
import {
  answerReview,
  columnLabel,
  currentPlanReviews,
  dragTicket,
  editPlan,
  markFinding,
  readyExplain,
  workflowAction,
  type ReviewResult,
  type StepRun,
} from './workflowApi'
import { ReviewRunList } from './WorkflowResults'

const CHIP_TONE: Record<string, ChipTone> = {
  'text-running': 'running',
  'text-success': 'success',
  'text-warning': 'warning',
  'text-danger': 'danger',
}

interface Props {
  projectId: string
  ticketId: string
  realtime: Realtime | null
  requestingChanges: boolean
  onRequestingChangesChange: (open: boolean) => void
  /** Explain finished and waits here for the user's answers. */
  onExplainReady?: () => void
  onResumeSessionInTerminal?: (request: StartTerminalRequest) => void
}

/** D16: the plan as a document to read, with the decision always visible below it. Before a plan exists: Explain's questions for it. */
export function PlanWorkspace({
  projectId,
  ticketId,
  realtime,
  requestingChanges,
  onRequestingChangesChange,
  onExplainReady,
  onResumeSessionInTerminal,
}: Props) {
  const { workflow, loadError, busy, error, run } = useTicketWorkflow(projectId, ticketId, realtime)
  const plan = workflow?.plan ?? null
  const reviews = currentPlanReviews(workflow)
  const can = (action: string) => !!workflow?.allowedActions.includes(action as never)
  const questions = can('answer') ? reviews.find((r) => r.questions.length > 0 && !r.answers) ?? null : null
  const working = workflow?.substate === 'running' && (workflow.column === 'plan' || workflow.column === 'planReview')
  const canApprove = can('approveImplementation')
  const canRequest = can('changeScope') && plan !== null
  const status = planRowStatus(workflow)
  const explain = readyExplain(workflow)
  const explainId = explain?.id ?? null

  useEffect(() => {
    if (explainId) {
      onExplainReady?.()
    }
  }, [explainId, onExplainReady])

  const openReview = (_review: ReviewResult, step: StepRun) => {
    if (step.sessionId) {
      onResumeSessionInTerminal?.({
        provider: workflow?.reviewProvider ?? workflow?.codeProvider ?? undefined,
        role: 'review',
        permissionMode: 'readOnly',
        resumeSessionId: step.sessionId,
      })
    }
  }

  const explainQuestions = explain && (
    <ExplainQuestions
      key={explain.id}
      explain={explain}
      busy={busy}
      error={error}
      onMoveToPlan={(answers) => run(() => dragTicket(ticketId, 'plan', answers))}
    />
  )

  if (!plan && explainQuestions) {
    return (
      <div className="min-h-0 flex-1 overflow-y-auto bg-background">
        <div className="mx-auto w-full max-w-[760px] px-6 py-6">{explainQuestions}</div>
      </div>
    )
  }

  if (!plan) {
    return (
      <div className="flex min-h-0 flex-1 flex-col items-center justify-center gap-2 bg-background p-6 text-center text-muted-foreground">
        {working ? (
          <Loader2 aria-hidden="true" className="size-6 animate-spin text-running motion-reduce:animate-none" />
        ) : (
          <FileText aria-hidden="true" className="size-6 opacity-60" />
        )}
        <p className="text-body font-medium text-foreground">
          {loadError ?? (working ? 'Writing the plan…' : 'No plan yet')}
        </p>
        {!loadError && !working && <p className="max-w-sm text-ui">The plan appears here after Explain. You approve it before any code changes.</p>}
      </div>
    )
  }

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-background">
      <div data-testid="plan-scroll" className="min-h-0 flex-1 overflow-y-auto">
        <article aria-label="Implementation plan" className="mx-auto flex w-full max-w-[760px] flex-col gap-5 px-6 py-6">
          {explainQuestions}
          {questions && (
            <ReviewQuestions
              key={questions.id}
              review={questions}
              busy={busy}
              onAnswer={(answers, target) => run(() => answerReview(ticketId, answers, target))}
            />
          )}

          <PlanSection
            key={plan.id}
            ticketId={ticketId}
            plan={plan}
            title={
                <header className="flex min-w-0 flex-col gap-1.5">
                  <div className="flex flex-wrap items-center gap-3">
                    <h3 className="text-heading font-semibold leading-snug text-foreground">Implementation plan</h3>
                    <Chip icon={status.icon} spin={status.spin} tone={CHIP_TONE[status.tone] ?? 'neutral'}>
                      {status.label}
                    </Chip>
                  </div>
                  <p className="text-ui text-muted-foreground">
                    Version {plan.version} ·{' '}
                    {plan.createdBy === 'user' ? 'Edited by you' : workflow?.codeProvider ? terminalProviderLabel(workflow.codeProvider) : 'Agent'}
                  </p>
                </header>
            }
            canEdit={workflow?.substate !== 'running'}
            busy={busy}
            onSave={(markdown) => run(() => editPlan(ticketId, markdown, plan.version))}
          />

          {reviews.length > 0 && (
            <section aria-label="Plan reviews" className="flex flex-col gap-3 border-t border-border pt-5">
              <h4 className="text-title font-semibold text-foreground">Plan reviews</h4>
              <ReviewRunList
                ticketId={ticketId}
                reviews={reviews}
                steps={workflow?.steps ?? []}
                busy={busy}
                onMark={(reviewId, findingId, resolved) => void run(() => markFinding(ticketId, reviewId, findingId, resolved))}
                onOpenReviewInTerminal={onResumeSessionInTerminal ? openReview : undefined}
              />
            </section>
          )}
        </article>
      </div>

      {(canApprove || canRequest || working || (error && !explain)) && (
        <footer aria-label="Plan decision" role="group" className="shrink-0 border-t border-border bg-surface">
          <div className="mx-auto flex w-full max-w-[760px] flex-col gap-3 px-6 py-3">
            {error && !explain && (
              <p role="alert" className="flex items-center gap-2 text-ui text-danger">
                <XCircle aria-hidden="true" className="size-4 shrink-0" />
                <span>{error}</span>
              </p>
            )}

            {working && workflow ? (
              <p role="status" className="flex items-center gap-2 text-ui text-muted-foreground">
                <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
                {columnLabel(workflow.column)} is running.
              </p>
            ) : requestingChanges && canRequest ? (
              <InlineRework
                scopeOnly
                autoFocus
                busy={busy}
                onCancel={() => onRequestingChangesChange(false)}
                onSend={async (_scope, text) => {
                  const sent = await run(() => workflowAction(ticketId, 'changeScope', text))

                  if (sent) {
                    onRequestingChangesChange(false)
                  }

                  return sent
                }}
              />
            ) : (
              <div className="flex items-center justify-end gap-2">
                {canApprove && <p className="min-w-0 flex-1 text-ui text-muted-foreground">Code changes start after you approve.</p>}
                {canRequest && (
                  <Button variant="secondary" disabled={busy} onClick={() => onRequestingChangesChange(true)} className="shrink-0">
                    Request changes
                  </Button>
                )}
                {canApprove && (
                  <Button
                    variant="primary"
                    disabled={busy}
                    onClick={() => void run(() => workflowAction(ticketId, 'approveImplementation'))}
                    className="shrink-0"
                  >
                    <CheckCircle2 aria-hidden="true" className="size-4" /> Approve
                  </Button>
                )}
              </div>
            )}
          </div>
        </footer>
      )}
    </div>
  )
}
