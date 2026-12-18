import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  AlertTriangle,
  ChevronDown,
  History,
  Loader2,
  LogIn,
  Plus,
  RotateCcw,
  XCircle,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { ApiError, apiErrorMessage } from '../../lib/api'
import type { ProviderKind } from '../../lib/providers'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import {
  listResumableSessions,
  terminalProviderLabel,
  type ResumableSession,
  type StartTerminalRequest,
} from '../../lib/terminals'
import { formatShortModel } from '../../lib/agents'

const SESSION_REFRESH_EVENTS = ['ProviderChanged', 'TerminalChanged', 'TerminalDismissed', 'SessionChanged'] as const

const WORKFLOW_STEP_LABEL: Record<string, string> = {
  explain: 'Explain',
  plan: 'Plan',
  planReview: 'Plan Review',
  implement: 'Implement',
  testing: 'Testing',
  codeReview: 'Code Review',
}

export interface SessionsMenuProps {
  ticketId: string | null
  ticketKey: string | null
  projectId: string | null
  realtime: Realtime | null
  openDownward?: boolean
  onResumeSession: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onFocusTerminal: (terminalId: string) => void
  onSignIn: (provider: ProviderKind) => Promise<void>
  onNewSession?: (ticketId: string) => void
}

interface BusyConflict {
  activeTerminalId: string
  request: StartTerminalRequest
  sessionId: string
}

function formatRelativeTime(timestampMs: number | null, nowMs: number): string {
  if (!timestampMs || timestampMs <= 0) {
    return ''
  }

  const diffSec = Math.max(0, Math.floor((nowMs - timestampMs) / 1000))

  if (diffSec < 60) {
    return 'just now'
  }

  const diffMin = Math.floor(diffSec / 60)

  if (diffMin < 60) {
    return `${diffMin}m ago`
  }

  const diffHours = Math.floor(diffMin / 60)

  if (diffHours < 24) {
    return `${diffHours}h ago`
  }

  const diffDays = Math.floor(diffHours / 24)
  return `${diffDays}d ago`
}

function sessionRoleText(item: ResumableSession): string {
  if (item.workflowStep && WORKFLOW_STEP_LABEL[item.workflowStep]) {
    return WORKFLOW_STEP_LABEL[item.workflowStep]!
  }

  if (item.role.toLowerCase() === 'review') {
    return 'Review'
  }

  return 'Code'
}

function buildResumeRequest(item: ResumableSession): StartTerminalRequest {
  const isReview =
    item.role.toLowerCase() === 'review' ||
    item.workflowStep === 'planReview' ||
    item.workflowStep === 'codeReview'

  return {
    provider: item.provider,
    model: item.model ?? undefined,
    effort: item.effort ?? undefined,
    role: isReview ? 'review' : 'code',
    permissionMode: isReview ? 'readOnly' : undefined,
    resumeSessionId: item.source === 'workflow' ? item.id : undefined,
    cliSessionId: item.cliSessionId ?? undefined,
  }
}

function extractConflictTerminalId(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.code !== 'terminal_already_open') {
    return null
  }

  const id = error.data?.activeTerminalId
  return typeof id === 'string' && id.trim().length > 0 ? id.trim() : null
}

/**
 * `Sessions ▾` dropdown in the dock tab bar.
 * Powered by `GET /api/tickets/{ticketId}/resumable-sessions` (PR4), ordered newest first,
 * with every action driven strictly by server-assessed `resume.state`.
 */
