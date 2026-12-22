import { useState, type ReactNode } from 'react'
import { AlertTriangle, ArrowRight, ArrowRightLeft, CheckCircle2, CirclePlay, Hand, Hourglass, Loader2, RotateCcw, Square, X, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import type { ApprovalChoice, PendingApproval } from '../agents/sessionApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { ApprovalCard } from '../workflow/ApprovalCard'
import { columnLabel, type ExplainResult, type Workflow, type WorkflowAction } from '../workflow/workflowApi'
import { REASON_TEXT } from '../workflow/workflowReasons'
import type { ChatFailure } from './useTicketChat'

type DockTab = 'plan' | 'changes' | 'ticket'
type DockAction = 'continue' | 'runStep' | 'runTests' | 'retry'

export interface ChatDockProps {
  workflow: Workflow | null
  workflowBusy: boolean
  pendingApprovals: ReadonlyArray<{ sessionId: string; approval: PendingApproval }>
  approvalBusyId: string | null
  approvalError: string | null
  failure: ChatFailure | null
  busy: boolean
  error: string | null
  notice: string | null
  onResolveApproval: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
  onStopStep: () => void
  onRunAction: (action: DockAction) => void
  onMoveToPlan: (answers?: string) => void
  onOpenTab: (tab: DockTab, requestChanges?: boolean) => void
  onRetryFailed: () => void
  onSwitchAfterFailure: () => void
  onDismissNotice: () => void
}

function resetLabel(resetsAt: number | null): string | null {
  if (!resetsAt) {
    return null
  }

  const at = new Date(resetsAt)
  const sameDay = at.toDateString() === new Date().toDateString()
  return sameDay
    ? at.toLocaleTimeString('en', { hour: '2-digit', minute: '2-digit' })
    : at.toLocaleString('en', { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
}

function DockRow({ label, icon, title, detail, children }: { label: string; icon: ReactNode; title: string; detail?: ReactNode; children?: ReactNode }) {
  return (
    <section aria-label={label} className="flex flex-wrap items-center gap-x-3 gap-y-2 py-2.5">
      <div className="flex min-w-0 flex-1 basis-56 items-start gap-2.5">
        <span className="mt-0.5 shrink-0">{icon}</span>
        <div className="flex min-w-0 flex-col gap-0.5">
          <p className="text-[14px] font-medium text-foreground">{title}</p>
          {detail && <div className="break-words text-[14px] leading-relaxed text-muted-foreground">{detail}</div>}
        </div>
      </div>
      {children && <div className="flex shrink-0 flex-wrap items-center gap-2">{children}</div>}
    </section>
  )
}

const needsYou = <Hand aria-hidden="true" className="size-4 text-warning" />
const warning = <AlertTriangle aria-hidden="true" className="size-4 text-warning" />

function OpenButton({ tab, onOpenTab }: { tab: DockTab; onOpenTab: ChatDockProps['onOpenTab'] }) {
  return (
    <Button variant="primary" onClick={() => onOpenTab(tab)}>
      Open {tab === 'plan' ? 'Plan' : tab === 'changes' ? 'Changes' : 'Ticket'} <ArrowRight aria-hidden="true" className="size-4" />
    </Button>
  )
}

function FailureRow({ failure, busy, onRetry, onSwitch }: { failure: ChatFailure; busy: boolean; onRetry: () => void; onSwitch: () => void }) {
  const name = terminalProviderLabel(failure.provider)
  const reset = resetLabel(failure.resetsAt)
  const signedOut = failure.code === 'auth_expired'
  const title =
    failure.code === 'rate_limited' ? `${name} reached its usage limit` : signedOut ? `${name} sign-in expired` : `${name} could not answer`

  return (
    <DockRow
      label="Agent stopped"
      icon={warning}
      title={title}
      detail={
        <>
          <p>{reset ? `Resets ${reset}.` : failure.message}</p>
          {failure.prompt && <p>Your message was not answered.</p>}
          {signedOut && <ProviderSignIn kind={failure.provider} />}
        </>
      }
    >
      {failure.prompt && (
        <Button variant="secondary" disabled={busy} onClick={onRetry}>
          <RotateCcw aria-hidden="true" className="size-4" /> Try again
        </Button>
      )}
      {failure.alternative && (
        <Button variant="secondary" disabled={busy} onClick={onSwitch}>
          <ArrowRightLeft aria-hidden="true" className="size-4" /> Switch to {terminalProviderLabel(failure.alternative)}
        </Button>
      )}
    </DockRow>
  )
}

/** D16: Explain never moves on by itself. Answers to its questions go to the plan with the same click. */
function ExplainReadyRow({ explain, busy, onMoveToPlan }: { explain: ExplainResult; busy: boolean; onMoveToPlan: (answers?: string) => void }) {
  const [answers, setAnswers] = useState<Record<number, string>>({})
  const count = explain.questions.length

  const move = () => {
    const text = explain.questions
      .map((question, index) => ({ question, answer: answers[index]?.trim() ?? '' }))
      .filter((item) => item.answer.length > 0)
      .map((item) => `${item.question}\n${item.answer}`)
      .join('\n\n')
    onMoveToPlan(text || undefined)
  }

  return (
    <div className="flex flex-col">
      <DockRow
        label="Explain ready"
        icon={<CheckCircle2 aria-hidden="true" className="size-4 text-success" />}
        title="Explain is ready"
        detail={count > 0 ? `${count} open ${count === 1 ? 'question' : 'questions'}. Your answers go to the plan.` : undefined}
      >
        <Button variant="primary" disabled={busy} onClick={move}>
          Move to Plan <ArrowRight aria-hidden="true" className="size-4" />
        </Button>
      </DockRow>
      {count > 0 && (
        <ol aria-label="Explain questions" className="flex flex-col gap-3 pb-3 pl-6.5">
          {explain.questions.map((question, index) => {
            const id = `explain-answer-${explain.id}-${index}`
            return (
              <li key={question} className="flex flex-col gap-1.5">
                <label htmlFor={id} className="text-[14px] text-foreground">
                  {question}
                </label>
                <textarea
                  id={id}
                  rows={1}
                  value={answers[index] ?? ''}
                  disabled={busy}
                  onChange={(e) => setAnswers((prev) => ({ ...prev, [index]: e.target.value }))}
                  placeholder="Your answer (optional)"
                  className="w-full resize-y rounded-input border border-input bg-card px-3 py-1.5 text-[14px] text-foreground placeholder:text-muted-foreground"
                />
              </li>
            )
          })}
        </ol>
      )}
    </div>
  )
}

/** The one thing the workflow needs from the user in this state; null when it needs nothing. */
function WorkflowRow({
  workflow,
  busy,
  onStopStep,
  onRunAction,
  onMoveToPlan,
  onOpenTab,
}: { workflow: Workflow; busy: boolean } & Pick<ChatDockProps, 'onStopStep' | 'onRunAction' | 'onMoveToPlan' | 'onOpenTab'>) {
  const can = (action: WorkflowAction) => workflow.allowedActions.includes(action)
  const { column, substate, reason } = workflow
  const step = columnLabel(column)
  const isPlanning = column === 'plan' || column === 'planReview'
  const resultTab: DockTab = isPlanning ? 'plan' : 'changes'

  if (column === 'backlog') {
    return null
  }

  if (substate === 'running') {
    return (
      <DockRow
        label="Running step"
        icon={
          workflow.waiting ? (
            <Hourglass aria-hidden="true" className="size-4 text-muted-foreground" />
          ) : (
            <Loader2 aria-hidden="true" className="size-4 animate-spin text-running motion-reduce:animate-none" />
          )
        }
        title={workflow.waiting ? `${step} is waiting` : `${step} is running`}
        detail={workflow.waitingDetail}
      >
        {can('cancel') && (
          <Button variant="secondary" disabled={busy} onClick={onStopStep}>
            <Square aria-hidden="true" className="size-3.5" /> Stop
          </Button>
        )}
      </DockRow>
    )
  }

  if (substate === 'awaitingUser') {
    if (can('approveImplementation')) {
      return (
        <DockRow label="Plan ready" icon={needsYou} title="Plan is ready for review">
          <OpenButton tab="plan" onOpenTab={onOpenTab} />
        </DockRow>
      )
    }

    if (can('confirmAc')) {
      return (
        <DockRow label="Needs your input" icon={needsYou} title="Confirm the acceptance criteria">
          <OpenButton tab="ticket" onOpenTab={onOpenTab} />
        </DockRow>
      )
    }

    if (can('answer')) {
      return (
        <DockRow label="Needs your input" icon={needsYou} title={`${step} has a question for you`}>
          <OpenButton tab={resultTab} onOpenTab={onOpenTab} />
        </DockRow>
      )
    }

    return (
      <DockRow label="Needs your input" icon={needsYou} title={`${step} needs you`} detail={workflow.detail ?? (reason ? REASON_TEXT[reason] : undefined)}>
        {can('continue') && (
          <>
            <Button variant="secondary" onClick={() => onOpenTab('ticket')}>
              Open Ticket
            </Button>
            <Button variant="primary" disabled={busy} onClick={() => onRunAction('continue')}>
              Continue
            </Button>
          </>
        )}
        {!can('continue') && can('runTests') && (
          <Button variant="primary" disabled={busy} onClick={() => onRunAction('runTests')}>
            Run tests
          </Button>
        )}
      </DockRow>
    )
  }

  if (substate === 'blocked' || substate === 'interrupted') {
    const signedOut = reason === 'authExpired' && !workflow.signInRestored
    const provider = column === 'planReview' || column === 'codeReview' ? (workflow.reviewProvider ?? workflow.codeProvider) : workflow.codeProvider
    const text = reason && !(reason === 'authExpired' && workflow.signInRestored) ? REASON_TEXT[reason] : null
    return (
      <DockRow
        label="Step stopped"
        icon={warning}
        title={signedOut ? `${step} needs you to sign in` : `${step} stopped`}
        detail={
          <>
            {text && <p>{text}</p>}
            {workflow.detail && workflow.detail !== text && reason !== 'retryBudgetExhausted' && <p className="line-clamp-3">{workflow.detail}</p>}
            {signedOut && provider && <ProviderSignIn key={provider} kind={provider} />}
          </>
        }
      >
        {can('retry') ? (
          <Button variant={signedOut ? 'secondary' : 'primary'} disabled={busy} onClick={() => onRunAction('retry')}>
            <RotateCcw aria-hidden="true" className="size-4" /> Retry
          </Button>
        ) : (
          <>
            <Button variant="secondary" onClick={() => onOpenTab(resultTab)}>
              Open findings
            </Button>
            <Button variant="primary" onClick={() => onOpenTab(resultTab, true)}>
              Request changes
            </Button>
          </>
        )}
      </DockRow>
    )
  }

  if (column === 'explain' && workflow.explain && can('startPlan')) {
    return <ExplainReadyRow key={workflow.explain.id} explain={workflow.explain} busy={busy} onMoveToPlan={onMoveToPlan} />
  }

  const next: DockAction | null = can('runStep') ? 'runStep' : column === 'testing' && can('runTests') ? 'runTests' : null

  if (next === null) {
    return null
  }

  return (
    <DockRow label="Next step" icon={<CirclePlay aria-hidden="true" className="size-4 text-primary" />} title={`${step} is ready to run`}>
      <Button variant="primary" disabled={busy} onClick={() => onRunAction(next)}>
        {next === 'runTests' ? 'Run tests' : `Run ${step}`}
      </Button>
    </DockRow>
  )
}

/**
 * What needs the user now. It sits above the composer, outside the scrolling history, so it is always visible.
 */
export function ChatDock(props: ChatDockProps) {
  const { workflow, workflowBusy, pendingApprovals, approvalBusyId, approvalError, failure, busy, error, notice } = props

  return (
    <div
      data-testid="chat-dock"
      className="max-h-[45vh] shrink-0 overflow-y-auto border-t border-border bg-background empty:hidden has-[>div:empty]:hidden"
    >
      <div className="mx-auto flex w-full max-w-[768px] flex-col divide-y divide-border px-5 empty:p-0">
        {error && (
          <p role="alert" className="flex items-start gap-2.5 py-2.5 text-[14px] text-danger">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}
        {notice && (
          <div role="status" data-testid="chat-auto-switch-notice" className="flex items-start gap-2.5 py-2.5 text-[14px] text-foreground">
            <ArrowRightLeft aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-primary" />
            <span className="min-w-0 flex-1">{notice}</span>
            <Button variant="icon" aria-label="Dismiss notice" onClick={props.onDismissNotice} className="size-6">
              <X aria-hidden="true" className="size-4" />
            </Button>
          </div>
        )}
        {pendingApprovals.map(({ sessionId, approval }) => (
          <div key={`${sessionId}:${approval.requestId}`} className="py-2.5">
            <ApprovalCard
              sessionId={sessionId}
              approval={approval}
              busy={workflowBusy || approvalBusyId === approval.requestId}
              error={approvalError}
              onDecide={props.onResolveApproval}
            />
          </div>
        ))}
        {failure && <FailureRow failure={failure} busy={busy} onRetry={props.onRetryFailed} onSwitch={props.onSwitchAfterFailure} />}
        {workflow && (
          <WorkflowRow
            workflow={workflow}
            busy={workflowBusy}
            onStopStep={props.onStopStep}
            onRunAction={props.onRunAction}
            onMoveToPlan={props.onMoveToPlan}
            onOpenTab={props.onOpenTab}
          />
        )}
      </div>
    </div>
  )
}
