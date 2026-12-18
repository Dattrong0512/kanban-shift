import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { AlertTriangle, Eye, Loader2, RefreshCw, Terminal, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import { Disclosure } from '../../components/Disclosure'
import { formatProviderScope } from '../../lib/agentLabels'
import { ApiError, apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import {
  extractPendingApproval,
  getSession,
  listTicketSessions,
  resolveApproval,
  type ApprovalChoice,
  type Session,
  type SessionEvent,
} from '../../lib/sessions'
import {
  listResumableSessions,
  terminalProviderLabel,
  type ResumableSession,
  type ResumeInfo,
  type StartTerminalRequest,
} from '../../lib/terminals'
import { getWorkflow, type StepRun, type Workflow } from '../../lib/workflow'
import { ApprovalCard } from '../workflow/ApprovalCard'
import { StepHistoryList } from '../workflow/WorkflowResults'

const SESSION_EVENTS = ['SessionChanged', 'TerminalChanged', 'TerminalDismissed'] as const
const WORKFLOW_EVENTS = ['WorkflowChanged'] as const

/** Streaming text and meters are noise in a log; everything else (tools, approvals, errors, results) is kept. */
const HIDDEN_EVENT_TYPES = new Set(['delta', 'usage', 'quota'])

const MAX_SESSIONS = 20

interface ActiveTerminalConflict {
  activeTerminalId: string
  request: StartTerminalRequest
  sourceKey: string
}

function time(at: number | null | undefined): string {
  if (!at) {
    return '—'
  }

  return new Date(at).toLocaleTimeString([], {
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
  })
}

function text(value: unknown): string | null {
  if (typeof value === 'string' && value.trim().length > 0) {
    return value.length > 400 ? `${value.slice(0, 400)}…` : value
  }

  return null
}

function isReviewSession(session: Session): boolean {
  return session.mode === 'review' || session.workflowStep === 'planReview' || session.workflowStep === 'codeReview'
}

function canResumeInTerminal(session: Session): boolean {
  if (session.provider !== 'claudeCode' && session.provider !== 'codex') {
    return false
  }

  return Boolean(session.cliSessionId)
}

function extractActiveTerminalId(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.code !== 'terminal_already_open') {
    return null
  }

  const id = error.data?.activeTerminalId
  return typeof id === 'string' && id.trim().length > 0 ? id.trim() : null
}

/** One readable line per event: the fields that explain what happened, in a fixed order. */
export function summarizeEvent(event: SessionEvent): string {
  const d = event.data ?? {}
  const parts = [
    text(d.toolName) ?? text(d.tool) ?? text(d.name),
    text(d.status),
    text(d.code),
    text(d.reason),
    text(d.message) ?? text(d.text) ?? text(d.detail) ?? text(d.description),
  ].filter((p): p is string => p !== null)
  return parts.join(' · ')
}

function isResumeBlocked(resume: ResumeInfo | null | undefined): boolean {
  if (!resume) {
    return false
  }

  return resume.state !== 'ready' && resume.state !== 'busy'
}

function SessionLog({
  session,
  resumeInfo,
  opening,
  openError,
  onOpenInTerminal,
  onApprovalResolved,
}: {
  session: Session
  resumeInfo?: ResumeInfo | null
  opening: boolean
  openError: string | null
  onOpenInTerminal?: (sourceKey: string, req: StartTerminalRequest, resume?: ResumeInfo | null) => Promise<void>
  onApprovalResolved: () => void
}) {
  const [events, setEvents] = useState<SessionEvent[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [open, setOpen] = useState(session.status === 'failed' || session.status === 'awaitingApproval')
  const [approvalBusy, setApprovalBusy] = useState(false)
  const [approvalError, setApprovalError] = useState<string | null>(null)
  const [reloadTick, setReloadTick] = useState(0)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    let active = true

    getSession(session.id)
      .then((detail) => {
        if (active) {
          setEvents(detail.events.filter((e) => !HIDDEN_EVENT_TYPES.has(e.type)))
          setError(null)
        }
      })
      .catch((e: unknown) => {
        if (active) {
          setError(apiErrorMessage(e, 'Could not load this session log.'))
        }
      })

    return () => {
      active = false
    }
  }, [open, session.id, session.lastSeq, reloadTick])

  const review = isReviewSession(session)
  const roleLabel = review ? 'Review agent' : 'Code agent'
  const title = `${time(session.createdAt)} · ${formatProviderScope(null, session.provider)} · ${roleLabel}`
  const summary = session.statusCode ? `${session.status} (${session.statusCode})` : session.status
  const resumable = Boolean(onOpenInTerminal) && canResumeInTerminal(session)
  const resumeBlocked = isResumeBlocked(resumeInfo)
  const pendingApproval = extractPendingApproval(session, events ?? undefined)

  const handleOpenInTerminal = async () => {
    if (!onOpenInTerminal || opening || resumeBlocked) {
      return
    }

    const request: StartTerminalRequest = review
      ? {
          provider: session.provider,
          role: 'review',
          permissionMode: 'readOnly',
          resumeSessionId: session.id,
          cliSessionId: session.cliSessionId ?? undefined,
        }
      : {
          provider: session.provider,
          role: 'code',
          resumeSessionId: session.id,
          cliSessionId: session.cliSessionId ?? undefined,
        }

    await onOpenInTerminal(`session:${session.id}`, request, resumeInfo)
  }

  const handleDecideApproval = async (sessionId: string, requestId: string, choice: ApprovalChoice) => {
    setApprovalBusy(true)
    setApprovalError(null)

    try {
      await resolveApproval(sessionId, requestId, choice)
      setReloadTick((t) => t + 1)
      onApprovalResolved()
    } catch (e) {
      setApprovalError(apiErrorMessage(e, 'Could not submit the approval decision.'))
    } finally {
      setApprovalBusy(false)
    }
  }

  return (
    <div className="flex flex-col gap-1.5">
      <Disclosure title={title} summary={summary} open={open} onOpenChange={setOpen}>
        <div className="flex flex-col gap-2 text-[12.5px]">
          {pendingApproval && (
            <ApprovalCard
              sessionId={session.id}
              approval={pendingApproval}
              busy={approvalBusy}
              error={approvalError}
              onDecide={handleDecideApproval}
            />
          )}
          {resumable && (
            <div className="flex flex-wrap items-center gap-2">
              <Button
                variant="secondary"
                disabled={opening || resumeBlocked}
                title={resumeBlocked && resumeInfo?.reason ? resumeInfo.reason : undefined}
                onClick={() => void handleOpenInTerminal()}
                className="h-7 px-2.5 text-[12px]"
              >
                {opening ? (
                  <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                ) : (
                  <Terminal aria-hidden="true" className="size-3.5" />
                )}
                {opening ? 'Opening…' : 'Open in terminal'}
              </Button>
              {review && (
                <span className="inline-flex items-center gap-1 text-[12px] text-muted-foreground">
                  <Eye aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
                  <span>Read-only · does not change the verdict</span>
                </span>
              )}
              {resumeBlocked && resumeInfo?.reason && (
                <span className="inline-flex items-center gap-1 text-[12px] text-muted-foreground">
                  <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
                  <span>{resumeInfo.reason}</span>
                </span>
              )}
              {openError && (
                <span role="alert" className="inline-flex items-center gap-1.5 text-[12px] text-danger">
                  <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{openError}</span>
                </span>
              )}
            </div>
          )}
          {session.statusDetail && <p className={session.status === 'failed' ? 'text-danger' : 'text-muted-foreground'}>{session.statusDetail}</p>}
          {error && (
            <p role="alert" className="flex items-center gap-1.5 text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{error}</span>
            </p>
          )}
          {!events && !error && <p className="text-muted-foreground">Loading…</p>}
          {events && events.length === 0 && <p className="text-muted-foreground">No events.</p>}
          {events && events.length > 0 && (
            <ol aria-label={`Session ${session.id} events`} className="flex flex-col gap-0.5 font-mono text-[12px]">
              {events.map((e) => (
                <li key={e.seq} className={`flex gap-2 ${e.type === 'error' || e.data?.isError === true ? 'text-danger' : ''}`}>
                  <span className="shrink-0 text-muted-foreground">{time(e.at)}</span>
                  <span className="shrink-0 font-semibold">{e.type}</span>
                  <span className="min-w-0 break-words">{summarizeEvent(e)}</span>
                </li>
              ))}
            </ol>
          )}
        </div>
      </Disclosure>
    </div>
  )
}

