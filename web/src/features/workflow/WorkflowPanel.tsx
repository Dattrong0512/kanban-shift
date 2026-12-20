import { useCallback, useEffect, useId, useState } from 'react'
import { AlertTriangle, CheckCircle2, Hourglass, Loader2, RotateCcw, Terminal, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { Card } from '../../components/Card'
import { Chip } from '../../components/Chip'
import { Disclosure } from '../../components/Disclosure'
import { api, apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { isTerminalActive, type StartTerminalRequest, type TerminalDescriptor } from '../../lib/terminals'
import {
  answerReview,
  COLUMNS,
  columnLabel,
  confirmAc,
  dragTicket,
  editPlan,
  getWorkflow,
  markFinding,
  pushDelivery,
  startTicket,
  workflowAction,
  type Column,
  type Delivery,
  type ReviewResult,
  type StepRun,
  type Workflow,
  type WorkflowAction,
} from '../../lib/workflow'
import { TicketOverflowMenu } from '../tickets/TicketOverflowMenu'
import { DeliveryPanel } from './DeliveryPanel'
import { InlineRework, NeedsInputSection } from './NeedsInputSection'
import { PermissionSettings } from './PermissionSettings'
import { focusGitDelivery, resolvePrimaryAction, submitOverviewForm, type PrimaryActionId } from './primaryAction'
import { StepProgressBar } from './StepProgressBar'
import { SummaryRows } from './SummaryRows'
import { ticketStatusMeta } from './WorkflowBadge'
import { StepHistoryList } from './WorkflowResults'

const WORKFLOW_EVENTS = ['WorkflowChanged', 'WorkflowWaitingChanged', 'WorkflowDeliveryChanged'] as const

interface Props {
  ticketId: string
  projectId: string
  realtime: Realtime | null
  initialStartOpen?: boolean
  activeTerminal?: TerminalDescriptor | null
  onOpenTerminal?: () => void
  onResumeSessionInTerminal?: (request: StartTerminalRequest) => Promise<void>
  onHandBackTerminal?: (terminalId: string) => Promise<void>
}

/** Standalone Workflow Overview panel using the same Warm Paper Overview blocks as TicketPanel. */
export function WorkflowPanel({
  ticketId,
  projectId,
  realtime,
  initialStartOpen = true,
  activeTerminal = null,
  onOpenTerminal,
  onResumeSessionInTerminal,
  onHandBackTerminal,
}: Props) {
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [delivery, setDelivery] = useState<Delivery | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [startFormOpen, setStartFormOpen] = useState(initialStartOpen)
  const [exportRequested, setExportRequested] = useState(0)

  const acFormId = useId()
  const answerFormId = useId()

  const load = useCallback(() => {
    getWorkflow(ticketId)
      .then((w) => {
        setWorkflow(w)
        setError(null)

        if (w.column !== 'backlog') {
          setStartFormOpen(false)
        }
      })
      .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load the workflow.')))
  }, [ticketId])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, WORKFLOW_EVENTS, projectId, load)

  const run = async (action: () => Promise<Workflow>) => {
    setBusy(true)
    setError(null)
    setNotice(null)

    try {
      const next = await action()
      setWorkflow(next)

      if (next.column !== 'backlog') {
        setStartFormOpen(false)
      }

      return true
    } catch (e) {
      setError(apiErrorMessage(e, 'The action failed.'))
      return false
    } finally {
      setBusy(false)
    }
  }

  const handleHandBack = async () => {
    if (!activeTerminal || !onHandBackTerminal) {
      return
    }

    setBusy(true)
    setError(null)
    setNotice(null)

    try {
      await onHandBackTerminal(activeTerminal.terminalId)
      setNotice('Handed back to workflow.')
      load()
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not hand back to workflow.'))
    } finally {
      setBusy(false)
    }
  }

  const handleOpenReviewInTerminal = (_review: ReviewResult, step: StepRun) => {
    if (!step.sessionId || !onResumeSessionInTerminal) {
      return
    }

    const provider = workflow?.reviewProvider ?? workflow?.codeProvider ?? undefined
    void onResumeSessionInTerminal({
      provider,
      role: 'review',
      permissionMode: 'readOnly',
      resumeSessionId: step.sessionId,
    }).catch((e: unknown) => setError(apiErrorMessage(e, 'Could not open review in terminal.')))
  }

  const handleOpenStepInTerminal = (step: StepRun) => {
    if (!step.sessionId || !onResumeSessionInTerminal) {
      return
    }

    const isReview = step.step === 'planReview' || step.step === 'codeReview'
    const provider = (isReview ? workflow?.reviewProvider ?? workflow?.codeProvider : workflow?.codeProvider) ?? undefined
    void onResumeSessionInTerminal(
      isReview
        ? {
            provider,
            role: 'review',
            permissionMode: 'readOnly',
            resumeSessionId: step.sessionId,
          }
        : {
            provider,
            role: 'code',
            resumeSessionId: step.sessionId,
          },
    ).catch((e: unknown) => setError(apiErrorMessage(e, 'Could not open step in terminal.')))
  }

  const handleRemoveWorktree = async () => {
    if (!workflow?.workspacePath) {
      return
    }

    if (!window.confirm('Remove this ticket worktree from disk? The branch is kept.')) {
      return
    }

    setBusy(true)
    setError(null)
    setNotice(null)

    try {
      await api<void>(`/api/projects/${encodeURIComponent(projectId)}/git/worktrees/remove`, {
        method: 'POST',
        body: { path: workflow.workspacePath },
      })
      setNotice('Worktree removed.')
      load()
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not remove the worktree.'))
    } finally {
      setBusy(false)
    }
  }

  const handlePush = async () => {
    if (!delivery) {
      return
    }

    if (delivery.secretWarnings.length > 0) {
      focusGitDelivery()
      return
    }

    setBusy(true)
    setError(null)
    setNotice(null)

    try {
      const result = await pushDelivery(ticketId, false)
      setDelivery(result.delivery)
      setNotice(`Pushed ${result.delivery.branch ?? ''}`.trim())
    } catch (e) {
      setError(apiErrorMessage(e, 'The push did not go through.'))
    } finally {
      setBusy(false)
    }
  }

  if (!workflow) {
    return error ? (
      <p role="alert" className="flex items-center gap-1.5 p-4 text-[13px] text-danger">
        <XCircle aria-hidden="true" className="size-4 shrink-0" />
        <span>{error}</span>
      </p>
    ) : (
      <p className="flex items-center gap-2 p-4 text-[13px] text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Loading workflow…
      </p>
    )
  }

  const can = (a: WorkflowAction) => workflow.allowedActions.includes(a)
  const status = ticketStatusMeta(workflow.column, workflow.substate, !!workflow.waiting)
  const colIndex = COLUMNS.findIndex((c) => c.id === workflow.column)
  const moveBackTargets = workflow.column !== 'backlog' && colIndex > 0 ? COLUMNS.slice(0, colIndex).map((c) => c.id) : []

  const primaryAction = resolvePrimaryAction({
    column: workflow.column,
    substate: workflow.substate,
    workflow,
    delivery: workflow.column === 'done' ? delivery : null,
    startFormVisible: startFormOpen,
  })

  const hasEditingLease =
    !!activeTerminal &&
    isTerminalActive(activeTerminal.status) &&
    activeTerminal.holdsWorkspaceLease &&
    !activeTerminal.isReadOnly

  const canOpenTerminal = !!onOpenTerminal && workflow.column !== 'backlog'

  const runPrimary = (id: PrimaryActionId) => {
    switch (id) {
      case 'start':
        setStartFormOpen(true)
        break
      case 'confirmAc':
        submitOverviewForm(acFormId)
        break
      case 'answer':
        submitOverviewForm(answerFormId)
        break
      case 'approve':
        void run(() => workflowAction(ticketId, 'approveImplementation'))
        break
      case 'continue':
        void run(() => workflowAction(ticketId, 'continue'))
        break
      case 'runTests':
        void run(() => workflowAction(ticketId, 'runTests'))
        break
      case 'retry':
        void run(() => workflowAction(ticketId, 'retry'))
        break
      case 'commit':
        focusGitDelivery()
        break
      case 'push':
        void handlePush()
        break
    }
  }

  const isDoneWithWorkspace = workflow.column === 'done' && !!workflow.workspacePath
  const canRunTestsInOverflow = can('runTests') && primaryAction?.id !== 'runTests'
  const canRemoveWorktree = !!workflow.workspacePath && workflow.workspaceMode === 'worktree' && workflow.substate !== 'running'

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-y-auto">
      <header className="sticky top-0 z-10 flex flex-col gap-2 border-b border-border bg-surface px-4 py-3">
        <div className="flex flex-wrap items-center gap-2">
          <h2 className="font-serif text-[18px] font-medium text-foreground">{columnLabel(workflow.column)}</h2>
          <Chip tone={status.tone} icon={status.icon} spin={status.spin}>
            {status.label}
          </Chip>
          <div className="ml-auto flex items-center gap-1.5">
            {hasEditingLease && onHandBackTerminal ? (
              <Button variant="primary" disabled={busy} onClick={() => void handleHandBack()} className="h-8 px-3 text-[13px]">
                <RotateCcw aria-hidden="true" className="size-3.5" />
                Hand back to workflow
              </Button>
            ) : primaryAction ? (
              <Button variant="primary" disabled={busy} onClick={() => runPrimary(primaryAction.id)}>
                <primaryAction.icon aria-hidden="true" className="size-4" />
                {primaryAction.label}
              </Button>
            ) : canOpenTerminal ? (
              <Button variant="primary" disabled={busy} onClick={onOpenTerminal}>
                <Terminal aria-hidden="true" className="size-4" />
                Open terminal
              </Button>
            ) : null}

            <TicketOverflowMenu
              busy={busy}
              canCancel={can('cancel')}
              canRunTests={canRunTestsInOverflow}
              canExportPlan={!!workflow.plan}
              canRemoveWorktree={canRemoveWorktree}
              moveBackTargets={moveBackTargets}
              onCancelStep={() => void run(() => workflowAction(ticketId, 'cancel'))}
              onRunTests={() => void run(() => workflowAction(ticketId, 'runTests'))}
              onExportPlan={() => setExportRequested((n) => n + 1)}
              onMoveBack={(target: Column) => {
                if (window.confirm(`Move this ticket back to ${columnLabel(target)}? The running step stops and a new revision starts.`)) {
                  void run(() => dragTicket(ticketId, target))
                }
              }}
              onRemoveWorktree={() => void handleRemoveWorktree()}
            />
          </div>
        </div>
        {notice && (
          <p role="status" className="flex items-center gap-1.5 text-[12px] text-success">
            <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{notice}</span>
          </p>
        )}
        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[12px] text-danger">
            <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{error}</span>
          </p>
        )}
      </header>

      <div className="flex flex-col gap-3 p-4">
        <div className="flex flex-col gap-1.5">
          <StepProgressBar column={workflow.column} substate={workflow.substate} waiting={!!workflow.waiting} />
          {workflow.substate === 'running' && workflow.waitingDetail && (
            <p className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
              <Hourglass aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{workflow.waitingDetail}</span>
            </p>
          )}
        </div>

        {hasEditingLease && (
          <Card as="section" padding="md" aria-label="Workspace paused by terminal" className="border-warning/45">
            <p className="flex items-center gap-1.5 text-[13px] font-semibold text-foreground">
              <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
              <span>Terminal open · workflow paused</span>
            </p>
          </Card>
        )}

        <NeedsInputSection
          ticketId={ticketId}
          projectId={projectId}
          workflow={workflow}
          busy={busy}
          startFormOpen={startFormOpen}
          reconnectBanner={null}
          acFormId={acFormId}
          answerFormId={answerFormId}
          onStart={(body) => run(() => startTicket(ticketId, body))}
          onCancelStart={() => setStartFormOpen(false)}
          onConfirmAc={(items) => run(() => confirmAc(ticketId, items))}
          onAnswerReview={(answers) => run(() => answerReview(ticketId, answers))}
          onRework={(scope, text) => run(() => workflowAction(ticketId, scope ? 'changeScope' : 'changeCode', text))}
          onOpenTerminal={canOpenTerminal ? onOpenTerminal : undefined}
        />

        {workflow.column !== 'backlog' && (
          <>
            <SummaryRows
              ticketId={ticketId}
              workflow={workflow}
              busy={busy}
              exportRequested={exportRequested}
              onSavePlan={(markdown) => run(() => editPlan(ticketId, markdown))}
              onMarkFinding={(reviewId, findingId, resolved) => void run(() => markFinding(ticketId, reviewId, findingId, resolved))}
              onOpenReviewInTerminal={onResumeSessionInTerminal ? handleOpenReviewInTerminal : undefined}
            />

            {isDoneWithWorkspace && (
              <DeliveryPanel
                ticketId={ticketId}
                realtime={realtime}
                refreshKey={`${workflow.revision}:${workflow.column}:${workflow.substate}`}
                onDeliveryChange={setDelivery}
                primaryCommit={false}
              />
            )}

            <Disclosure title="Advanced">
              <div className="flex flex-col gap-4">
                {workflow.reason !== 'retryBudgetExhausted' && (
                  <InlineRework
                    busy={busy}
                    onSend={(scope, text) => run(() => workflowAction(ticketId, scope ? 'changeScope' : 'changeCode', text))}
                  />
                )}

                <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1 text-[12px]">
                  <dt className="text-muted-foreground">Revision</dt>
                  <dd className="font-mono text-[12.5px]">rev {workflow.revision}</dd>
                  {workflow.branch && (
                    <>
                      <dt className="text-muted-foreground">Branch</dt>
                      <dd className="break-all font-mono text-[12.5px]">
                        {workflow.branch} · {workflow.workspaceMode === 'localBranch' ? 'local branch' : 'worktree'}
                      </dd>
                    </>
                  )}
                  {workflow.workspacePath && (
                    <>
                      <dt className="text-muted-foreground">Workspace</dt>
                      <dd className="break-all font-mono text-[12.5px]">{workflow.workspacePath}</dd>
                    </>
                  )}
                </dl>

                <div className="rounded-card border border-border bg-card">
                  <PermissionSettings projectId={projectId} />
                </div>

                {workflow.steps.length > 0 && (
                  <section aria-label="Step history" className="flex flex-col gap-2">
                    <h4 className="text-[13px] font-semibold text-muted-foreground">Step history</h4>
                    <StepHistoryList
                      steps={workflow.steps}
                      onOpenStepInTerminal={onResumeSessionInTerminal ? handleOpenStepInTerminal : undefined}
                    />
                  </section>
                )}
              </div>
            </Disclosure>
          </>
        )}
      </div>
    </div>
  )
}
