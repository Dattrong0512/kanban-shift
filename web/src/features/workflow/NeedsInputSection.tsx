import { useState } from 'react'
import { AlertTriangle, Hand, Terminal } from 'lucide-react'
import { Button } from '../../components/Button'
import { Card } from '../../components/Card'
import { Disclosure } from '../../components/Disclosure'
import type { ApprovalChoice, PendingApproval } from '../../lib/sessions'
import type { ReviewAnswer, StartTicketBody, Workflow, WorkflowReason } from '../../lib/workflow'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { AcEditor } from './AcEditor'
import { ApprovalCard } from './ApprovalCard'
import { ReviewQuestions } from './ReviewQuestions'
import { StartTicketForm } from './StartTicketForm'

/** Concise one-sentence explanations for workflow attention states (text-reduction rule). */
const REASON_TEXT: Record<WorkflowReason, string> = {
  authExpired: 'Your sign-in expired. Sign in again, then retry this step.',
  branch_changed: 'Check out the ticket branch in this workspace, then retry the step.',
  hookFailed: 'A workflow hook failed. Check the hook settings and retry.',
  confirmAc: 'Confirm the acceptance criteria to continue to planning.',
  manualChanges: 'Files changed outside an agent step; run tests when ready or ask the agent to change code.',
  invalidStructuredOutput: 'The agent returned invalid structured output twice.',
  retryBudgetExhausted: 'The retry limit for this revision was reached; request a code or scope change to start a new revision.',
  stepFailed: 'The step failed.',
  providerUnavailable: 'The agent is unavailable; check Settings → Providers.',
  rateLimited: 'The provider usage limit was reached; retry after the limit resets.',
  providerPolicy: 'The provider refused this account; check its policy or select an API key profile in Settings → Providers.',
  ticketBusy: 'Another agent session or terminal is active on this ticket; stop or hand it back, then retry.',
  noVerificationCommands: 'No approved verification commands. Add or approve one in Settings → AI agent → Verification, then retry.',
  verificationError: 'A verification command failed to start or timed out.',
  verificationStale: 'Files changed while tests ran; run them again.',
  testsFailed: 'Required verification commands failed.',
  testEvidenceStale: 'Test results are out of date for this workspace; run tests again.',
  reviewInvalid: 'Files changed while the review ran; retry the review.',
  reviewQuestion: 'The review raised a question only you can answer.',
  ticketChanged: 'The Jira requirement changed; review the updates, then continue.',
  cancelled: 'The step was stopped.',
  appRestarted: 'KanbanShift closed while this step was running.',
  approveImplementation: 'Review the updated plan before allowing code changes.',
}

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
  onAnswerReview: (answers: ReviewAnswer[]) => Promise<boolean>
  onRework: (scope: boolean, text: string) => Promise<boolean>
  onResolveApproval?: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
  onOpenTerminal?: () => void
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
}: Props) {
  const can = (action: string) => !!workflow?.allowedActions.includes(action as never)
  const pendingQuestions = workflow?.reviews.find((r) => r.questions.length > 0 && !r.answers) ?? null

  const showStart = startFormOpen && (!workflow || workflow.column === 'backlog')
  const showConfirmAc = can('confirmAc') && !!workflow?.acceptanceCriteria
  const showQuestions = can('answer') && !!pendingQuestions
  const showApprove = can('approveImplementation')
  const showContinue = can('continue')
  const showManualChanges = workflow?.substate === 'awaitingUser' && workflow.reason === 'manualChanges'
  const showBlocked = workflow?.substate === 'blocked' || workflow?.substate === 'interrupted'
  const showReconnect = reconnectBanner !== null
  const showApprovals = pendingApprovals.length > 0 && Boolean(onResolveApproval)

  const hasContent =
    showStart ||
    showConfirmAc ||
    showQuestions ||
    showApprove ||
    showContinue ||
    showManualChanges ||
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
          className="flex items-start gap-2 rounded-card border border-warning/40 bg-warning/8 px-3.5 py-2.5 text-[13px] text-warning"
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

      {(showConfirmAc || showQuestions || showApprove || showContinue || showManualChanges || showBlocked) && workflow && (
        <Card
          as="div"
          padding="md"
          className={workflow.substate === 'blocked' ? 'border-danger/40' : 'border-warning/45'}
        >
          <div className="flex flex-col gap-2.5">
            <h3 className="flex items-center gap-1.5 text-[13px] font-semibold text-foreground">
              {workflow.substate === 'blocked' ? (
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-danger" />
              ) : (
                <Hand aria-hidden="true" className="size-4 shrink-0 text-warning" />
              )}
              <span>Needs your input</span>
            </h3>

            {reason && <p className="text-[13px] text-muted-foreground">{reason}</p>}
            {workflow.reason === 'authExpired' && !workflow.signInRestored && provider && (
              <ProviderSignIn key={provider} kind={provider} />
            )}

            {workflow.detail && workflow.detail !== reason && (
              <Disclosure title="Details">
                <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-words font-mono text-[12.5px] text-foreground">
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
                <Button variant="secondary" onClick={onOpenTerminal} className="h-8 px-3 text-[13px]">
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

export function InlineRework({ busy, onSend }: { busy: boolean; onSend: (scope: boolean, text: string) => Promise<boolean> }) {
  const [text, setText] = useState('')

  const send = async (scope: boolean) => {
    if (text.trim() && (await onSend(scope, text.trim()))) {
      setText('')
    }
  }

  return (
    <section aria-label="Request a change" className="flex flex-col gap-2">
      <h4 className="text-[13px] font-semibold text-muted-foreground">Request a change</h4>
      <label htmlFor="rework-text" className="sr-only">
        What should change
      </label>
      <textarea
        id="rework-text"
        value={text}
        onChange={(e) => setText(e.target.value)}
        rows={2}
        placeholder="Describe what should change…"
        className="w-full resize-y rounded-input border border-input bg-card px-2.5 py-1.5 text-[13px] text-foreground placeholder:text-muted-foreground"
      />
      <div className="flex flex-wrap gap-2">
        <Button
          variant="secondary"
          disabled={busy || !text.trim()}
          onClick={() => void send(false)}
          title="Back to Implement with this request (new revision)"
          className="h-8 px-3 text-[13px]"
        >
          Change code
        </Button>
        <Button
          variant="secondary"
          disabled={busy || !text.trim()}
          onClick={() => void send(true)}
          title="Back to Plan with this request (new revision)"
          className="h-8 px-3 text-[13px]"
        >
          Change scope
        </Button>
      </div>
    </section>
  )
}
