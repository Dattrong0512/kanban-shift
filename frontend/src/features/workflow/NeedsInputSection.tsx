import { useState, type FormEvent } from 'react'
import { AlertTriangle, CheckCircle2, Code2, Hand, Loader2, Play, Sigma, Terminal, XCircle } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Disclosure } from '../../shared/ui/Disclosure'
import { Field } from '../../shared/ui/Field'
import type { ApprovalChoice, PendingApproval } from '../agents/sessionApi'
import { runFormal } from '../testing/formalApi'
import { waiveFormal, type AnswerTarget, type ReviewAnswer, type StartTicketBody, type Workflow } from './workflowApi'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { AcEditor } from './AcEditor'
import { ApprovalCard } from './ApprovalCard'
import { InlineRework } from './InlineRework'
import { ReviewQuestions } from './ReviewQuestions'
import { StartTicketForm } from './StartTicketForm'
import { REASON_TEXT, isTestDecision } from './workflowReasons'

const MAX_WAIVE_REASON = 1000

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
  /** Opens the Verification (Test) tab in the ticket workspace. */
  onOpenVerification?: () => void
  /** Called to submit a formal-verification waiver through the parent workflow runner. */
  onWaiveFormal?: (reason: string) => Promise<boolean>
  /** Called after "Check again" starts a formal verification run. */
  onFormalStarted?: () => void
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
  onOpenVerification,
  onWaiveFormal,
  onFormalStarted,
  criteriaOnly = false,
}: Props) {
  const [formalCheckBusy, setFormalCheckBusy] = useState(false)
  const [formalError, setFormalError] = useState<string | null>(null)
  const [formalChangeOpen, setFormalChangeOpen] = useState(false)
  const [formalChangeText, setFormalChangeText] = useState('')
  const [waiveOpen, setWaiveOpen] = useState(false)
  const [waiveReason, setWaiveReason] = useState('')
  const [waiveError, setWaiveError] = useState<string | null>(null)
  const [waiveBusy, setWaiveBusy] = useState(false)

  const can = (action: string) => !!workflow?.allowedActions.includes(action as never)
  const pendingQuestions = workflow?.reviews.find((r) => r.questions.length > 0 && !r.answers) ?? null

  const showStart = startFormOpen && (!workflow || workflow.column === 'backlog')
  const showConfirmAc = can('confirmAc') && !!workflow?.acceptanceCriteria
  const showFormalRunning = workflow?.column === 'codeReview' && workflow.substate === 'idle' && workflow.reason === 'formalRunning'
  const showFormalDecision = workflow?.column === 'codeReview' && workflow.substate === 'awaitingUser' && workflow.reason === 'formalDecision'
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
    showFormalRunning ||
    showFormalDecision ||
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
  const provider = workflow?.column === 'codeReview'
    ? workflow.reviewProvider ?? workflow.codeProvider
    : workflow?.codeProvider

  const handleCheckFormalAgain = async () => {
    setFormalCheckBusy(true)
    setFormalError(null)

    try {
      await runFormal(ticketId)
      onFormalStarted?.()
    } catch (e) {
      setFormalError(apiErrorMessage(e, 'Could not start formal verification.'))
    } finally {
      setFormalCheckBusy(false)
    }
  }

  const handleFormalChangeSubmit = async (event: FormEvent) => {
    event.preventDefault()
    const trimmed = formalChangeText.trim()

    if (!trimmed) {
      return
    }

    const ok = await onRework(false, trimmed)

    if (ok) {
      setFormalChangeText('')
      setFormalChangeOpen(false)
    }
  }

  const handleWaiveSubmit = async (event: FormEvent) => {
    event.preventDefault()
    const trimmed = waiveReason.trim()

    if (trimmed.length === 0) {
      setWaiveError('Write why formal verification does not apply.')
      return
    }

    if (trimmed.length > MAX_WAIVE_REASON) {
      setWaiveError(`Use at most ${MAX_WAIVE_REASON} characters.`)
      return
    }

    setWaiveBusy(true)
    setWaiveError(null)

    try {
      if (onWaiveFormal) {
        const ok = await onWaiveFormal(trimmed)

        if (ok) {
          setWaiveReason('')
          setWaiveOpen(false)
        }
      } else {
        await waiveFormal(ticketId, trimmed)
        setWaiveReason('')
        setWaiveOpen(false)
      }
    } catch (e) {
      setWaiveError(apiErrorMessage(e, 'Could not save the reason.'))
    } finally {
      setWaiveBusy(false)
    }
  }

  const showNeedsCard =
    showConfirmAc ||
    showFormalDecision ||
    showQuestions ||
    showApprove ||
    showContinue ||
    showManualChanges ||
    showTestDecision ||
    showBlocked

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

      {showFormalRunning && (
        <Card as="div" padding="md" className="border-running/40">
          <p role="status" className="flex items-center gap-2 text-ui text-foreground">
            <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
            <span>Code review passed. Z3 checks the rules.</span>
          </p>
        </Card>
      )}

      {showNeedsCard && workflow && (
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

            {showFormalDecision && workflow.detail && (
              <p className="break-words text-ui text-foreground">{workflow.detail}</p>
            )}

            {!showFormalDecision && workflow.detail && workflow.detail !== reason && (
              <Disclosure title="Details">
                <pre className="max-h-40 overflow-auto whitespace-pre-wrap break-words font-mono text-code text-foreground">
                  {workflow.detail}
                </pre>
              </Disclosure>
            )}

            {showFormalDecision && (
              <div className="flex flex-col gap-2.5 pt-0.5">
                {formalError && (
                  <p role="alert" className="flex items-start gap-1.5 text-meta text-danger">
                    <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
                    <span>{formalError}</span>
                  </p>
                )}

                <div className="flex flex-wrap gap-2">
                  {onOpenVerification && (
                    <Button variant="secondary" disabled={busy || formalCheckBusy || waiveBusy} onClick={onOpenVerification} className="h-8 px-3 text-ui">
                      <Sigma aria-hidden="true" className="size-3.5" />
                      Open Verification
                    </Button>
                  )}

                  <Button
                    variant="secondary"
                    disabled={busy || formalCheckBusy || waiveBusy}
                    onClick={() => void handleCheckFormalAgain()}
                    className="h-8 px-3 text-ui"
                  >
                    {formalCheckBusy ? (
                      <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <Play aria-hidden="true" className="size-3.5" />
                    )}
                    Check again
                  </Button>

                  {can('changeCode') && (
                    <Button
                      variant="secondary"
                      disabled={busy || formalCheckBusy || waiveBusy}
                      onClick={() => {
                        setFormalChangeOpen((open) => !open)
                        setWaiveOpen(false)
                      }}
                      className="h-8 px-3 text-ui"
                    >
                      <Code2 aria-hidden="true" className="size-3.5" />
                      Change code
                    </Button>
                  )}

                  {can('waiveFormal') && (
                    <Button
                      variant="secondary"
                      disabled={busy || formalCheckBusy || waiveBusy}
                      onClick={() => {
                        setWaiveOpen((open) => !open)
                        setFormalChangeOpen(false)
                        setWaiveError(null)
                      }}
                      className="h-8 px-3 text-ui"
                    >
                      <CheckCircle2 aria-hidden="true" className="size-3.5" />
                      Not applicable…
                    </Button>
                  )}
                </div>

                {formalChangeOpen && can('changeCode') && (
                  <form onSubmit={(e) => void handleFormalChangeSubmit(e)} aria-label="Change code" className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
                    <Field label="What should change in the code?" id={`formal-change-${ticketId}`}>
                      <textarea
                        id={`formal-change-${ticketId}`}
                        rows={2}
                        value={formalChangeText}
                        onChange={(e) => setFormalChangeText(e.target.value)}
                        placeholder="Describe what to fix before checking the rules again…"
                        className="w-full rounded-input border border-field bg-background px-2.5 py-1.5 text-ui text-foreground"
                      />
                    </Field>
                    <div className="flex flex-wrap justify-end gap-2">
                      <Button variant="ghost" disabled={busy} onClick={() => setFormalChangeOpen(false)} className="h-8 px-3 text-meta">
                        Cancel
                      </Button>
                      <Button type="submit" variant="primary" disabled={busy || !formalChangeText.trim()} className="h-8 px-3 text-meta">
                        Send to agent
                      </Button>
                    </div>
                  </form>
                )}

                {waiveOpen && can('waiveFormal') && (
                  <form onSubmit={(e) => void handleWaiveSubmit(e)} aria-label="Mark formal verification not applicable" className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
                    <Field
                      label="Why formal verification does not apply"
                      id={`waive-formal-${ticketId}`}
                      hint={`${waiveReason.trim().length}/${MAX_WAIVE_REASON} characters`}
                      error={waiveError ?? undefined}
                    >
                      <textarea
                        id={`waive-formal-${ticketId}`}
                        rows={3}
                        maxLength={MAX_WAIVE_REASON}
                        value={waiveReason}
                        onChange={(e) => {
                          setWaiveReason(e.target.value)
                          if (waiveError) {
                            setWaiveError(null)
                          }
                        }}
                        placeholder="Explain why Z3 rules do not apply to this change…"
                        className="w-full rounded-input border border-field bg-background px-2.5 py-1.5 text-ui text-foreground"
                      />
                    </Field>
                    <div className="flex flex-wrap justify-end gap-2">
                      <Button
                        variant="ghost"
                        disabled={waiveBusy}
                        onClick={() => {
                          setWaiveOpen(false)
                          setWaiveError(null)
                        }}
                        className="h-8 px-3 text-meta"
                      >
                        Cancel
                      </Button>
                      <Button type="submit" variant="primary" disabled={waiveBusy || busy} className="h-8 px-3 text-meta">
                        {waiveBusy && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
                        Confirm not applicable
                      </Button>
                    </div>
                  </form>
                )}
              </div>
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