function TerminalConflictDialog({
  conflict,
  busy,
  error,
  onGoToOpen,
  onStopAndResume,
  onCancel,
}: {
  conflict: ActiveTerminalConflict | null
  busy: boolean
  error: string | null
  onGoToOpen: (terminalId: string) => void
  onStopAndResume: (conflict: ActiveTerminalConflict) => void
  onCancel: () => void
}) {
  const cancelRef = useRef<HTMLButtonElement>(null)
  const busyRef = useRef(busy)
  const onCancelRef = useRef(onCancel)

  useEffect(() => {
    busyRef.current = busy
    onCancelRef.current = onCancel
  }, [busy, onCancel])

  useEffect(() => {
    if (!conflict) {
      return undefined
    }

    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null
    cancelRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !busyRef.current) {
        e.preventDefault()
        onCancelRef.current()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previous && previous.isConnected) {
        previous.focus()
      }
    }
  }, [conflict])

  if (!conflict) {
    return null
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="terminal-conflict-title"
        aria-describedby="terminal-conflict-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex flex-col gap-1">
            <h2 id="terminal-conflict-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Another terminal is open
            </h2>
            <p id="terminal-conflict-body" className="text-[13px] leading-relaxed text-muted-foreground">
              This ticket already has a running terminal. Switch to it, or stop it and resume this session.
            </p>
          </div>
        </div>

        {error && (
          <p role="alert" className="flex items-center gap-1.5 text-[12.5px] text-danger">
            <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{error}</span>
          </p>
        )}

        <div className="flex flex-wrap justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="ghost" disabled={busy} onClick={onCancel} className="h-8 px-3 text-[12.5px]">
            Cancel
          </Button>
          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => onGoToOpen(conflict.activeTerminalId)}
            className="h-8 px-3 text-[12.5px]"
          >
            Go to open terminal
          </Button>
          <Button
            variant="primary"
            disabled={busy}
            onClick={() => onStopAndResume(conflict)}
            className="h-8 px-3 text-[12.5px]"
          >
            {busy && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
            Stop it and resume this one
          </Button>
        </div>
      </section>
    </div>
  )
}

