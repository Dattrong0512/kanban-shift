import { useCallback, useEffect, useId, useRef, useState } from 'react'
import { AlertTriangle, CheckCircle2, Hourglass, Loader2, RotateCcw, ShieldCheck, Terminal, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Chip } from '../../shared/ui/Chip'
import { Disclosure } from '../../shared/ui/Disclosure'
import { OpenInJiraLink } from '../../shared/ui/OpenInJiraLink'
import { api, apiErrorMessage, isReauthError } from '../../lib/api'
import { getTicket, refreshTicket, removeTicket, type TicketDetail } from '../jira/jiraApi'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import {
  extractPendingApproval,
  getSession,
  listTicketSessions,
  resolveApproval,
  type ApprovalChoice,
  type PendingApproval,
  type Session,
} from '../agents/sessionApi'
import { isTerminalActive, sendTerminalInput, type StartTerminalRequest, type TerminalDescriptor } from '../agents/terminalApi'
import {
  answerReview,
  COLUMNS,
  columnLabel,
  confirmAc,
  dragTicket,
  editPlan,
  getWorkflow,
  markFinding,
  waiveFormal,
  workflowAction,
  type Column,
  type ReviewResult,
  type StepRun,
  type Substate,
  type Workflow,
  type WorkflowAction,
} from '../workflow/workflowApi'
import { InlineRework } from '../workflow/InlineRework'
import { NeedsInputSection } from '../workflow/NeedsInputSection'
import { LiveStepStream } from '../workflow/LiveExplainPanel'
import { focusFirstQuestion, resolvePrimaryAction, submitOverviewForm, type PrimaryActionId } from '../workflow/primaryAction'
import { StartTicketModal } from '../workflow/StartTicketModal'
import { StepProgressBar } from '../workflow/StepProgressBar'
import { SummaryRows } from '../workflow/SummaryRows'
import { TeamPhaseLine } from '../workflow/TeamPhaseLine'
import { ticketStatusMeta } from '../workflow/WorkflowBadge'
import { StepTimeline } from '../workflow/WorkflowResults'
import { CompareVersions } from './CompareVersions'
import { isJiraConnectedEvent, RequirementsSection, TicketAlert, type PanelAlert } from './RequirementsSection'
import { TicketOverflowMenu } from './TicketOverflowMenu'
import { TicketWatch, type TicketWatchSettings } from './TicketWatch'
import { TICKET_EVENTS } from './useTickets'

const WORKFLOW_EVENTS = ['WorkflowChanged', 'WorkflowTeamChanged', 'WorkflowWaitingChanged', 'WorkflowDeliveryChanged'] as const
const SESSION_EVENTS = ['SessionChanged'] as const
const JIRA_CONNECTION_EVENTS = ['JiraConnectionChanged'] as const

function isWorkflowPayload(value: unknown): value is Workflow {
  if (!value || typeof value !== 'object') {
    return false
  }

  const candidate = value as Partial<Workflow>
  return typeof candidate.column === 'string' && Array.isArray(candidate.allowedActions)
}

function isWatchPayload(value: unknown): value is TicketWatchSettings {
  if (!value || typeof value !== 'object') {
    return false
  }

  const candidate = value as Partial<TicketWatchSettings>
  return candidate.mode === 'disabled' || candidate.mode === 'notify' || candidate.mode === 'auto'
}

export interface TicketPanelProps {
  ticketId: string
  projectId: string
  realtime: Realtime | null
  jiraConnected?: boolean
  embedded?: boolean
  /** Suppresses LiveStepStream when another surface (e.g. ChatStream) already renders live step output. */
  suppressLiveStream?: boolean
  startRequestKey?: number
  workflowRefreshKey?: number
  onRemoved?: () => void
  onTicketRefreshed?: () => void
  /** Opens the board-level Ticket Setup Modal for a Backlog ticket. Falls back to an internal modal when omitted. */
  onRequestStart?: () => void
  /** Called when an explicit idle/action step starts without launching a PTY so the dock can focus Logs. */
  onStepStarted?: (column: Column) => void
  /** Active or recent terminal open for this ticket in the dock. */
  activeTerminal?: TerminalDescriptor | null
  /** Focuses the ticket's open terminal tab, launches a terminal, or opens Setup Modal if Backlog. */
  onOpenTerminal?: () => void
  /** Opens the optional custom TerminalLaunchDialog from the overflow menu. */
  onCustomTerminalLaunch?: () => void
  /** Opens Settings -> AI agent -> Tools & permissions. */
  onOpenPermissionsSettings?: () => void
  /** Resumes a structured workflow step or read-only review session in the terminal dock. */
  onResumeSessionInTerminal?: (request: StartTerminalRequest) => Promise<void>
  /** Stops an editing terminal holding the workspace writer lease and wakes the workflow queue. */
  onHandBackTerminal?: (terminalId: string) => Promise<void>
  /** Opens the Verification (Test) tab in the ticket workspace. */
  onOpenVerification?: () => void
  /** Opens the ticket Agents monitor panel. */
  onOpenAgents?: () => void
}