export function SessionsMenu({
  ticketId,
  ticketKey,
  projectId,
  realtime,
  openDownward = false,
  onResumeSession,
  onFocusTerminal,
  onSignIn,
  onNewSession,
}: SessionsMenuProps) {
  const [open, setOpen] = useState(false)
  const [loading, setLoading] = useState(false)
  const [sessions, setSessions] = useState<ResumableSession[]>([])
  const [error, setError] = useState<string | null>(null)
  const [busyId, setBusyId] = useState<string | null>(null)
  const [rowError, setRowError] = useState<{ id: string; message: string } | null>(null)
  const [signInNotice, setSignInNotice] = useState<string | null>(null)
  const [conflict, setConflict] = useState<BusyConflict | null>(null)
  const [replacingConflict, setReplacingConflict] = useState(false)
  const [conflictError, setConflictError] = useState<string | null>(null)
  const [nowMs, setNowMs] = useState<number>(() => Date.now())

  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const requestIdRef = useRef(0)

  const fetchSessions = useCallback(() => {
    if (!ticketId) {
      setSessions([])
      setError(null)
      return
    }

    const reqId = ++requestIdRef.current
    setLoading(true)
    setError(null)

    void listResumableSessions(ticketId)
      .then((list) => {
        if (reqId !== requestIdRef.current) {
          return
        }

        const sorted = [...list].sort(
          (a, b) => (b.endedAt ?? b.startedAt ?? 0) - (a.endedAt ?? a.startedAt ?? 0),
        )
        setSessions(sorted)
        setNowMs(Date.now())
      })
      .catch((e: unknown) => {
        if (reqId !== requestIdRef.current) {
          return
        }

        setError(apiErrorMessage(e, 'Could not load previous sessions.'))
      })
      .finally(() => {
        if (reqId === requestIdRef.current) {
          setLoading(false)
        }
      })
  }, [ticketId])

  const handleToggle = () => {
    if (!ticketId) {
      return
    }

    if (open) {
      setOpen(false)
      return
    }

    setOpen(true)
    setRowError(null)
    setSignInNotice(null)
    fetchSessions()
  }

  const handleRealtimeRefresh = useCallback(() => {
    if (!open || !ticketId) {
      return
    }

    setSignInNotice(null)
    fetchSessions()
  }, [open, ticketId, fetchSessions])

  useRealtimeEvents(open ? realtime : null, SESSION_REFRESH_EVENTS, null, handleRealtimeRefresh)
  useRealtimeEvents(open ? realtime : null, SESSION_REFRESH_EVENTS, projectId, handleRealtimeRefresh)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (e: MouseEvent) => {
      if (containerRef.current && !containerRef.current.contains(e.target as Node)) {
        setOpen(false)
      }
    }

    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !conflict) {
        e.preventDefault()
        setOpen(false)
        triggerRef.current?.focus()
      }
    }

    document.addEventListener('mousedown', onMouseDown)
    document.addEventListener('keydown', onKeyDown)
    return () => {
      document.removeEventListener('mousedown', onMouseDown)
      document.removeEventListener('keydown', onKeyDown)
    }
  }, [open, conflict])

  const sortedSessions = useMemo(() => sessions, [sessions])

  const handleResumeClick = async (item: ResumableSession) => {
    if (!ticketId) {
      return
    }

    const request = buildResumeRequest(item)
    setRowError(null)

    if (item.resume.state === 'busy' && item.resume.activeTerminalId) {
      setConflictError(null)
      setConflict({
        activeTerminalId: item.resume.activeTerminalId,
        request,
        sessionId: item.id,
      })
      return
    }

    if (item.resume.state !== 'ready') {
      return
    }

    setBusyId(item.id)

    try {
      await onResumeSession(ticketId, request)
      setOpen(false)
    } catch (e: unknown) {
      const conflictId = extractConflictTerminalId(e)

      if (conflictId) {
        setConflictError(null)
        setConflict({
          activeTerminalId: conflictId,
          request,
          sessionId: item.id,
        })
      } else {
        setRowError({
          id: item.id,
          message: apiErrorMessage(e, 'Could not resume this session.'),
        })
      }
    } finally {
      setBusyId((prev) => (prev === item.id ? null : prev))
    }
  }

  const handleSignInClick = async (item: ResumableSession) => {
    setBusyId(item.id)
    setRowError(null)

    try {
      await onSignIn(item.provider)
      setSignInNotice(
        `Opened ${terminalProviderLabel(item.provider)} login. This list updates automatically once you sign in.`,
      )
    } catch (e: unknown) {
      setRowError({
        id: item.id,
        message: apiErrorMessage(e, 'Could not open provider sign-in.'),
      })
    } finally {
      setBusyId((prev) => (prev === item.id ? null : prev))
    }
  }

  const handleGoToOpen = (activeTerminalId: string) => {
    setConflict(null)
    setConflictError(null)
    setOpen(false)
    onFocusTerminal(activeTerminalId)
  }

  const handleStopAndResume = async (activeConflict: BusyConflict) => {
    if (!ticketId) {
      return
    }

    setReplacingConflict(true)
    setConflictError(null)

    try {
      await onResumeSession(ticketId, {
        ...activeConflict.request,
        replaceTerminalId: activeConflict.activeTerminalId,
      })
      setConflict(null)
      setOpen(false)
    } catch (e: unknown) {
      setConflictError(apiErrorMessage(e, 'Could not stop the open terminal and resume this session.'))
    } finally {
      setReplacingConflict(false)
    }
  }

  return (
    <div ref={containerRef} className="relative shrink-0">
      <button
        ref={triggerRef}
        type="button"
        disabled={!ticketId}
        aria-haspopup="menu"
        aria-expanded={open}
        aria-label={ticketKey ? `Sessions for ${ticketKey}` : 'Sessions'}
        title={ticketKey ? `Previous sessions for ${ticketKey}` : 'Select a ticket to view previous sessions'}
        onClick={handleToggle}
        className="inline-flex h-7 shrink-0 cursor-pointer items-center gap-1 whitespace-nowrap rounded-pill px-2 text-[12px] font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
      >
        <History aria-hidden="true" className="size-3.5 shrink-0" />
        <span>Sessions</span>
        <ChevronDown aria-hidden="true" className="size-3 shrink-0" />
      </button>

      {open && (
        <div
          role="dialog"
          aria-label="Resumable sessions"
          className={`absolute right-0 z-40 flex max-h-[340px] w-[360px] max-w-[calc(100vw-24px)] flex-col overflow-hidden rounded-card border border-border bg-card shadow-card-drag ${
            openDownward ? 'top-full mt-1.5' : 'bottom-full mb-1.5'
          }`}
        >
          <div className="flex items-center justify-between gap-2 border-b border-border bg-surface px-3 py-2">
            <span className="truncate text-[12.5px] font-semibold text-foreground">
              Sessions{ticketKey ? ` · ${ticketKey}` : ''}
            </span>
            <button
              type="button"
              onClick={fetchSessions}
              disabled={loading}
              aria-label="Refresh sessions"
              className="inline-flex h-6 cursor-pointer items-center gap-1 rounded-pill px-2 text-[12px] text-muted-foreground hover:bg-muted hover:text-foreground disabled:opacity-50"
            >
              {loading ? (
                <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" />
              ) : (
                <RotateCcw aria-hidden="true" className="size-3" />
              )}
              <span>Refresh</span>
            </button>
          </div>

          {signInNotice && (
            <div role="status" className="border-b border-border bg-surface/80 px-3 py-1.5 text-[12px] text-muted-foreground">
              {signInNotice}
            </div>
          )}

          <div className="flex min-h-0 flex-1 flex-col divide-y divide-border overflow-y-auto">
            {loading && sortedSessions.length === 0 && (
              <p className="flex items-center gap-2 px-3 py-3 text-[12.5px] text-muted-foreground">
                <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                <span>Loading sessions…</span>
              </p>
            )}

            {error && (
              <div role="alert" className="flex items-center justify-between gap-2 px-3 py-3 text-[12.5px] text-danger">
                <span className="flex items-center gap-1.5">
                  <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{error}</span>
                </span>
                <Button variant="secondary" onClick={fetchSessions} className="h-7 px-2.5 text-[12px]">
                  Retry
                </Button>
              </div>
            )}

            {!loading && !error && sortedSessions.length === 0 && (
              <p className="px-3 py-3 text-[12.5px] text-muted-foreground">
                No previous sessions for {ticketKey ?? 'this ticket'} yet.
              </p>
            )}

            {sortedSessions.map((item) => {
              const state = item.resume.state
              const isBusy = busyId === item.id
              const isBlocked =
                state === 'transcript_missing' || state === 'workspace_missing' || state === 'unsupported'
              const relTime = formatRelativeTime(item.endedAt ?? item.startedAt, nowMs)
              const shortModel = formatShortModel(item.model)
              const itemError = rowError?.id === item.id ? rowError.message : null

              return (
                <div key={`${item.source}:${item.id}`} className="flex flex-col gap-1.5 px-3 py-2.5 text-[12px]">
                  <div className="flex items-start justify-between gap-2">
                    <div className="flex min-w-0 flex-col gap-0.5">
                      <div className="flex flex-wrap items-center gap-1 text-foreground">
                        <span className="font-semibold">{terminalProviderLabel(item.provider)}</span>
                        <span className="text-muted-foreground">·</span>
                        <span className="text-muted-foreground">{sessionRoleText(item)}</span>
                        {shortModel && (
                          <>
                            <span className="text-muted-foreground">·</span>
                            <span className="font-mono text-[12px] text-muted-foreground">{shortModel}</span>
                          </>
                        )}
                        {relTime && (
                          <>
                            <span className="text-muted-foreground">·</span>
                            <span className="text-muted-foreground">{relTime}</span>
                          </>
                        )}
                      </div>

                      {item.lastLine && (
                        <p className="line-clamp-2 font-mono text-[12px] text-muted-foreground" title={item.lastLine}>
                          {item.lastLine}
                        </p>
                      )}
                    </div>

                    <div className="flex shrink-0 items-center gap-1">
                      {state === 'signed_out' ? (
                        <Button
                          variant="secondary"
                          disabled={isBusy}
                          onClick={() => void handleSignInClick(item)}
                          className="h-7 px-2.5 text-[12px]"
                        >
                          {isBusy ? (
                            <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" />
                          ) : (
                            <LogIn aria-hidden="true" className="size-3" />
                          )}
                          <span>Sign in</span>
                        </Button>
                      ) : (
                        <Button
                          variant={state === 'ready' ? 'primary' : 'secondary'}
                          disabled={isBusy || isBlocked}
                          title={isBlocked && item.resume.reason ? item.resume.reason : undefined}
                          onClick={() => void handleResumeClick(item)}
                          className="h-7 px-2.5 text-[12px]"
                        >
                          {isBusy ? (
                            <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" />
                          ) : (
                            <RotateCcw aria-hidden="true" className="size-3" />
                          )}
                          <span>Resume</span>
                        </Button>
                      )}
                    </div>
                  </div>

                  {isBlocked && item.resume.reason && (
                    <div className="flex flex-wrap items-center justify-between gap-2 text-[12px] text-muted-foreground">
                      <span className="inline-flex items-center gap-1">
                        <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
                        <span>{item.resume.reason}</span>
                      </span>
                      {state === 'transcript_missing' && onNewSession && ticketId && (
                        <button
                          type="button"
                          onClick={() => {
                            setOpen(false)
                            onNewSession(ticketId)
                          }}
                          className="inline-flex cursor-pointer items-center gap-1 rounded-pill px-2 py-0.5 text-[12px] font-medium text-link hover:bg-muted"
                        >
                          <Plus aria-hidden="true" className="size-3" />
                          <span>New session</span>
                        </button>
                      )}
                    </div>
                  )}

                  {state === 'signed_out' && item.resume.reason && (
                    <p className="inline-flex items-center gap-1 text-[12px] text-warning">
                      <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>{item.resume.reason}</span>
                    </p>
                  )}

                  {itemError && (
                    <p role="alert" className="inline-flex items-center gap-1 text-[12px] text-danger">
                      <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>{itemError}</span>
                    </p>
                  )}
                </div>
              )
            })}
          </div>
        </div>
      )}

      <SessionsConflictDialog
        conflict={conflict}
        busy={replacingConflict}
        error={conflictError}
        onGoToOpen={handleGoToOpen}
        onStopAndResume={(active) => void handleStopAndResume(active)}
        onCancel={() => {
          setConflict(null)
          setConflictError(null)
        }}
      />
    </div>
  )
}

function SessionsConflictDialog({
  conflict,
  busy,
  error,
  onGoToOpen,
  onStopAndResume,
  onCancel,
}: {
  conflict: BusyConflict | null
  busy: boolean
  error: string | null
  onGoToOpen: (terminalId: string) => void
  onStopAndResume: (conflict: BusyConflict) => void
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
        aria-labelledby="sessions-conflict-title"
        aria-describedby="sessions-conflict-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex flex-col gap-1">
            <h2 id="sessions-conflict-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Another terminal is open
            </h2>
            <p id="sessions-conflict-body" className="text-[13px] leading-relaxed text-muted-foreground">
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
            <span>Stop it and resume this one</span>
          </Button>
        </div>
      </section>
    </div>
  )
}