/** Ticket Logs view: workflow step results and every Code & Review agent session's events, with `Open in terminal` resume. */
export function TicketLogs({
  ticketId,
  ticketKey = null,
  projectId,
  realtime,
  onOpenInTerminal,
  onFocusTerminal,
}: {
  ticketId: string
  ticketKey?: string | null
  projectId: string | null
  realtime: Realtime | null
  onOpenInTerminal?: (req: StartTerminalRequest) => void | Promise<void>
  onFocusTerminal?: (terminalId: string) => void
  onStopTerminal?: (terminalId: string) => Promise<unknown>
}) {
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [sessions, setSessions] = useState<Session[] | null>(null)
  const [resumable, setResumable] = useState<ResumableSession[]>([])
  const [error, setError] = useState<string | null>(null)
  const [loading, setLoading] = useState(false)
  const [openingKey, setOpeningKey] = useState<string | null>(null)
  const [openError, setOpenError] = useState<{ key: string; message: string } | null>(null)
  const [conflict, setConflict] = useState<ActiveTerminalConflict | null>(null)
  const [replacingConflict, setReplacingConflict] = useState(false)
  const [conflictError, setConflictError] = useState<string | null>(null)

  const load = useCallback(
    () =>
      listTicketSessions(ticketId)
        .then((list) => {
          setSessions([...list].sort((a, b) => b.createdAt - a.createdAt).slice(0, MAX_SESSIONS))
          setError(null)
        })
        .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load the logs.'))),
    [ticketId],
  )

  const loadResumable = useCallback(
    () =>
      listResumableSessions(ticketId)
        .then((list) => setResumable(list))
        .catch(() => setResumable([])),
    [ticketId],
  )

  const loadWorkflow = useCallback(
    () =>
      getWorkflow(ticketId)
        .then((w) => setWorkflow(Array.isArray(w?.steps) ? w : null))
        .catch(() => setWorkflow(null)),
    [ticketId],
  )

  const refresh = () => {
    setLoading(true)
    void Promise.all([load(), loadResumable(), loadWorkflow()]).finally(() => setLoading(false))
  }

  useEffect(() => {
    void load()
    void loadResumable()
    void loadWorkflow()
  }, [load, loadResumable, loadWorkflow])

  const handleSessionOrTerminalEvent = useCallback(() => {
    void load()
    void loadResumable()
  }, [load, loadResumable])

  useRealtimeEvents(realtime, SESSION_EVENTS, projectId, handleSessionOrTerminalEvent)
  useRealtimeEvents(realtime, WORKFLOW_EVENTS, projectId, loadWorkflow)

  const resumableById = useMemo(() => {
    const map = new Map<string, ResumableSession>()

    for (const item of resumable) {
      map.set(item.id, item)
    }

    return map
  }, [resumable])

  const terminalHistory = useMemo(
    () => resumable.filter((item) => item.source === 'terminal' && Boolean(item.cliSessionId)),
    [resumable],
  )

  const attemptOpenInTerminal = useCallback(
    async (sourceKey: string, request: StartTerminalRequest, resume?: ResumeInfo | null) => {
      if (!onOpenInTerminal) {
        return
      }

      if (resume?.state === 'busy' && resume.activeTerminalId) {
        setConflictError(null)
        setConflict({ activeTerminalId: resume.activeTerminalId, request, sourceKey })
        return
      }

      if (isResumeBlocked(resume)) {
        setOpenError({
          key: sourceKey,
          message: resume?.reason ?? 'This session cannot be resumed right now.',
        })
        return
      }

      setOpeningKey(sourceKey)
      setOpenError((prev) => (prev?.key === sourceKey ? null : prev))

      try {
        await onOpenInTerminal(request)
      } catch (e: unknown) {
        const activeTerminalId = extractActiveTerminalId(e)

        if (activeTerminalId) {
          setConflictError(null)
          setConflict({ activeTerminalId, request, sourceKey })
        } else {
          setOpenError({
            key: sourceKey,
            message: apiErrorMessage(e, 'Could not open this session in a terminal.'),
          })
        }
      } finally {
        setOpeningKey((prev) => (prev === sourceKey ? null : prev))
      }
    },
    [onOpenInTerminal],
  )

  const handleOpenStepInTerminal = useCallback(
    async (step: StepRun) => {
      if (!onOpenInTerminal || !step.sessionId) {
        return
      }

      const matched = sessions?.find((s) => s.id === step.sessionId)
      const isReview = step.step === 'planReview' || step.step === 'codeReview' || (matched ? isReviewSession(matched) : false)
      const provider = matched?.provider ?? (isReview ? workflow?.reviewProvider ?? workflow?.codeProvider : workflow?.codeProvider) ?? undefined

      const request: StartTerminalRequest = isReview
        ? {
            provider,
            role: 'review',
            permissionMode: 'readOnly',
            resumeSessionId: step.sessionId,
            cliSessionId: matched?.cliSessionId ?? undefined,
          }
        : {
            provider,
            role: 'code',
            resumeSessionId: step.sessionId,
            cliSessionId: matched?.cliSessionId ?? undefined,
          }

      const resume = resumableById.get(step.sessionId)?.resume ?? null
      await attemptOpenInTerminal(`step:${step.id}`, request, resume)
    },
    [onOpenInTerminal, sessions, workflow, resumableById, attemptOpenInTerminal],
  )

  const handleGoToOpenTerminal = (terminalId: string) => {
    setConflict(null)
    setConflictError(null)
    onFocusTerminal?.(terminalId)
  }

  const handleStopAndResume = async (activeConflict: ActiveTerminalConflict) => {
    if (!onOpenInTerminal) {
      return
    }

    setReplacingConflict(true)
    setConflictError(null)

    try {
      // Atomic server-side replacement transfers the workspace writer lease & slot continuously before stopping the old terminal.
      await onOpenInTerminal({
        ...activeConflict.request,
        replaceTerminalId: activeConflict.activeTerminalId,
      })
      setConflict(null)
    } catch (e: unknown) {
      setConflictError(apiErrorMessage(e, 'Could not stop the active terminal and resume this session.'))
    } finally {
      setReplacingConflict(false)
    }
  }

  const openingStepId = openingKey?.startsWith('step:') ? openingKey.slice('step:'.length) : null
  const stepError =
    openError && openError.key.startsWith('step:')
      ? { stepId: openError.key.slice('step:'.length), message: openError.message }
      : null

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-3 overflow-y-auto px-4 py-3">
      <div className="flex items-center justify-between gap-2">
        <h3 className="flex items-center gap-2 text-[13px] font-semibold text-muted-foreground">
          <span>Logs</span>
          {ticketKey && <span className="font-mono text-[12px] font-normal text-foreground">{ticketKey}</span>}
        </h3>
        <Button variant="secondary" onClick={refresh} disabled={loading} className="h-8 px-3 text-[13px]">
          {loading ? (
            <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
          ) : (
            <RefreshCw aria-hidden="true" className="size-3.5" />
          )}
          Refresh
        </Button>
      </div>

      {error && (
        <p role="alert" className="flex items-center gap-1.5 text-[13px] text-danger">
          <XCircle aria-hidden="true" className="size-4 shrink-0" />
          <span>{error}</span>
        </p>
      )}

      {workflow && workflow.steps.length > 0 && (
        <section aria-label="Step log" className="flex flex-col gap-2">
          <h4 className="text-[13px] font-semibold text-muted-foreground">Steps</h4>
          <StepHistoryList
            steps={workflow.steps}
            openingStepId={openingStepId}
            stepError={stepError}
            onOpenStepInTerminal={onOpenInTerminal ? handleOpenStepInTerminal : undefined}
          />
        </section>
      )}

      {terminalHistory.length > 0 && (
        <section aria-label="Resumable terminal sessions" className="flex flex-col gap-1.5">
          <h4 className="text-[13px] font-semibold text-muted-foreground">Terminal sessions</h4>
          {terminalHistory.map((item) => {
            const key = `term:${item.id}`
            const blocked = isResumeBlocked(item.resume)
            const opening = openingKey === key
            const itemError = openError?.key === key ? openError.message : null
            const isReview = item.role === 'review'

            return (
              <div
                key={item.id}
                className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[12.5px]"
              >
                <div className="flex min-w-0 flex-col gap-0.5">
                  <span className="font-medium text-foreground">
                    {time(item.startedAt)} · {terminalProviderLabel(item.provider)}
                    {item.model ? ` · ${item.model}` : ''}
                    {isReview ? ' · Review' : ''}
                  </span>
                  {item.lastLine && <span className="truncate font-mono text-[12px] text-muted-foreground">{item.lastLine}</span>}
                  {blocked && item.resume.reason && (
                    <span className="inline-flex items-center gap-1 text-[12px] text-muted-foreground">
                      <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
                      <span>{item.resume.reason}</span>
                    </span>
                  )}
                  {itemError && (
                    <span role="alert" className="inline-flex items-center gap-1 text-[12px] text-danger">
                      <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>{itemError}</span>
                    </span>
                  )}
                </div>
                {onOpenInTerminal && (
                  <Button
                    variant="secondary"
                    disabled={opening || blocked}
                    title={blocked && item.resume.reason ? item.resume.reason : undefined}
                    onClick={() =>
                      void attemptOpenInTerminal(
                        key,
                        {
                          provider: item.provider,
                          model: item.model ?? undefined,
                          effort: item.effort ?? undefined,
                          role: isReview ? 'review' : 'code',
                          permissionMode: isReview ? 'readOnly' : undefined,
                          cliSessionId: item.cliSessionId ?? undefined,
                        },
                        item.resume,
                      )
                    }
                    className="h-7 px-2.5 text-[12px]"
                  >
                    {opening ? (
                      <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <Terminal aria-hidden="true" className="size-3.5" />
                    )}
                    {opening ? 'Opening…' : 'Resume in terminal'}
                  </Button>
                )}
              </div>
            )
          })}
        </section>
      )}

      <section aria-label="Agent session logs" className="flex flex-col gap-2">
        <h4 className="text-[13px] font-semibold text-muted-foreground">Agent sessions</h4>
        {sessions === null && !error && <p className="text-[13px] text-muted-foreground">Loading…</p>}
        {sessions && sessions.length === 0 && <p className="text-[13px] text-muted-foreground">No agent sessions yet.</p>}
        {sessions?.map((s) => (
          <SessionLog
            key={s.id}
            session={s}
            resumeInfo={resumableById.get(s.id)?.resume ?? null}
            opening={openingKey === `session:${s.id}`}
            openError={openError?.key === `session:${s.id}` ? openError.message : null}
            onOpenInTerminal={onOpenInTerminal ? attemptOpenInTerminal : undefined}
            onApprovalResolved={() => {
              void load()
              void loadResumable()
              void loadWorkflow()
            }}
          />
        ))}
      </section>

      <TerminalConflictDialog
        conflict={conflict}
        busy={replacingConflict}
        error={conflictError}
        onGoToOpen={handleGoToOpenTerminal}
        onStopAndResume={(active) => void handleStopAndResume(active)}
        onCancel={() => {
          setConflict(null)
          setConflictError(null)
        }}
      />
    </div>
  )
}
