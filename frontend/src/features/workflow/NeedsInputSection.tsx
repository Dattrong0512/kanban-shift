import { AlertTriangle, Hand, Terminal } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Disclosure } from '../../shared/ui/Disclosure'
import type { ApprovalChoice, PendingApproval } from '../agents/sessionApi'
import type { AnswerTarget, ReviewAnswer, StartTicketBody, Workflow } from './workflowApi'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { AcEditor } from './AcEditor'
import { ApprovalCard } from './ApprovalCard'
import { InlineRework } from './InlineRework'
import { ReviewQuestions } from './ReviewQuestions'
import { StartTicketForm } from './StartTicketForm'
import { REASON_TEXT, isTestDecision } from './workflowReasons'

interface ReconnectBanner {
  message: string
}

interface PendingSessionApproval {
  sessionId: string
  approval: PendingApproval
}

interface Props {
  ticketId: string
  projectId: string
  workflow: Workflow | null
  busy: boolean
  startFormOpen: boolean
  reconnectBanner: ReconnectBanner | null
  pendingApprovals?: readonly PendingSessionApproval[]
  approvalBusyId?: string | null
  approvalError?: string | null
  acFormId: string
  answerFormId: string
  onStart: (body: StartTicketBody) => Promise<boolean>
  onCancelStart: () => void
  onConfirmAc: (items: string[]) => Promise<boolean>
  onAnswerReview: (answers: ReviewAnswer[], target?: AnswerTarget) => Promise<boolean>
  onRework: (scope: boolean, text: string) => Promise<boolean>
  onResolveApproval?: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
  onOpenTerminal?: () => void
  /** Inside the ticket workspace the chat, Plan and Changes panes show every other request. */
  criteriaOnly?: boolean
}

/** Overview section 2: "Needs your input" — rendered ONLY when user action is actually required. */
export function NeedsInputSection({
  ticketId,
  projectId,
  workflow,
  busy,
  startFormOpen,
  reconnectBanner,
  pendingApprovals = [],
  approvalBusyId = null,
  approvalError = null,
  acFormId,
  answerFormId,
  onStart,
  onCancelStart,
  onConfirmAc,
  onAnswerReview,
  onRework,
  onResolveApproval,
  onOpenTerminal,
  criteriaOnly = false,
}: Props) {
  const can = (action: string) => !!workflow?.allowedActions.includes(action as never)
  const pendingQuestions = workflow?.reviews.find((r) => r.questions.length > 0 && !r.answers) ?? null

  const showStart = startFormOpen && (!workflow || workflow.column === 'backlog')
  const showConfirmAc = can('confirmAc') && !!workflow?.acceptanceCriteria
  const showQuestions = !criteriaOnly && can('answer') && !!pendingQuestions
  const showApprove = !criteriaOnly && can('approveImplementation')
  const showContinue = !criteriaOnly && can('continue')
  const showManualChanges = !criteriaOnly && workflow?.substate === 'awaitingUser' && workflow.reason === 'manualChanges'
  const showTestDecision = !criteriaOnly && workflow?.substate === 'awaitingUser' && isTestDecision(workflow)
  const showBlocked = !criteriaOnly && (workflow?.substate === 'blocked' || workflow?.substate === 'interrupted')
  const showReconnect = reconnectBanner !== null
  const showApprovals = !criteriaOnly && pendingApprovals.length > 0 && Boolean(onResolveApproval)

  const hasContent =
    showStart ||
    showConfirmAc ||
    showQuestions ||
    showApprove ||
    showContinue ||
    showManualChanges ||
    showTestDecision ||
    showBlocked ||
    showReconnect ||
    showApprovals

  if (!hasContent) {
    return null
  }

  const reason = workflow?.reason === 'authExpired' && workflow.signInRestored
    ? workflow.detail
    : workflow?.reason ? REASON_TEXT[workflow.reason] : null
  const provider = workflow?.column === 'planReview' || workflow?.column === 'codeReview'
    ? workflow.reviewProvider ?? workflow.codeProvider
    : workflow?.codeProvider

  return (
    <section aria-label="Needs your input" className="flex flex-col gap-2.5">
      {showReconnect && (
        <div
          role="alert"
          className="flex items-start gap-2 rounded-card border border-warning/40 bg-warning/8 px-3.5 py-2.5 text-ui text-warning"
        >
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          <span>{reconnectBanner.message}</span>
        </div>
      )}

      {showStart && (
        <StartTicketForm
          projectId={projectId}
          ticketId={ticketId}
          busy={busy}
          onStart={onStart}
          onCancel={onCancelStart}
        />
      )}

      {showApprovals &&
        onResolveApproval &&
        pendingApprovals.map(({ sessionId, approval }) => (
          <ApprovalCard
            key={`${sessionId}:${approval.requestId}`}
            sessionId={sessionId}
            approval={approval}
            busy={busy || approvalBusyId === approval.requestId}
            error={approvalError}
            onDecide={onResolveApproval}
          />
        ))}

      {(showConfirmAc || showQuestions || showApprove || showContinue || showManualChanges || showTestDecision || showBlocked) && workflow && (
        <Card
          as="div"
          padding="md"
          className={workflow.substate === 'blocked' ? 'border-danger/40' : 'border-warning/45'}
        >
          <div className="flex flex-col gap-2.5">
            <h3 className="flex items-center gap-1.5 text-ui font-semibold text-foreground">
              {workflow.substate === 'blocked' ? (
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-danger" />
              ) : (
                <Hand aria-hidden="true" className="size-4 shrink-0 text-warning" />
              )}
              <span>Needs your input</span>
            </h3>

            {reason && <p className="text-ui text-muted-foreground">{reason}</p>}
            {workflow.reason === 'authExpired' && !workflow.signInRestored && provider && (
              <ProviderSignIn key={provider} kind={provider} />
            )}

            {workflow.detail && workflow.detail !== reason && (
              <Disclosure title="Details">
                <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-words font-mono text-code text-foreground">
                  {workflow.detail}
                </pre>
              </Disclosure>
            )}

            {showConfirmAc && workflow.acceptanceCriteria && (
              <AcEditor
                key={workflow.acceptanceCriteria.ticketVersion}
                formId={acFormId}
                primarySubmit={false}
                initial={workflow.acceptanceCriteria.items.map((a) => a.text)}
                busy={busy}
                onConfirm={onConfirmAc}
              />
            )}

            {showQuestions && pendingQuestions && (
              <ReviewQuestions
                key={pendingQuestions.id}
                formId={answerFormId}
                primarySubmit={false}
                review={pendingQuestions}
                busy={busy}
                onAnswer={onAnswerReview}
              />
            )}

            {showManualChanges && onOpenTerminal && (
              <div className="flex flex-wrap gap-2 pt-0.5">
                <Button variant="secondary" onClick={onOpenTerminal} className="h-8 px-3 text-ui">
                  <Terminal aria-hidden="true" className="size-3.5" /> Open terminal
                </Button>
              </div>
            )}

            {workflow.reason === 'retryBudgetExhausted' && <InlineRework busy={busy} onSend={onRework} />}
          </div>
        </Card>
      )}
    </section>
  )
}