/** Right ticket panel: sticky header (Start / Open terminal / Hand back to workflow + ⋯) and Overview pane only. */
export function TicketPanel({
  ticketId,
  projectId,
  realtime,
  jiraConnected = false,
  embedded = false,
  suppressLiveStream = false,
  startRequestKey = 0,
  workflowRefreshKey = 0,
  onRemoved,
  onTicketRefreshed,
  onRequestStart,
  onStepStarted,
  activeTerminal = null,
  onOpenTerminal,
  onCustomTerminalLaunch,
  onOpenPermissionsSettings,
  onResumeSessionInTerminal,
  onHandBackTerminal,
  onOpenVerification,
  onOpenAgents,
}: TicketPanelProps) {
  const [ticket, setTicket] = useState<TicketDetail | null>(null)
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)
  const [actionAlert, setActionAlert] = useState<PanelAlert | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [startModalOpen, setStartModalOpen] = useState(startRequestKey > 0)
  const [seenStartKey, setSeenStartKey] = useState(startRequestKey)
  const [exportRequested, setExportRequested] = useState(0)
  const [watchNeedsReconnect, setWatchNeedsReconnect] = useState(false)
  const [pendingApprovals, setPendingApprovals] = useState<Array<{ sessionId: string; approval: PendingApproval }>>([])
  const [approvalBusyId, setApprovalBusyId] = useState<string | null>(null)
  const [approvalError, setApprovalError] = useState<string | null>(null)

  const acFormId = useId()
  const answerFormId = useId()

  // A new "Start…" request from a standalone parent reopens the Setup Modal (derived state, no effect).
  if (startRequestKey !== seenStartKey) {
    setSeenStartKey(startRequestKey)

    if (startRequestKey > 0) {
      setStartModalOpen(true)
    }
  }

  const loadTicket = useCallback(() => {
    getTicket(ticketId)
      .then((t) => {
        setTicket(t)
        setLoadError(null)
      })
      .catch((e: unknown) => setLoadError(apiErrorMessage(e, 'Could not load the ticket.')))
  }, [ticketId])

  const loadWorkflow = useCallback(() => {
    getWorkflow(ticketId)
      .then((w) => {
        if (isWorkflowPayload(w)) {
          setWorkflow(w)

          if (w.column !== 'backlog') {
            setStartModalOpen(false)
          }
        }
      })
      .catch(() => {
        // Ticket content remains usable even if workflow data is not yet available.
      })
  }, [ticketId])

  const loadWatchStatus = useCallback(() => {
    api<TicketWatchSettings>(`/api/tickets/${encodeURIComponent(ticketId)}/workflow/watch`)
      .then((value) => {
        if (isWatchPayload(value)) {
          setWatchNeedsReconnect(value.outcome === 'Reconnect required')
        }
      })
      .catch(() => undefined)
  }, [ticketId])

  const loadPendingApprovals = useCallback(() => {
    listTicketSessions(ticketId)
      .then(async (list: Session[]) => {
        if (!Array.isArray(list)) {
          setPendingApprovals([])
          return
        }

        const awaiting = list.filter((s) => s.status === 'awaitingApproval')

        if (awaiting.length === 0) {
          setPendingApprovals([])
          return
        }

        const resolved = await Promise.all(
          awaiting.map(async (session) => {
            const direct = extractPendingApproval(session)

            if (direct) {
              return { sessionId: session.id, approval: direct }
            }

            try {
              const detail = await getSession(session.id)
              const derived = extractPendingApproval(detail.session, detail.events)
              return derived ? { sessionId: session.id, approval: derived } : null
            } catch {
              return null
            }
          }),
        )

        setPendingApprovals(resolved.filter((item): item is { sessionId: string; approval: PendingApproval } => item !== null))
      })
      .catch(() => undefined)
  }, [ticketId])

  useEffect(() => {
    loadTicket()
    loadWorkflow()
    loadWatchStatus()
    loadPendingApprovals()
  }, [loadTicket, loadWorkflow, loadWatchStatus, loadPendingApprovals])

  const lastWorkflowRefreshKey = useRef(workflowRefreshKey)
  useEffect(() => {
    if (workflowRefreshKey !== lastWorkflowRefreshKey.current) {
      lastWorkflowRefreshKey.current = workflowRefreshKey
      loadWorkflow()
    }
  }, [workflowRefreshKey, loadWorkflow])

  const autoHealedRef = useRef<Set<string>>(new Set())
  const onTicketRefreshedRef = useRef(onTicketRefreshed)
  useEffect(() => {
    onTicketRefreshedRef.current = onTicketRefreshed
  }, [onTicketRefreshed])

  // Auto-heal Backlog tickets imported before v0.4.1 whose stored title is still just the issueKey.
  useEffect(() => {
    if (!jiraConnected || !ticket) {
      return undefined
    }

    const currentColumn = (workflow?.column ?? ticket.column ?? 'backlog') as Column

    if (currentColumn !== 'backlog' || ticket.title.trim() !== ticket.issueKey.trim()) {
      return undefined
    }

    if (autoHealedRef.current.has(ticket.id)) {
      return undefined
    }

    autoHealedRef.current.add(ticket.id)
    let cancelled = false

    refreshTicket(ticket.id)
      .then(() => {
        if (cancelled) {
          return
        }

        loadTicket()
        loadWorkflow()
        onTicketRefreshedRef.current?.()
      })
      .catch(() => {
        // Silent best-effort auto-heal; never interrupt viewing the ticket.
      })

    return () => {
      cancelled = true
    }
  }, [jiraConnected, ticket, workflow?.column, loadTicket, loadWorkflow])

  const onSessionChanged = useCallback(
    (events?: EventEnvelope[]) => {
      loadPendingApprovals()

      if (!events || events.some((ev) => !ev.ticketId || ev.ticketId === ticketId)) {
        loadWorkflow()
      }
    },
    [loadPendingApprovals, loadWorkflow, ticketId],
  )

  useRealtimeEvents(realtime, TICKET_EVENTS, projectId, loadTicket)
  useRealtimeEvents(realtime, WORKFLOW_EVENTS, projectId, loadWorkflow)
  useRealtimeEvents(realtime, SESSION_EVENTS, projectId, onSessionChanged)
  useRealtimeEvents(realtime, JIRA_CONNECTION_EVENTS, null, loadWatchStatus)

  // Clear stale Refresh-from-Jira Reconnect required alerts when Jira reconnects.
  useEffect(() => {
    if (!realtime) {
      return undefined
    }

    return realtime.subscribe((batch) => {
      if (batch.some(isJiraConnectedEvent)) {
        setActionAlert((current) => (current?.reauthRequired ? null : current))
      }
    })
  }, [realtime])

  const runWorkflow = useCallback(async (action: () => Promise<Workflow>) => {
    setBusy(true)
    setActionAlert(null)
    setNotice(null)

    try {
      const next = await action()

      if (isWorkflowPayload(next)) {
        setWorkflow(next)

        if (next.column !== 'backlog') {
          setStartModalOpen(false)
        }
      }

      return true
    } catch (e) {
      setActionAlert({
        message: apiErrorMessage(e, 'The action failed.'),
        reauthRequired: false,
      })
      return false
    } finally {
      setBusy(false)
    }
  }, [])

  const handleResolveApproval = useCallback(
    async (sessionId: string, requestId: string, choice: ApprovalChoice) => {
      setApprovalBusyId(requestId)
      setApprovalError(null)

      try {
        await resolveApproval(sessionId, requestId, choice)
        loadPendingApprovals()
        loadWorkflow()
      } catch (e) {
        setApprovalError(apiErrorMessage(e, 'Could not submit the approval decision.'))
      } finally {
        setApprovalBusyId(null)
      }
    },
    [loadPendingApprovals, loadWorkflow],
  )

  const handleResumeSession = useCallback(
    async (request: StartTerminalRequest) => {
      if (!onResumeSessionInTerminal) {
        return
      }

      setBusy(true)
      setActionAlert(null)
      setNotice(null)

      try {
        await onResumeSessionInTerminal(request)
      } catch (e) {
        setActionAlert({
          message: apiErrorMessage(e, 'Could not open session in terminal.'),
          reauthRequired: false,
        })
      } finally {
        setBusy(false)
      }
    },
    [onResumeSessionInTerminal],
  )

  const handleHandBack = useCallback(async () => {
    if (!activeTerminal || !onHandBackTerminal) {
      return
    }

    setBusy(true)
    setActionAlert(null)
    setNotice(null)

    try {
      await onHandBackTerminal(activeTerminal.terminalId)
      setNotice('Handed back to workflow.')
      loadWorkflow()
    } catch (e) {
      setActionAlert({
        message: apiErrorMessage(e, 'Could not hand back to workflow.'),
        reauthRequired: false,
      })
    } finally {
      setBusy(false)
    }
  }, [activeTerminal, onHandBackTerminal, loadWorkflow])

  const handleOpenReviewInTerminal = useCallback(
    (_review: ReviewResult, step: StepRun) => {
      if (!step.sessionId || !onResumeSessionInTerminal) {
        return
      }

      const provider = workflow?.reviewProvider ?? workflow?.codeProvider ?? undefined
      void handleResumeSession({
        provider,
        role: 'review',
        permissionMode: 'readOnly',
        resumeSessionId: step.sessionId,
      })
    },
    [workflow, onResumeSessionInTerminal, handleResumeSession],
  )

  const handleOpenStepInTerminal = useCallback(
    (step: StepRun) => {
      if (!step.sessionId || !onResumeSessionInTerminal) {
        return
      }

      const isReview = step.step === 'codeReview'
      const provider = (isReview ? workflow?.reviewProvider ?? workflow?.codeProvider : workflow?.codeProvider) ?? undefined
      void handleResumeSession(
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
      )
    },
    [workflow, onResumeSessionInTerminal, handleResumeSession],
  )

  const handleRefresh = useCallback(async () => {
    setBusy(true)
    setNotice(null)
    setActionAlert(null)

    try {
      const r = await refreshTicket(ticketId)
      setNotice(r.outcome === 'updated' ? `Jira changed: version ${r.version} created.` : 'Already up to date with Jira.')
      loadTicket()
      loadWorkflow()
    } catch (e) {
      setActionAlert({
        message: apiErrorMessage(e, 'Refresh failed.'),
        reauthRequired: isReauthError(e),
      })
    } finally {
      setBusy(false)
    }
  }, [ticketId, loadTicket, loadWorkflow])

  const handleRemoveTicket = useCallback(async () => {
    if (!window.confirm('Remove this ticket from the board and delete its evidence files? Jira is not changed.')) {
      return
    }

    setBusy(true)
    setActionAlert(null)

    try {
      await removeTicket(ticketId)
      onRemoved?.()
    } catch (e) {
      setActionAlert({
        message: apiErrorMessage(e, 'Could not remove the ticket.'),
        reauthRequired: false,
      })
      setBusy(false)
    }
  }, [ticketId, onRemoved])

  const handleRemoveWorktree = async () => {
    const workspacePath = workflow?.workspacePath

    if (!workspacePath) {
      return
    }

    if (!window.confirm('Remove this ticket worktree from disk? The branch is kept.')) {
      return
    }

    setBusy(true)
    setNotice(null)
    setActionAlert(null)

    try {
      await api<void>(`/api/projects/${encodeURIComponent(projectId)}/git/worktrees/remove`, {
        method: 'POST',
        body: { path: workspacePath },
      })
      setNotice('Worktree removed.')
      loadWorkflow()
    } catch (e) {
      setActionAlert({
        message: apiErrorMessage(e, 'Could not remove the worktree.'),
        reauthRequired: false,
      })
    } finally {
      setBusy(false)
    }
  }

  const handleMoveBack = useCallback(
    (target: Column) => {
      if (window.confirm(`Move this ticket back to ${columnLabel(target)}? The running step stops and a new revision starts.`)) {
        void runWorkflow(() => dragTicket(ticketId, target))
      }
    },
    [ticketId, runWorkflow],
  )

  const handleExportPlan = useCallback(() => {
    setExportRequested((n) => n + 1)
  }, [])

  if (!ticket) {
    return loadError ? (
      <p role="alert" className="flex items-center gap-1.5 p-4 text-ui text-danger">
        <XCircle aria-hidden="true" className="size-4 shrink-0" />
        <span>{loadError}</span>
      </p>
    ) : (
      <p className="flex items-center gap-2 p-4 text-ui text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Loading ticket…
      </p>
    )
  }

  const column = (workflow?.column ?? ticket.column ?? 'backlog') as Column
  const substate = (workflow?.substate ?? ticket.substate ?? 'idle') as Substate
  const status = ticketStatusMeta(column, substate, !!workflow?.waiting, workflow?.skippedSteps)
  const can = (action: WorkflowAction) => !!workflow?.allowedActions.includes(action)
  const colIndex = COLUMNS.findIndex((c) => c.id === column)
  const moveBackTargets = column !== 'backlog' && colIndex > 0 ? COLUMNS.slice(0, colIndex).map((c) => c.id) : []

  const nextAction = resolvePrimaryAction({
    column,
    substate,
    workflow,
    delivery: null,
    startFormVisible: false,
  })
  // In the workspace, the chat and the Plan and Changes panes own every other action.
  const primaryAction = embedded && nextAction?.id !== 'start' && nextAction?.id !== 'confirmAc' ? null : nextAction

  const hasEditingLease =
    !!activeTerminal &&
    isTerminalActive(activeTerminal.status) &&
    activeTerminal.holdsWorkspaceLease &&
    !activeTerminal.isReadOnly

  const canOpenTerminal = !!onOpenTerminal && !embedded
  const pausesWorkflow = hasEditingLease && workflow?.waiting === 'workspaceBusy'

  const insertTicketBrief = async () => {
    if (!activeTerminal || activeTerminal.status !== 'running') {
      return
    }

    // Ticket text is untrusted. Do not pass control sequences or submit an Enter keystroke.
    const criteria = workflow?.acceptanceCriteria?.items ?? ticket.acceptanceCriteria.filter((item) => item.state === 'active')
    const brief = [
      `${ticket.issueKey} — ${ticket.title}`,
      ticket.description,
      ...criteria.map((item) => `${item.key}: ${item.text}`),
    ].filter(Boolean).join(' | ').replace(/[\p{Cc}\p{Zl}\p{Zp}]/gu, ' ').slice(0, 8000)
    setBusy(true)
    setActionAlert(null)
    try {
      onOpenTerminal?.()
      await sendTerminalInput(activeTerminal.terminalId, brief)
      setNotice('Brief inserted. Review it in the terminal and press Enter to send.')
    } catch (error) {
      setActionAlert({ message: apiErrorMessage(error, 'Could not insert the ticket brief.'), reauthRequired: false })
    } finally {
      setBusy(false)
    }
  }

  const openSetup = () => {
    if (onRequestStart) {
      onRequestStart()
    } else {
      setStartModalOpen(true)
    }
  }

  const runPrimary = (id: PrimaryActionId) => {
    switch (id) {
      case 'start':
        openSetup()
        break
      case 'confirmAc':
        submitOverviewForm(acFormId)
        break
      case 'startPlan':
        void runWorkflow(() => dragTicket(ticketId, 'plan')).then((ok) => {
          if (ok) {
            onStepStarted?.('plan')
          }
        })
        break
      case 'answer':
        focusFirstQuestion(answerFormId)
        break
      case 'approve':
        void runWorkflow(() => workflowAction(ticketId, 'approveImplementation')).then((ok) => {
          if (ok) {
            onStepStarted?.(column)
          }
        })
        break
      case 'continue':
        void runWorkflow(() => workflowAction(ticketId, 'continue')).then((ok) => {
          if (ok) {
            onStepStarted?.(column)
          }
        })
        break
      case 'runStep':
      case 'runTests':
        void runWorkflow(() => workflowAction(ticketId, id)).then((ok) => {
          if (ok) {
            onStepStarted?.(column)
          }
        })
        break
      case 'retry':
        void runWorkflow(() => workflowAction(ticketId, 'retry')).then((ok) => {
          if (ok) {
            onStepStarted?.(column)
          }
        })
        break
      case 'commit':
      case 'push':
        break
    }
  }

  const reconnectBanner = actionAlert?.reauthRequired
    ? { message: `Reconnect required — ${actionAlert.message}` }
    : watchNeedsReconnect
      ? {
          message: 'Reconnect required — Jira watcher sign-in expired. Reconnect Jira in Settings.',
        }
      : null

  const canRunTestsInOverflow = can('runTests') && primaryAction?.id !== 'runTests'
  const canRemoveWorktree = !!workflow?.workspacePath && workflow.workspaceMode === 'worktree' && substate !== 'running'

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      {!onRequestStart && column === 'backlog' && (
        <StartTicketModal
          open={startModalOpen}
          projectId={projectId}
          ticketId={ticketId}
          ticketKey={ticket.issueKey}
          ticketTitle={ticket.title}
          jiraConnected={jiraConnected}
          onClose={() => setStartModalOpen(false)}
          onTicketRefreshed={() => {
            loadTicket()
            loadWorkflow()
            onTicketRefreshed?.()
          }}
          onStarted={(next) => {
            setWorkflow(next)
            setStartModalOpen(false)
          }}
        />
      )}

      {/* Sticky Ticket Panel Header (Overview only) */}
      <header className={`@container sticky top-0 z-10 flex shrink-0 flex-col gap-2 px-4 ${embedded ? 'bg-background pt-2' : 'border-b border-border bg-surface py-3'}`}>
        <div className="flex flex-wrap items-center gap-2">
          {!embedded && (
            <>
              <span className="font-mono text-code text-muted-foreground">{ticket.issueKey}</span>
              <OpenInJiraLink url={ticket.jiraUrl} variant="header" />
              <Chip tone={status.tone} icon={status.icon} spin={status.spin}>
                {status.label}
              </Chip>
            </>
          )}
          <div className="ml-auto flex flex-wrap items-center gap-1.5">
            {hasEditingLease && onHandBackTerminal ? (
              <>
                {canOpenTerminal && (
                  <Button variant="secondary" disabled={busy} onClick={onOpenTerminal} className="h-8 px-3 text-ui">
                    <Terminal aria-hidden="true" className="size-3.5" />
                    Open terminal
                  </Button>
                )}
                <Button variant={pausesWorkflow ? 'primary' : 'secondary'} disabled={busy} onClick={() => void handleHandBack()} className="h-8 px-3 text-ui">
                  <RotateCcw aria-hidden="true" className="size-3.5" />
                  Hand back to workflow
                </Button>
                {column === 'explain' && (primaryAction?.id === 'runStep' || primaryAction?.id === 'startPlan') && (
                  <Button variant="primary" disabled={busy} onClick={() => runPrimary(primaryAction.id)} className="h-8 px-3 text-ui">
                    <primaryAction.icon aria-hidden="true" className="size-3.5" />
                    {primaryAction.label}
                  </Button>
                )}
              </>
            ) : primaryAction ? (
              <>
                {canOpenTerminal && (
                  <Button variant="secondary" disabled={busy} onClick={onOpenTerminal} className="h-8 px-3 text-ui">
                    <Terminal aria-hidden="true" className="size-3.5" />
                    Open terminal
                  </Button>
                )}
                <Button
                  variant="primary"
                  disabled={busy || !!primaryAction.disabledReason}
                  aria-describedby={primaryAction.disabledReason ? 'run-step-requirement' : undefined}
                  onClick={() => runPrimary(primaryAction.id)}
                >
                  <primaryAction.icon aria-hidden="true" className="size-4" />
                  {primaryAction.label}
                </Button>
              </>
            ) : canOpenTerminal ? (
              <Button variant="primary" disabled={busy} onClick={onOpenTerminal}>
                <Terminal aria-hidden="true" className="size-4" />
                Open terminal
              </Button>
            ) : null}

            <TicketOverflowMenu
              busy={busy}
              jiraUrl={ticket.jiraUrl}
              canRefresh
              canCancel={can('cancel')}
              canRunTests={canRunTestsInOverflow}
              canExportPlan={!!workflow?.plan && !embedded}
              canRemoveWorktree={canRemoveWorktree}
              moveBackTargets={moveBackTargets}
              onRefresh={() => void handleRefresh()}
              onCancelStep={() => void runWorkflow(() => workflowAction(ticketId, 'cancel'))}
              onRunTests={() => void runWorkflow(() => workflowAction(ticketId, 'runTests'))}
              onExportPlan={handleExportPlan}
              onMoveBack={handleMoveBack}
              onRemoveWorktree={() => void handleRemoveWorktree()}
              onRemoveTicket={() => void handleRemoveTicket()}
              onCustomTerminalLaunch={onCustomTerminalLaunch}
            />
          </div>
        </div>

        {hasEditingLease && activeTerminal.status === 'running' && (
          <Button variant="ghost" disabled={busy} className="h-7 self-start px-2 text-ui" onClick={() => void insertTicketBrief()}>
            Insert ticket brief
          </Button>
        )}

        {!pausesWorkflow && primaryAction?.disabledReason && (
          <p id="run-step-requirement" className="text-ui text-muted-foreground">
            {primaryAction.disabledReason}
          </p>
        )}

        {!embedded && (
          <h2 className="line-clamp-2 font-serif text-title font-medium leading-snug text-foreground" title={ticket.title}>
            {ticket.title}
          </h2>
        )}

        {notice && (
          <p role="status" className="flex items-center gap-1.5 text-meta text-success">
            <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{notice}</span>
          </p>
        )}

        {actionAlert && !actionAlert.reauthRequired && <TicketAlert alert={actionAlert} />}
      </header>

      {/* Overview Content */}
      <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto p-4">
        {/* 1. Horizontal step progress bar */}
        <div className="flex flex-col gap-1.5">
          <StepProgressBar column={column} substate={substate} waiting={!!workflow?.waiting} />
          {workflow?.teamRun && substate === 'running' && workflow.teamRun.step === column && (
            <TeamPhaseLine teamRun={workflow.teamRun} running onOpenAgents={onOpenAgents} />
          )}
          {substate === 'running' && workflow?.waitingDetail && (
            <p className="flex items-center gap-1.5 text-meta text-muted-foreground">
              <Hourglass aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{workflow.waitingDetail}</span>
            </p>
          )}
        </div>

        {/* Editing terminal workspace lease banner (D17 / D33) */}
        {pausesWorkflow && (
          <Card as="section" padding="md" aria-label="Workspace paused by terminal" className="border-warning/45">
            <div className="flex flex-col gap-2">
              <p className="flex items-center gap-1.5 text-ui font-semibold text-foreground">
                <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
                <span>Terminal open · workflow paused</span>
              </p>
              <p className="text-meta text-muted-foreground">
                This editing terminal holds the workspace writer lease. Workflow steps wait until you close it or hand back.
              </p>
            </div>
          </Card>
        )}

        {/* 2. Needs your input (rendered ONLY when action is required) */}
        <NeedsInputSection
          ticketId={ticketId}
          projectId={projectId}
          workflow={workflow}
          busy={busy}
          startFormOpen={false}
          reconnectBanner={reconnectBanner}
          pendingApprovals={pendingApprovals}
          approvalBusyId={approvalBusyId}
          approvalError={approvalError}
          acFormId={acFormId}
          answerFormId={answerFormId}
          onStart={async () => false}
          onCancelStart={() => undefined}
          onConfirmAc={(items) => runWorkflow(() => confirmAc(ticketId, items))}
          onAnswerReview={(answers, target) => runWorkflow(() => answerReview(ticketId, answers, target))}
          onRework={(scope, text) => runWorkflow(() => workflowAction(ticketId, scope ? 'changeScope' : 'changeCode', text))}
          onResolveApproval={handleResolveApproval}
          onOpenTerminal={onOpenTerminal}
          onOpenVerification={onOpenVerification}
          onWaiveFormal={(reason) => runWorkflow(() => waiveFormal(ticketId, reason))}
          onFormalStarted={loadWorkflow}
          criteriaOnly={embedded}
        />

        {/* Live structured-step output (rendered only when not already shown in ChatStream) */}
        {!suppressLiveStream && workflow && workflow.substate === 'running' && (
          <LiveStepStream ticketId={ticketId} workflow={workflow} realtime={realtime} />
        )}

        {/* 3. Expandable summary rows: Explain · Plan · Tests · Code review */}
        <SummaryRows
          ticketId={ticketId}
          workflow={workflow}
          busy={busy}
          exportRequested={exportRequested}
          onSavePlan={(markdown) => runWorkflow(() => editPlan(ticketId, markdown, workflow?.plan?.version))}
          onMarkFinding={(reviewId, findingId, resolved) => void runWorkflow(() => markFinding(ticketId, reviewId, findingId, resolved))}
          onOpenReviewInTerminal={onResumeSessionInTerminal ? handleOpenReviewInTerminal : undefined}
          explainOnly={embedded}
        />

        {/* 4. Jira requirements & AC (collapsed to 4 lines by default) */}
        <RequirementsSection ticket={ticket} workflowAc={workflow?.acceptanceCriteria ?? null} realtime={realtime} />

        {/* 5. Advanced Disclosure */}
        <Disclosure title="Advanced">
          <div className="flex flex-col gap-4">
            {!embedded && workflow && workflow.column !== 'backlog' && workflow.reason !== 'retryBudgetExhausted' && (
              <InlineRework
                busy={busy}
                onSend={(scope, text) => runWorkflow(() => workflowAction(ticketId, scope ? 'changeScope' : 'changeCode', text))}
              />
            )}

            <section aria-label="Workspace details" className="flex flex-col gap-1.5 text-meta">
              <h4 className="text-ui font-semibold text-muted-foreground">Technical details</h4>
              <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
                <dt className="text-muted-foreground">Ticket ID</dt>
                <dd className="break-all font-mono text-code">{ticket.id}</dd>
                <dt className="text-muted-foreground">Ticket version</dt>
                <dd className="font-mono text-code">v{ticket.version}</dd>
                {workflow && (
                  <>
                    <dt className="text-muted-foreground">Revision</dt>
                    <dd className="font-mono text-code">rev {workflow.revision}</dd>
                  </>
                )}
                {workflow?.branch && (
                  <>
                    <dt className="text-muted-foreground">Branch</dt>
                    <dd className="break-all font-mono text-code">
                      {workflow.branch} · {workflow.workspaceMode === 'localBranch' ? 'local branch' : 'worktree'}
                    </dd>
                  </>
                )}
                {workflow?.workspacePath && (
                  <>
                    <dt className="text-muted-foreground">Workspace</dt>
                    <dd className="break-all font-mono text-code">{workflow.workspacePath}</dd>
                  </>
                )}
                {workflow && workflow.column !== 'backlog' && (
                  <>
                    <dt className="text-muted-foreground">Retry budget</dt>
                    <dd className="font-mono text-code">
                      Tests {workflow.budget.testingUsed}/{workflow.budget.limits.testing} · Review {workflow.budget.codeReviewUsed}/
                      {workflow.budget.limits.codeReview} · Rework {workflow.budget.implementationUsed}/{workflow.budget.limits.implementation}
                    </dd>
                  </>
                )}
              </dl>
            </section>

            <TicketWatch ticketId={ticket.id} realtime={realtime} onReconnectChange={setWatchNeedsReconnect} />

            <section aria-label="Agent permissions" className="flex flex-col gap-1.5 rounded-card border border-border bg-card p-3 text-meta">
              <h4 className="flex items-center gap-1.5 text-ui font-semibold text-muted-foreground">
                <ShieldCheck aria-hidden="true" className="size-3.5 shrink-0" />
                <span>Tools &amp; permissions</span>
              </h4>
              <p className="text-meta text-muted-foreground">
                Built-in guardrails and allow/deny rules are managed per project in Settings → AI agent → Tools &amp; permissions.
              </p>
              {onOpenPermissionsSettings && (
                <Button
                  variant="secondary"
                  onClick={onOpenPermissionsSettings}
                  className="mt-0.5 h-7 self-start px-2.5 text-meta"
                >
                  Open permissions settings
                </Button>
              )}
            </section>

            {ticket.versions.length > 1 && (
              <section aria-label="Versions" className="flex flex-col gap-2">
                <h4 className="text-ui font-semibold text-muted-foreground">Versions</h4>
                <CompareVersions key={ticket.version} ticket={ticket} />
                <ol className="flex flex-col gap-1 text-meta">
                  {ticket.versions.map((v) => (
                    <li key={v.number} className="flex gap-2">
                      <span className="w-8 shrink-0 font-mono text-code">v{v.number}</span>
                      <span className="min-w-0 flex-1">{v.changeSummary}</span>
                      <time className="shrink-0 text-muted-foreground" dateTime={new Date(v.createdAt).toISOString()}>
                        {new Date(v.createdAt).toLocaleString()}
                      </time>
                    </li>
                  ))}
                </ol>
              </section>
            )}

            {workflow && workflow.steps.length > 0 && (
              <section aria-label="Activity" className="flex flex-col gap-2">
                <h4 className="text-ui font-semibold text-muted-foreground">Activity</h4>
                <StepTimeline
                  steps={workflow.steps}
                  reviews={workflow.reviews}
                  onOpenStepInTerminal={onResumeSessionInTerminal ? handleOpenStepInTerminal : undefined}
                />
              </section>
            )}
          </div>
        </Disclosure>
      </div>
    </div>
  )
}
