import type { ReactNode } from 'react'
import { AlertTriangle, ArrowRight, ArrowRightLeft, CheckCircle2, CirclePlay, Hand, Hourglass, Loader2, Logs, Moon, RotateCcw, Square, Terminal, X, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import type { ApprovalChoice, PendingApproval } from '../agents/sessionApi'
import { terminalProviderLabel } from '../agents/terminalApi'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { ApprovalCard } from '../workflow/ApprovalCard'
import { columnLabel, readyExplain, type Workflow, type WorkflowAction } from '../workflow/workflowApi'
import { REASON_TEXT, isTestDecision, workflowRecovery } from '../workflow/workflowReasons'
import type { ChatFailure } from './useTicketChat'

type DockTab = 'plan' | 'changes' | 'test' | 'ticket'
type DockAction = 'continue' | 'runStep' | 'runTests' | 'retry'

export interface ChatDockProps {
  workflow: Workflow | null
  workflowBusy: boolean
  pendingApprovals: ReadonlyArray<{ sessionId: string; approval: PendingApproval }>
  approvalBusyId: string | null
  approvalError: string | null
  failure: ChatFailure | null
  /** The CLI asks something that only its terminal can answer. */
  answerInTerminal?: boolean
  /** The agent was stopped because nothing happened for a while. */
  asleep?: boolean
  onOpenTerminal?: () => void
  onOpenLogs?: (error?: string) => void
  busy: boolean
  error: string | null
  notice: string | null
  onResolveApproval: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
  onStopStep: () => void
  onRunAction: (action: DockAction) => void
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
          <p className="text-ui font-medium text-foreground">{title}</p>
          {detail && <div className="break-words text-ui leading-relaxed text-muted-foreground">{detail}</div>}
        </div>
      </div>
      {children && <div className="flex shrink-0 flex-wrap items-center gap-2">{children}</div>}
    </section>
  )
}

const needsYou = <Hand aria-hidden="true" className="size-4 text-warning" />
const warning = <AlertTriangle aria-hidden="true" className="size-4 text-warning" />

const TAB_LABEL: Record<DockTab, string> = {
  plan: 'Plan',
  changes: 'Changes',
  test: 'Verification',
  ticket: 'Ticket',
}

function OpenButton({ tab, onOpenTab }: { tab: DockTab; onOpenTab: ChatDockProps['onOpenTab'] }) {
  return (
    <Button variant="primary" onClick={() => onOpenTab(tab)}>
      Open {TAB_LABEL[tab]} <ArrowRight aria-hidden="true" className="size-4" />
    </Button>
  )
}

function LogsButton({ onOpenLogs }: Pick<ChatDockProps, 'onOpenLogs'>) {
  return onOpenLogs ? (
    <Button variant="secondary" onClick={() => onOpenLogs()}>
      <Logs aria-hidden="true" className="size-4" /> View logs
    </Button>
  ) : null
}

function FailureRow({ failure, busy, onRetry, onSwitch, onOpenLogs }: {
  failure: ChatFailure; busy: boolean; onRetry: () => void; onSwitch: () => void; onOpenLogs?: () => void
}) {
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
          <p>{failure.message}</p>
          {reset ? <p>Retry after the limit resets at {reset}.</p> : !signedOut && <p>Check the session log before retrying or switching providers.</p>}
          {failure.prompt && <p>Your message was not answered.</p>}
          {signedOut && <ProviderSignIn kind={failure.provider} />}
        </>
      }
    >
      <LogsButton onOpenLogs={onOpenLogs} />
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

