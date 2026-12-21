import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { ApiError, apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import {
  defaultApprovalModeFor,
  listProjectApprovalModes,
  supportedApprovalModesFor,
  type ApprovalMode,
  type ProjectApprovalModes,
} from '../agents/approvals'
import {
  extractPendingApproval,
  isActive,
  type ApprovalChoice,
  type PendingApproval,
  type Session,
  type SessionEvent,
  type SessionMessage,
} from '../agents/sessionApi'
import { getTicket, type TicketDetail } from '../jira/jiraApi'
import { isProviderReady, listProviders, type ProviderKind, type ProviderStatus } from '../providers/providerApi'
import {
  answerReview,
  confirmAc,
  dragTicket,
  getWorkflow,
  updateTicketModels,
  workflowAction,
  type Column,
  type ReviewAnswer,
  type Workflow,
} from '../workflow/workflowApi'
import {
  cancelQueuedMessage,
  getSession,
  getSessionEvents,
  interruptSession,
  listSessionQueue,
  listTicketSessions,
  resolveApproval,
  sendChatMessage,
  startChatSession,
  stopSession,
  updateSessionApprovalMode,
  updateSessionSettings,
  type ChatIntent,
  type QueuedFollowUpMessage,
} from './chatApi'
import { buildChatTimeline, type ChatTimelineEntry } from './chatStreamModel'

const WORKFLOW_EVENTS = ['WorkflowChanged', 'WorkflowWaitingChanged', 'WorkflowDeliveryChanged'] as const
const SESSION_EVENTS = ['SessionChanged'] as const
const PROVIDER_EVENTS = ['ProviderChanged'] as const

function pickChatSession(sessions: readonly Session[]): Session | null {
  const chatOnly = sessions.filter((s) => !s.workflowStep)

  if (chatOnly.length === 0) {
    return null
  }

  const sorted = [...chatOnly].sort((a, b) => b.createdAt - a.createdAt)
  return sorted.find((s) => isActive(s.status)) ?? sorted[0] ?? null
}

function mergeEventsBySeq(
  existing: readonly SessionEvent[],
  incoming: readonly SessionEvent[],
): SessionEvent[] {
  const map = new Map<number, SessionEvent>()

  for (const ev of existing) {
    if (ev.seq > 0) {
      map.set(ev.seq, ev)
    }
  }

  for (const ev of incoming) {
    if (ev.seq > 0 && !map.has(ev.seq)) {
      map.set(ev.seq, ev)
    }
  }

  return Array.from(map.values()).sort((a, b) => a.seq - b.seq)
}

export interface UseTicketChatResult {
  ticket: TicketDetail | null
  workflow: Workflow | null
  providers: ProviderStatus[]
  approvalDefaults: ProjectApprovalModes | null
  session: Session | null
  timeline: ChatTimelineEntry[]
  queuedMessages: QueuedFollowUpMessage[]
  pendingApprovals: Array<{ sessionId: string; approval: PendingApproval }>
  provider: ProviderKind
  model: string | null
  effort: string | null
  approvalMode: ApprovalMode
  intent: ChatIntent
  streaming: boolean
  busy: boolean
  workflowBusy: boolean
  approvalBusyId: string | null
  approvalError: string | null
  streamError: string | null
  fullAccessDialogOpen: boolean
  setIntent: (intent: ChatIntent) => void
  sendMessage: (text: string) => Promise<boolean>
  cancelQueuedFollowUp: (messageId: string) => Promise<string | null>
  stopStreaming: () => Promise<void>
  updateModelEffort: (next: { provider: ProviderKind; model: string; effort: string }) => Promise<void>
  requestApprovalMode: (next: ApprovalMode) => Promise<void>
  confirmFullAccess: () => Promise<boolean>
  cancelFullAccess: () => void
  continueFromTerminal: (terminalId: string) => Promise<void>
  resolvePendingApproval: (sessionId: string, requestId: string, choice: ApprovalChoice) => Promise<void>
  moveToPlan: () => Promise<boolean>
  runAction: (action: 'approveImplementation' | 'continue' | 'runStep' | 'runTests' | 'retry') => Promise<boolean>
  confirmWorkflowAc: (items: string[]) => Promise<boolean>
  answerWorkflowReview: (answers: ReviewAnswer[]) => Promise<boolean>
  formatTicketBrief: () => string
}

export function useTicketChat(
  projectId: string,
  ticketId: string,
  realtime: Realtime | null,
  onStepStarted?: (column: Column) => void,
): UseTicketChatResult {
  const [ticket, setTicket] = useState<TicketDetail | null>(null)
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [providers, setProviders] = useState<ProviderStatus[]>([])
  const [approvalDefaults, setApprovalDefaults] = useState<ProjectApprovalModes | null>(null)
  const [session, setSession] = useState<Session | null>(null)
  const [messages, setMessages] = useState<SessionMessage[]>([])
  const [events, setEvents] = useState<SessionEvent[]>([])
  const [queuedMessages, setQueuedMessages] = useState<QueuedFollowUpMessage[]>([])
  const [pendingApprovals, setPendingApprovals] = useState<Array<{ sessionId: string; approval: PendingApproval }>>([])

  const [selectedProvider, setSelectedProvider] = useState<ProviderKind | null>(null)
  const [selectedModel, setSelectedModel] = useState<string | null>(null)
  const [selectedEffort, setSelectedEffort] = useState<string | null>(null)
  const [selectedApprovalMode, setSelectedApprovalMode] = useState<ApprovalMode | null>(null)
  const [intent, setIntent] = useState<ChatIntent>('changeCode')

  const [busy, setBusy] = useState(false)
  const [workflowBusy, setWorkflowBusy] = useState(false)
  const [approvalBusyId, setApprovalBusyId] = useState<string | null>(null)
  const [approvalError, setApprovalError] = useState<string | null>(null)
  const [streamError, setStreamError] = useState<string | null>(null)
  const [fullAccessDialogOpen, setFullAccessDialogOpen] = useState(false)
  const [fullAccessConfirmedLocal, setFullAccessConfirmedLocal] = useState(false)

  const activeSessionIdRef = useRef<string | null>(null)
  const lastSeqRef = useRef(0)
  const pendingFullAccessPromptRef = useRef<string | null>(null)

  useEffect(() => {
    activeSessionIdRef.current = session?.id ?? null
  }, [session?.id])

  useEffect(() => {
    const maxEventSeq = events.reduce((acc, ev) => Math.max(acc, ev.seq), 0)
    lastSeqRef.current = Math.max(session?.lastSeq ?? 0, maxEventSeq)
  }, [events, session?.lastSeq])

  const loadTicket = useCallback(() => {
    getTicket(ticketId)
      .then((detail) => {
        setTicket(detail)
      })
      .catch(() => undefined)
  }, [ticketId])

  const loadWorkflow = useCallback(() => {
    getWorkflow(ticketId)
      .then((wf) => {
        if (wf && typeof wf.column === 'string' && Array.isArray(wf.allowedActions)) {
          setWorkflow(wf)
        }
      })
      .catch(() => undefined)
  }, [ticketId])

  const loadProviders = useCallback(() => {
    listProviders()
      .then((list) => {
        if (Array.isArray(list)) {
          setProviders(list)
        }
      })
      .catch(() => undefined)
  }, [])

  const loadApprovalDefaults = useCallback(() => {
    listProjectApprovalModes(projectId)
      .then((prefs) => {
        if (prefs && Array.isArray(prefs.providers)) {
          setApprovalDefaults(prefs)
        }
      })
      .catch(() => undefined)
  }, [projectId])

  const loadSessionQueue = useCallback(async (sessionId: string) => {
    try {
      const items = await listSessionQueue(sessionId)

      if (activeSessionIdRef.current !== sessionId) {
        return
      }

      setQueuedMessages(items)
    } catch {
      // Keep current queue view if transient refresh fails.
    }
  }, [])

  const loadSessionSnapshot = useCallback(async (sessionId: string) => {
    try {
      const detail = await getSession(sessionId)

      if (activeSessionIdRef.current && activeSessionIdRef.current !== sessionId) {
        return
      }

      setSession(detail.session)
      setMessages(Array.isArray(detail.messages) ? detail.messages : [])
      setEvents((prev) => mergeEventsBySeq(prev, Array.isArray(detail.events) ? detail.events : []))

      if (isActive(detail.session.status)) {
        void loadSessionQueue(sessionId)
      } else {
        setQueuedMessages([])
      }
    } catch {
      // Keep current stream visible if snapshot refresh fails transiently.
    }
  }, [loadSessionQueue])

  const loadSessionsAndApprovals = useCallback(() => {
    listTicketSessions(ticketId)
      .then(async (list) => {
        if (!Array.isArray(list)) {
          return
        }

        const chosen = pickChatSession(list)

        if (chosen) {
          const changedSession = chosen.id !== activeSessionIdRef.current
          setSession(chosen)
          activeSessionIdRef.current = chosen.id

          if (changedSession) {
            setMessages([])
            setEvents([])
          }

          await loadSessionSnapshot(chosen.id)
        }

        const awaiting = list.filter((s) => s.status === 'awaitingApproval')

        if (awaiting.length === 0) {
          setPendingApprovals([])
          return
        }

        const resolved = await Promise.all(
          awaiting.map(async (item) => {
            const direct = extractPendingApproval(item)

            if (direct) {
              return { sessionId: item.id, approval: direct }
            }

            try {
              const detail = await getSession(item.id)
              const derived = extractPendingApproval(detail.session, detail.events)
              return derived ? { sessionId: item.id, approval: derived } : null
            } catch {
              return null
            }
          }),
        )

        setPendingApprovals(
          resolved.filter((item): item is { sessionId: string; approval: PendingApproval } => item !== null),
        )
      })
      .catch(() => undefined)
  }, [ticketId, loadSessionSnapshot])

  const [resetTicketId, setResetTicketId] = useState(ticketId)

  if (resetTicketId !== ticketId) {
    setResetTicketId(ticketId)
    setSession(null)
    setMessages([])
    setEvents([])
    setQueuedMessages([])
    setPendingApprovals([])
    setStreamError(null)
    setSelectedProvider(null)
    setSelectedModel(null)
    setSelectedEffort(null)
    setSelectedApprovalMode(null)
  }

  useEffect(() => {
    activeSessionIdRef.current = null
    lastSeqRef.current = 0
    pendingFullAccessPromptRef.current = null

    loadTicket()
    loadWorkflow()
    loadProviders()
    loadApprovalDefaults()
    loadSessionsAndApprovals()
  }, [ticketId, loadTicket, loadWorkflow, loadProviders, loadApprovalDefaults, loadSessionsAndApprovals])

  const handleSessionChanged = useCallback(
    (batch?: EventEnvelope[]) => {
      if (!batch || batch.some((ev) => !ev.ticketId || ev.ticketId === ticketId)) {
        loadSessionsAndApprovals()
        loadWorkflow()
      }
    },
    [ticketId, loadSessionsAndApprovals, loadWorkflow],
  )

  useRealtimeEvents(realtime, WORKFLOW_EVENTS, projectId, loadWorkflow)
  useRealtimeEvents(realtime, SESSION_EVENTS, projectId, handleSessionChanged)
  useRealtimeEvents(realtime, PROVIDER_EVENTS, null, loadProviders)

  // Live per-ticket SignalR SessionEvent stream (D18) with reconnect replay.
  useEffect(() => {
    if (!realtime) {
      return undefined
    }

    const leaveTicket = realtime.subscribeTicket(ticketId)
    const unsubscribe = realtime.subscribe((batch: EventEnvelope[]) => {
      const targetSessionId = activeSessionIdRef.current

      if (!targetSessionId) {
        return
      }

      const incoming: SessionEvent[] = []
      let shouldReloadSession = false

      for (const envelope of batch) {
        if (envelope.type !== 'SessionEvent' || envelope.ticketId !== ticketId || envelope.sessionId !== targetSessionId) {
          continue
        }

        const raw = envelope.payload as Partial<SessionEvent> | null | undefined

        if (!raw || typeof raw !== 'object') {
          continue
        }

        const seq =
          typeof raw.seq === 'number' && raw.seq > 0
            ? raw.seq
            : typeof envelope.seq === 'number' && envelope.seq > 0
              ? envelope.seq
              : 0
        const evType = typeof raw.type === 'string' ? raw.type : ''

        if (seq <= 0 || !evType) {
          continue
        }

        incoming.push({
          seq,
          type: evType,
          at: typeof raw.at === 'number' ? raw.at : envelope.at,
          data: raw.data && typeof raw.data === 'object' ? raw.data : {},
        })

        if (
          evType === 'status' ||
          evType === 'turnCompleted' ||
          evType === 'approvalRequested' ||
          evType === 'approvalResolved' ||
          evType === 'error' ||
          evType === 'userMessage' ||
          evType === 'userMessageCancelled'
        ) {
          shouldReloadSession = true
        }
      }

      if (incoming.length > 0) {
        setEvents((prev) => mergeEventsBySeq(prev, incoming))
      }

      if (shouldReloadSession) {
        void loadSessionSnapshot(targetSessionId)
      }
    })

    const offReconnected = realtime.onReconnected?.(() => {
      const sid = activeSessionIdRef.current

      if (!sid) {
        loadSessionsAndApprovals()
        return
      }

      getSessionEvents(sid, lastSeqRef.current)
        .then((replay) => {
          const replayEvents = Array.isArray(replay) ? replay : (replay?.events ?? [])
          const truncated = !Array.isArray(replay) && Boolean(replay?.truncated)

          if (truncated) {
            void loadSessionSnapshot(sid)
            return
          }

          if (replayEvents.length > 0) {
            setEvents((prev) => mergeEventsBySeq(prev, replayEvents))
          }
        })
        .catch(() => {
          void loadSessionSnapshot(sid)
        })
    })

    return () => {
      offReconnected?.()
      unsubscribe()
      leaveTicket()
    }
  }, [realtime, ticketId, loadSessionSnapshot, loadSessionsAndApprovals])

  const effectiveProvider: ProviderKind = useMemo(() => {
    if (selectedProvider) {
      return selectedProvider
    }

    if (session?.provider) {
      return session.provider
    }

    if (workflow?.codeProvider) {
      return workflow.codeProvider
    }

    const ready = providers.find(isProviderReady)
    return ready?.kind ?? providers[0]?.kind ?? 'claudeCode'
  }, [selectedProvider, session?.provider, workflow?.codeProvider, providers])

  const providerMatchesSession = session?.provider === effectiveProvider
  const providerMatchesWorkflow = workflow?.codeProvider === effectiveProvider
  const effectiveModel =
    selectedModel ??
    (providerMatchesSession ? session?.model : null) ??
    (providerMatchesWorkflow ? workflow?.codeModel : null) ??
    null
  const effectiveEffort =
    selectedEffort ??
    (providerMatchesSession ? session?.effort : null) ??
    (providerMatchesWorkflow ? workflow?.codeEffort : null) ??
    null

  const sessionApprovalMode = session?.approvalMode ?? null

  const effectiveApprovalMode: ApprovalMode = useMemo(() => {
    const activeProviderStatus = providers.find((item) => item.kind === effectiveProvider) ?? null
    const supported = supportedApprovalModesFor(
      effectiveProvider,
      approvalDefaults,
      activeProviderStatus?.supportedApprovalModes,
    )

    if (supported.length === 1 && supported[0] === 'readOnly') {
      return 'readOnly'
    }

    if (selectedApprovalMode && supported.includes(selectedApprovalMode)) {
      return selectedApprovalMode
    }

    if (sessionApprovalMode && sessionApprovalMode !== 'readOnly' && supported.includes(sessionApprovalMode)) {
      return sessionApprovalMode
    }

    const fromProject = defaultApprovalModeFor(
      effectiveProvider,
      approvalDefaults,
      activeProviderStatus?.supportedApprovalModes,
    )
    return fromProject === 'readOnly' ? 'ask' : fromProject
  }, [providers, selectedApprovalMode, sessionApprovalMode, effectiveProvider, approvalDefaults])

  const fullAccessConfirmed = fullAccessConfirmedLocal || Boolean(approvalDefaults?.fullAccessConfirmed)
  const streaming = Boolean(
    session &&
      (session.status === 'queued' || session.status === 'starting' || session.status === 'running'),
  )

  const timeline = useMemo(
    () => buildChatTimeline(messages, events, streaming),
    [messages, events, streaming],
  )

  const executeSendMessage = useCallback(
    async (text: string, confirmedFullAccessOverride?: boolean): Promise<boolean> => {
      const trimmed = text.trim()

      if (!trimmed) {
        return false
      }

      setBusy(true)
      setStreamError(null)

      try {
        if (intent === 'changeScope') {
          const nextWf = await workflowAction(ticketId, 'changeScope', trimmed)
          setWorkflow(nextWf)
          setIntent('changeCode')
          onStepStarted?.('plan')
          pendingFullAccessPromptRef.current = null
          return true
        }

        const targetMode = intent === 'ask' ? 'ask' : 'write'
        const targetApproval: ApprovalMode = intent === 'ask' ? 'readOnly' : effectiveApprovalMode
        const isFullAccessConfirmed = confirmedFullAccessOverride ?? fullAccessConfirmed

        const canReuseSession = Boolean(
          session &&
            !session.workflowStep &&
            isActive(session.status) &&
            session.mode === targetMode &&
            session.provider === effectiveProvider,
        )

        let updated: Session

        if (canReuseSession && session) {
          updated = await sendChatMessage(session.id, {
            text: trimmed,
            delivery: session.status === 'running' ? 'queue' : 'inject',
            approvalMode: targetApproval,
            confirmFullAccess: targetApproval === 'fullAccess' && isFullAccessConfirmed,
          })
        } else {
          updated = await startChatSession(ticketId, {
            provider: effectiveProvider,
            mode: targetMode,
            text: trimmed,
            model: effectiveModel,
            effort: effectiveEffort,
            approvalMode: targetApproval,
            confirmFullAccess: targetApproval === 'fullAccess' && isFullAccessConfirmed,
          })
          setMessages([])
          setEvents([])
        }

        pendingFullAccessPromptRef.current = null
        setSession(updated)
        activeSessionIdRef.current = updated.id
        await loadSessionSnapshot(updated.id)

        if (isActive(updated.status)) {
          await loadSessionQueue(updated.id)
        }

        return true
      } catch (error: unknown) {
        if (error instanceof ApiError && error.code === 'full_access_confirmation_required') {
          pendingFullAccessPromptRef.current = trimmed
          setFullAccessDialogOpen(true)
          return false
        }

        setStreamError(apiErrorMessage(error, 'Could not send the message.') || 'Could not send the message.')
        return false
      } finally {
        setBusy(false)
      }
    },
    [
      intent,
      ticketId,
      onStepStarted,
      effectiveApprovalMode,
      session,
      effectiveProvider,
      effectiveModel,
      effectiveEffort,
      fullAccessConfirmed,
      loadSessionSnapshot,
      loadSessionQueue,
    ],
  )

  const sendMessage = useCallback(
    (text: string): Promise<boolean> => executeSendMessage(text),
    [executeSendMessage],
  )

  const cancelQueuedFollowUp = useCallback(
    async (messageId: string): Promise<string | null> => {
      const activeId = session?.id ?? activeSessionIdRef.current

      if (!activeId) {
        return null
      }

      const fallbackText = queuedMessages.find((item) => item.id === messageId)?.text ?? null

      try {
        const res = await cancelQueuedMessage(activeId, messageId)
        setQueuedMessages((prev) => prev.filter((item) => item.id !== messageId))
        return res?.text ?? fallbackText
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not cancel the queued message.'))
        void loadSessionQueue(activeId)
        return null
      }
    },
    [session?.id, queuedMessages, loadSessionQueue],
  )

  const stopStreaming = useCallback(async () => {
    if (!session) {
      return
    }

    setStreamError(null)

    try {
      await interruptSession(session.id)
    } catch {
      try {
        const stopped = await stopSession(session.id)
        setSession(stopped)
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not stop the active response.'))
      }
    }
  }, [session])

  const updateModelEffort = useCallback(
    async (next: { provider: ProviderKind; model: string; effort: string }) => {
      setSelectedProvider(next.provider)
      setSelectedModel(next.model || null)
      setSelectedEffort(next.effort || null)
      setStreamError(null)

      if (session && isActive(session.status) && session.provider === next.provider) {
        try {
          const updated = await updateSessionSettings(session.id, {
            model: next.model || null,
            effort: next.effort || null,
          })
          setSession(updated)
        } catch {
          // Graceful fallback if the session finished or backend uses settings on next turn.
        }
      }

      if (workflow && workflow.column !== 'backlog' && next.provider === workflow.codeProvider) {
        void updateTicketModels(ticketId, {
          codeModel: next.model || null,
          codeEffort: next.effort || null,
          reviewModel: workflow.reviewModel ?? null,
          reviewEffort: workflow.reviewEffort ?? null,
        })
          .then((nextWf) => {
            if (nextWf && Array.isArray(nextWf.allowedActions)) {
              setWorkflow(nextWf)
            } else {
              setWorkflow((prev) =>
                prev
                  ? {
                      ...prev,
                      codeModel: next.model || null,
                      codeEffort: next.effort || null,
                    }
                  : prev,
              )
            }
          })
          .catch(() => undefined)
      }
    },
    [session, workflow, ticketId],
  )

  const applyApprovalMode = useCallback(
    async (nextMode: ApprovalMode, confirmed: boolean) => {
      setSelectedApprovalMode(nextMode)
      setStreamError(null)

      if (session && isActive(session.status) && session.mode !== 'ask') {
        try {
          const updated = await updateSessionApprovalMode(session.id, nextMode, confirmed)
          setSession(updated)
        } catch (error: unknown) {
          if (error instanceof ApiError && error.code === 'full_access_confirmation_required') {
            setFullAccessDialogOpen(true)
            return
          }

          setStreamError(apiErrorMessage(error, 'Could not update permission mode.'))
        }
      }
    },
    [session],
  )

  const requestApprovalMode = useCallback(
    async (nextMode: ApprovalMode) => {
      if (nextMode === 'fullAccess' && !fullAccessConfirmed) {
        setFullAccessDialogOpen(true)
        return
      }

      await applyApprovalMode(nextMode, nextMode === 'fullAccess' && fullAccessConfirmed)
    },
    [fullAccessConfirmed, applyApprovalMode],
  )

  const confirmFullAccess = useCallback(async (): Promise<boolean> => {
    setFullAccessConfirmedLocal(true)
    setFullAccessDialogOpen(false)
    const pendingPrompt = pendingFullAccessPromptRef.current
    pendingFullAccessPromptRef.current = null
    await applyApprovalMode('fullAccess', true)

    if (pendingPrompt) {
      return executeSendMessage(pendingPrompt, true)
    }

    return false
  }, [applyApprovalMode, executeSendMessage])

  const cancelFullAccess = useCallback(() => {
    pendingFullAccessPromptRef.current = null
    setFullAccessDialogOpen(false)
  }, [])

  const continueFromTerminal = useCallback(
    async (terminalId: string) => {
      setBusy(true)
      setStreamError(null)

      try {
        const created = await startChatSession(ticketId, {
          provider: effectiveProvider,
          mode: 'write',
          text: '',
          model: effectiveModel,
          effort: effectiveEffort,
          approvalMode: effectiveApprovalMode,
          confirmFullAccess: effectiveApprovalMode === 'fullAccess' && fullAccessConfirmed,
          resumeTerminalId: terminalId,
        })
        setSession(created)
        activeSessionIdRef.current = created.id
        setMessages([])
        setEvents([])
        await loadSessionSnapshot(created.id)
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not continue the terminal conversation in chat.'))
      } finally {
        setBusy(false)
      }
    },
    [
      ticketId,
      effectiveProvider,
      effectiveModel,
      effectiveEffort,
      effectiveApprovalMode,
      fullAccessConfirmed,
      loadSessionSnapshot,
    ],
  )

  const resolvePendingApproval = useCallback(
    async (sessionId: string, requestId: string, choice: ApprovalChoice) => {
      setApprovalBusyId(requestId)
      setApprovalError(null)

      try {
        await resolveApproval(sessionId, requestId, choice)
        loadSessionsAndApprovals()
        loadWorkflow()
      } catch (error: unknown) {
        setApprovalError(apiErrorMessage(error, 'Could not submit the approval decision.'))
      } finally {
        setApprovalBusyId(null)
      }
    },
    [loadSessionsAndApprovals, loadWorkflow],
  )

  const runWorkflowMutation = useCallback(
    async (fn: () => Promise<Workflow>, notifyColumn?: Column): Promise<boolean> => {
      setWorkflowBusy(true)
      setStreamError(null)

      try {
        const next = await fn()
        setWorkflow(next)

        if (notifyColumn) {
          onStepStarted?.(notifyColumn)
        }

        return true
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not update the workflow.'))
        return false
      } finally {
        setWorkflowBusy(false)
      }
    },
    [onStepStarted],
  )

  const moveToPlan = useCallback(
    () => runWorkflowMutation(() => dragTicket(ticketId, 'plan'), 'plan'),
    [ticketId, runWorkflowMutation],
  )

  const runAction = useCallback(
    (action: 'approveImplementation' | 'continue' | 'runStep' | 'runTests' | 'retry') =>
      runWorkflowMutation(() => workflowAction(ticketId, action), workflow?.column),
    [ticketId, workflow?.column, runWorkflowMutation],
  )

  const confirmWorkflowAc = useCallback(
    (items: string[]) => runWorkflowMutation(() => confirmAc(ticketId, items)),
    [ticketId, runWorkflowMutation],
  )

  const answerWorkflowReview = useCallback(
    (answers: ReviewAnswer[]) => runWorkflowMutation(() => answerReview(ticketId, answers)),
    [ticketId, runWorkflowMutation],
  )

  const formatTicketBrief = useCallback(() => {
    if (!ticket) {
      return ''
    }

    const criteria =
      workflow?.acceptanceCriteria?.items ??
      ticket.acceptanceCriteria.filter((item) => item.state === 'active')
    const lines = [
      `${ticket.issueKey} — ${ticket.title}`,
      ticket.description?.trim() ? `\n${ticket.description.trim()}` : null,
      criteria.length > 0
        ? `\nAcceptance Criteria:\n${criteria.map((item) => `- ${item.key}: ${item.text}`).join('\n')}`
        : null,
    ].filter((part): part is string => Boolean(part))

    return lines.join('\n').trim()
  }, [ticket, workflow?.acceptanceCriteria])

  return {
    ticket,
    workflow,
    providers,
    approvalDefaults,
    session,
    timeline,
    queuedMessages,
    pendingApprovals,
    provider: effectiveProvider,
    model: effectiveModel,
    effort: effectiveEffort,
    approvalMode: effectiveApprovalMode,
    intent,
    streaming,
    busy,
    workflowBusy,
    approvalBusyId,
    approvalError,
    streamError,
    fullAccessDialogOpen,
    setIntent,
    sendMessage,
    cancelQueuedFollowUp,
    stopStreaming,
    updateModelEffort,
    requestApprovalMode,
    confirmFullAccess,
    cancelFullAccess,
    continueFromTerminal,
    resolvePendingApproval,
    moveToPlan,
    runAction,
    confirmWorkflowAc,
    answerWorkflowReview,
    formatTicketBrief,
  }
}