/** The one thing the workflow needs from the user in this state; null when it needs nothing. */
function WorkflowRow({
  workflow,
  busy,
  onStopStep,
  onRunAction,
  onOpenTab,
  onOpenLogs,
}: { workflow: Workflow; busy: boolean } & Pick<ChatDockProps, 'onStopStep' | 'onRunAction' | 'onOpenTab' | 'onOpenLogs'>) {
  const can = (action: WorkflowAction) => workflow.allowedActions.includes(action)
  const { column, substate, reason } = workflow
  const step = columnLabel(column)
  const isPlanning = column === 'plan'
  const resultTab: DockTab = isPlanning ? 'plan' : 'changes'

  // Who writes in the workspace has its own bar with the way back.
  if (column === 'backlog' || reason === 'pausedForChat') {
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

    if (isTestDecision(workflow)) {
      return (
        <DockRow
          label="Needs your input"
          icon={needsYou}
          title={reason === 'testProtection' ? 'Existing tests changed' : 'Tests failed and need your decision'}
          detail={workflow.detail ? <InlineCodeText text={workflow.detail} /> : reason && REASON_TEXT[reason]}
        >
          <OpenButton tab="test" onOpenTab={onOpenTab} />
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
    const provider = column === 'codeReview' ? (workflow.reviewProvider ?? workflow.codeProvider) : workflow.codeProvider
    const text = reason && !(reason === 'authExpired' && workflow.signInRestored) ? REASON_TEXT[reason] : null
    const recovery = workflowRecovery(reason)
    return (
      <DockRow
        label="Step stopped"
        icon={warning}
        title={signedOut ? `${step} needs you to sign in` : `${step} stopped`}
        detail={
          <>
            {text && <p>{text}</p>}
            {workflow.detail && workflow.detail !== text && reason !== 'retryBudgetExhausted' && <p><InlineCodeText text={workflow.detail} /></p>}
            {recovery && <p>{recovery}</p>}
            {signedOut && provider && <ProviderSignIn key={provider} kind={provider} />}
          </>
        }
      >
        <LogsButton onOpenLogs={onOpenLogs} />
        {isTestDecision(workflow) && (
          <Button variant="secondary" onClick={() => onOpenTab('test')}>
            Open Verification
          </Button>
        )}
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

  const explain = readyExplain(workflow)

  if (explain) {
    const count = explain.questions.length
    return (
      <DockRow
        label="Explain ready"
        icon={<CheckCircle2 aria-hidden="true" className="size-4 text-success" />}
        title={count > 0 ? `Explain is ready · ${count} open ${count === 1 ? 'question' : 'questions'}` : 'Explain is ready'}
      >
        <OpenButton tab="plan" onOpenTab={onOpenTab} />
      </DockRow>
    )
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
          <DockRow label="Chat error" icon={<XCircle aria-hidden="true" className="size-4 text-danger" />} title="Chat could not continue"
            detail={<><p role="alert">{error}</p><p>Check the logs before retrying.</p></>}>
            <LogsButton onOpenLogs={props.onOpenLogs ? () => props.onOpenLogs?.(error) : undefined} />
          </DockRow>
        )}
        {notice && (
          <div role="status" data-testid="chat-notice" className="flex items-start gap-2.5 py-2.5 text-ui text-foreground">
            <ArrowRightLeft aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-primary" />
            <span className="min-w-0 flex-1">{notice}</span>
            <Button variant="icon" aria-label="Dismiss notice" onClick={props.onDismissNotice} className="size-6">
              <X aria-hidden="true" className="size-4" />
            </Button>
          </div>
        )}
        {props.answerInTerminal && (
          <DockRow label="Needs your answer" icon={needsYou} title="The agent asks something in the terminal" detail="KanbanShift does not answer it for you.">
            <Button variant="primary" onClick={props.onOpenTerminal}>
              <Terminal aria-hidden="true" className="size-4" /> Answer in terminal
            </Button>
          </DockRow>
        )}
        {props.asleep && (
          <DockRow label="Asleep" icon={<Moon aria-hidden="true" className="size-4 text-muted-foreground" />} title="The agent is asleep" detail="It used no agent slot while you were away. Your next message wakes it up." />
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
        {failure && <FailureRow failure={failure} busy={busy} onRetry={props.onRetryFailed} onSwitch={props.onSwitchAfterFailure} onOpenLogs={props.onOpenLogs} />}
        {workflow && (
          <WorkflowRow
            workflow={workflow}
            busy={workflowBusy}
            onStopStep={props.onStopStep}
            onRunAction={props.onRunAction}
            onOpenTab={props.onOpenTab}
            onOpenLogs={props.onOpenLogs}
          />
        )}
      </div>
    </div>
  )
}
