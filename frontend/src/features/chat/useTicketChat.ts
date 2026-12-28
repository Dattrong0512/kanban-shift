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
  type SessionDetail,
  type SessionEvent,
  type SessionMessage,
  type SessionStatus,
} from '../agents/sessionApi'
import { patchWorkflowCardModels, useWorkflowCard } from '../board/useWorkflowCards'
import { getTicket, type TicketDetail } from '../jira/jiraApi'
import { filterVisibleModels } from '../providers/ModelEffortPicker'
import { isProviderReady, listProviders, type ProviderKind, type ProviderStatus } from '../providers/providerApi'
import { loadAutoCompact } from '../usage/autoCompactApi'
import { getSessionStats } from '../usage/usageApi'
import {
  getWorkflow,
  switchLead,
  workflowAction,
  type AgentChoice,
  type Column,
  type Workflow,
} from '../workflow/workflowApi'
import {
  cancelQueuedMessage,
  getSession,
  getSessionEvents,
  getTicketApprovalMode,
  interruptSession,
  listSessionQueue,
  listSlashCommands,
  listStepMessages,
  listTicketSessions,
  resolveApproval,
  saveTicketApprovalMode,
  sendChatMessage,
  startChatSession,
  stopSession,
  updateSessionSettings,
  type ChatIntent,
  type QueuedFollowUpMessage,
  type SlashCommand,
  type StepMessage,
} from './chatApi'
import {
  buildMultiSessionTimeline,
  unansweredPrompt,
  type ChatHistorySession,
  type ChatTimelineEntry,
} from './chatStreamModel'
import { requestWriterTurn } from '../workspace/WriterBar'
import { getLeadChatTicketState, submitLeadChatMessage } from './lead'
import { formatLeadChoiceLabel } from './providerDisplay'

const WORKFLOW_EVENTS = ['WorkflowChanged', 'WorkflowWaitingChanged', 'WorkflowDeliveryChanged'] as const
const SESSION_EVENTS = ['SessionChanged'] as const
const PROVIDER_EVENTS = ['ProviderChanged'] as const

const MAX_PRIOR_CHAT_SESSIONS = 10

/** The context check may delay a message by this much at most; after that the message goes out as usual. */
const CONTEXT_CHECK_TIMEOUT_MS = 5000

const TERMINAL_SESSION_STATUSES = new Set<SessionStatus>([
  'completed',
  'failed',
  'cancelled',
  'interrupted',
])

interface ActiveStreamState {
  sessionId: string | null
  messages: SessionMessage[]
  events: SessionEvent[]
}

const EMPTY_ACTIVE_STREAM: ActiveStreamState = {
  sessionId: null,
  messages: [],
  events: [],
}

function pickChatSession(sessions: readonly Session[]): Session | null {
  const chatOnly = sessions.filter((s) => !s.workflowStep)

  if (chatOnly.length === 0) {
    return null
  }

  const sorted = [...chatOnly].sort((a, b) => (b.createdAt - a.createdAt) || b.id.localeCompare(a.id))
  return sorted.find((s) => isActive(s.status)) ?? sorted[0] ?? null
}

type TeamSession = Session & { agentRole?: string | null }

function isNonLeadStepSession(session: TeamSession): boolean {
  if (session.workflowStep === 'leadChat') {
    return true
  }

  if (session.agentRole === 'worker' || session.agentRole === 'reviewer' || session.agentRole === 'reader') {
    return true
  }

  if (!session.agentRole && typeof session.agentLabel === 'string') {
    return /^(worker|reviewer)\b/i.test(session.agentLabel.trim())
  }

  return false
}

/** The active Lead or solo step session; never a worker, reviewer, or read-only side chat. */
function pickActiveLeadOrStep(sessions: readonly Session[]): Session | null {
  const candidates = sessions.filter(
    (s) => Boolean(s.workflowStep) && !isNonLeadStepSession(s as TeamSession) && s.status !== 'idle' && isActive(s.status),
  )
  return candidates.find((s) => (s as TeamSession).agentRole === 'lead') ?? candidates[0] ?? null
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

function startsCompacted(item: ChatHistorySession): boolean {
  return item.events.some((event) => event.type === 'notice' && event.data?.code === 'context_compacted')
}

/**
 * The "Auto-compact at" size when this conversation has reached it, otherwise null. A conversation that was already that large right after
 * an automatic compaction is left alone: compacting it again would not help and would repeat with every message.
 */
async function reachedAutoCompactSize(session: Session, history: readonly ChatHistorySession[]): Promise<number | null> {
  try {
    const signal = AbortSignal.timeout(CONTEXT_CHECK_TIMEOUT_MS)
    const threshold = await loadAutoCompact(signal)

    if (threshold === null) {
      return null
    }

    const stats = await getSessionStats(session.id, signal)

    if (typeof stats?.contextUsedTokens !== 'number' || stats.contextUsedTokens < threshold) {
      return null
    }

    // Changing the mode continues the same CLI conversation in a new session, so the notice can be in an earlier one.
    const origin = history.find(
      (item) =>
        (item.session.id === session.id || (session.cliSessionId && item.session.cliSessionId === session.cliSessionId)) &&
        startsCompacted(item),
    )

    if (!origin) {
      return threshold
    }

    const start = origin.session.id === session.id ? stats : await getSessionStats(origin.session.id, signal)
    return typeof start?.contextStartTokens === 'number' && start.contextStartTokens < threshold ? threshold : null
  } catch {
    // Unknown size: send the message normally.
    return null
  }
}

function isProviderCompatibleWithMode(
  providerStatus: ProviderStatus,
  targetMode: 'ask' | 'write',
  approvalDefaults: ProjectApprovalModes | null,
): boolean {
  if (!isProviderReady(providerStatus)) {
    return false
  }

  if (targetMode === 'ask') {
    return true
  }

  const supported = supportedApprovalModesFor(
    providerStatus.kind,
    approvalDefaults,
    providerStatus.supportedApprovalModes,
  )
  return !(supported.length === 1 && supported[0] === 'readOnly')
}

function resolveApprovalModeForProvider(
  provider: ProviderKind,
  targetMode: 'ask' | 'write',
  providers: readonly ProviderStatus[],
  approvalDefaults: ProjectApprovalModes | null,
  preferredMode: ApprovalMode | null,
): ApprovalMode {
  if (targetMode === 'ask') {
    return 'readOnly'
  }

  const status = providers.find((item) => item.kind === provider) ?? null
  const supported = supportedApprovalModesFor(provider, approvalDefaults, status?.supportedApprovalModes)

  if (supported.length === 1 && supported[0] === 'readOnly') {
    return 'readOnly'
  }

  if (preferredMode && preferredMode !== 'readOnly' && supported.includes(preferredMode)) {
    return preferredMode
  }

  const fromProject = defaultApprovalModeFor(provider, approvalDefaults, status?.supportedApprovalModes)
  return fromProject === 'readOnly' ? 'ask' : fromProject
}

function upsertPriorSession(
  existing: readonly ChatHistorySession[],
  incoming: ChatHistorySession,
): ChatHistorySession[] {
  const filtered = existing.filter((item) => item.session.id !== incoming.session.id)
  const next = [...filtered, incoming].sort(
    (a, b) => (a.session.createdAt - b.session.createdAt) || a.session.id.localeCompare(b.session.id),
  )
  return next.slice(-MAX_PRIOR_CHAT_SESSIONS)
}

/** The latest chat session failed; rebuilt from the saved session, so it survives a reload. */
export interface ChatFailure {
  provider: ProviderKind
  code: string | null
  message: string
  resetsAt: number | null
  /** The message nobody answered. */
  prompt: string | null
  /** Another ready agent that could take over. */
  alternative: ProviderKind | null
}

export interface UseTicketChatResult {
  ticket: TicketDetail | null
  workflow: Workflow | null
  providers: ProviderStatus[]
  approvalDefaults: ProjectApprovalModes | null
  session: Session | null
  timeline: ChatTimelineEntry[]
  /** Messages the user sent into workflow steps while they ran. */
  stepMessages: StepMessage[]
  /** The running step that receives the next message, or null when the message goes to the chat. */
  messageStep: string | null
  /** The next message asks to edit while a workflow step writes. */
  workflowWrites: boolean
  writerRevision: number
  /** Sends text to the agent of the running step; null when no step runs. */
  tellRunningStep: ((text: string) => Promise<boolean>) | null
  /** The CLI asks something that only its terminal can answer. */
  answerInTerminal: boolean
  queuedMessages: QueuedFollowUpMessage[]
  pendingApprovals: Array<{ sessionId: string; approval: PendingApproval }>
  provider: ProviderKind
  model: string | null
  effort: string | null
  /** Pending Lead change queued for the next turn while a turn or step is currently running. */
  pendingNext: AgentChoice | null
  /** Provider whose slash commands are currently shown (matches the selected Lead). */
  slashCommandProvider: ProviderKind
  slashCommands: SlashCommand[]
  refreshSlashCommands: () => void
  approvalMode: ApprovalMode
  intent: ChatIntent
  isUnconfiguredBacklog: boolean
  streaming: boolean
  busy: boolean
  workflowBusy: boolean
  approvalBusyId: string | null
  approvalError: string | null
  streamError: string | null
  notice: string | null
  fullAccessDialogOpen: boolean
  failure: ChatFailure | null
  retryFailed: () => Promise<boolean>
  switchAfterFailure: () => Promise<void>
  setIntent: (intent: ChatIntent) => void
  showNotice: (text: string) => void
  dismissNotice: () => void
  sendMessage: (text: string) => Promise<boolean>
  cancelQueuedFollowUp: (messageId: string) => Promise<string | null>
  compactNext: boolean
  toggleCompact: () => void
  requestCompact: () => void
  startNewConversation: () => Promise<void>
  stopStreaming: () => Promise<void>
  updateModelEffort: (next: { provider: ProviderKind; model: string; effort: string }) => Promise<void>
  requestApprovalMode: (next: ApprovalMode) => Promise<void>
  confirmFullAccess: () => Promise<boolean>
  cancelFullAccess: () => void
  continueFromTerminal: (terminalId: string) => Promise<void>
  resolvePendingApproval: (sessionId: string, requestId: string, choice: ApprovalChoice) => Promise<void>
  stopStep: () => Promise<boolean>
  runAction: (action: 'approveImplementation' | 'continue' | 'runStep' | 'runTests' | 'retry') => Promise<boolean>
  formatTicketBrief: () => string
}

interface AgentTarget {
  provider: ProviderKind
  model: string | null
  effort: string | null
}

export function useTicketChat(
  projectId: string,
  ticketId: string,
  realtime: Realtime | null,
  onStepStarted?: (column: Column) => void,
): UseTicketChatResult {
  const workflowCard = useWorkflowCard(projectId, ticketId)
  const [ticket, setTicket] = useState<TicketDetail | null>(null)
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [providers, setProviders] = useState<ProviderStatus[]>([])
  const [approvalDefaults, setApprovalDefaults] = useState<ProjectApprovalModes | null>(null)
  const [session, setSession] = useState<Session | null>(null)
  const [priorSessions, setPriorSessions] = useState<ChatHistorySession[]>([])
  const [activeStream, setActiveStream] = useState<ActiveStreamState>(EMPTY_ACTIVE_STREAM)
  const [runningStep, setRunningStep] = useState<Session | null>(null)
  const [stepMessages, setStepMessages] = useState<StepMessage[]>([])
  const [queuedMessages, setQueuedMessages] = useState<QueuedFollowUpMessage[]>([])
  const [pendingApprovals, setPendingApprovals] = useState<Array<{ sessionId: string; approval: PendingApproval }>>([])
  const [slashCommands, setSlashCommands] = useState<SlashCommand[]>([])
  const [slashRefresh, setSlashRefresh] = useState(0)
  const refreshSlashCommands = useCallback(() => setSlashRefresh((value) => value + 1), [])

  const [selectedProvider, setSelectedProvider] = useState<ProviderKind | null>(null)
  const [selectedModel, setSelectedModel] = useState<string | null>(null)
  const [selectedEffort, setSelectedEffort] = useState<string | null>(null)
  /** The level of the whole ticket: the saved one, or what the user just picked. */
  const [selectedApprovalMode, setSelectedApprovalMode] = useState<ApprovalMode | null>(null)
  const [selectedIntent, setIntent] = useState<ChatIntent>('changeCode')

  const [writerRevision, setWriterRevision] = useState(0)
  const [busy, setBusy] = useState(false)
  const [workflowBusy, setWorkflowBusy] = useState(false)
  const [approvalBusyId, setApprovalBusyId] = useState<string | null>(null)
  const [approvalError, setApprovalError] = useState<string | null>(null)
  const [streamError, setStreamError] = useState<string | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [fullAccessDialogOpen, setFullAccessDialogOpen] = useState(false)
  const [fullAccessConfirmedLocal, setFullAccessConfirmedLocal] = useState(false)
  const [compactSession, setCompactSession] = useState<string | null>(null)

  const ticketIdRef = useRef(ticketId)
  const projectIdRef = useRef(projectId)
  const activeSessionIdRef = useRef<string | null>(null)
  const sessionRef = useRef<Session | null>(null)
  const activeStreamRef = useRef<ActiveStreamState>(EMPTY_ACTIVE_STREAM)
  const fullAccessConfirmedRef = useRef(false)
  const lastSeqRef = useRef(0)
  const pendingFullAccessPromptRef = useRef<string | null>(null)
  const freshConversationRef = useRef(false)
  const seenFailedSwitchIdsRef = useRef<Set<string>>(new Set())
  const snapshotRequestIdRef = useRef(0)
  const sessionsRequestIdRef = useRef(0)
  const queueRequestIdRef = useRef(0)
  const priorDetailsCacheRef = useRef<Map<string, SessionDetail>>(new Map())

  useEffect(() => {
    ticketIdRef.current = ticketId
    projectIdRef.current = projectId
  }, [ticketId, projectId])

  useEffect(() => {
    activeSessionIdRef.current = session?.id ?? null
    sessionRef.current = session
  }, [session])

  useEffect(() => {
    activeStreamRef.current = activeStream
  }, [activeStream])

  useEffect(() => {
    const maxEventSeq = activeStream.events.reduce((acc, ev) => Math.max(acc, ev.seq), 0)
    lastSeqRef.current = Math.max(session?.lastSeq ?? 0, maxEventSeq)
  }, [activeStream.events, session?.lastSeq])

  const loadTicket = useCallback(() => {
    const requestTicketId = ticketId
    getTicket(requestTicketId)
      .then((detail) => {
        if (ticketIdRef.current === requestTicketId) {
          setTicket(detail)
        }
      })
      .catch(() => undefined)
  }, [ticketId])

  const loadWorkflow = useCallback(() => {
    const requestTicketId = ticketId
    getWorkflow(requestTicketId)
      .then((wf) => {
        if (
          ticketIdRef.current === requestTicketId &&
          wf &&
          typeof wf.column === 'string' &&
          Array.isArray(wf.allowedActions)
        ) {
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
    const requestProjectId = projectId
    listProjectApprovalModes(requestProjectId)
      .then((prefs) => {
        if (projectIdRef.current === requestProjectId && prefs && Array.isArray(prefs.providers)) {
          setApprovalDefaults(prefs)
        }
      })
      .catch(() => undefined)
  }, [projectId])

  const loadStepMessages = useCallback(
    () =>
      listStepMessages(ticketId)
        .then((messages) => {
          if (ticketIdRef.current === ticketId) {
            setStepMessages(messages)
          }
        })
        // The chat still works without them.
        .catch(() => undefined),
    [ticketId],
  )

  const loadTicketApprovalMode = useCallback(
    () =>
      getTicketApprovalMode(ticketId)
        .then((saved) => {
          if (ticketIdRef.current === ticketId) {
            setSelectedApprovalMode((picked) => picked ?? saved)
          }
        })
        // The project's default is shown instead.
        .catch(() => undefined),
    [ticketId],
  )

  const loadSessionQueue = useCallback(async (sessionId: string) => {
    const requestId = ++queueRequestIdRef.current
    const requestTicketId = ticketIdRef.current

    try {
      const items = await listSessionQueue(sessionId)

      if (
        requestId !== queueRequestIdRef.current ||
        ticketIdRef.current !== requestTicketId ||
        activeSessionIdRef.current !== sessionId
      ) {
        return
      }

      setQueuedMessages(items)
    } catch {
      // Keep current queue view if transient refresh fails.
    }
  }, [])

  const loadSessionSnapshot = useCallback(
    async (sessionId: string) => {
      const requestId = ++snapshotRequestIdRef.current
      const requestTicketId = ticketIdRef.current

      try {
        const detail = await getSession(sessionId)

        if (
          requestId !== snapshotRequestIdRef.current ||
          ticketIdRef.current !== requestTicketId ||
          (activeSessionIdRef.current && activeSessionIdRef.current !== sessionId)
        ) {
          return
        }

        const nextMessages = Array.isArray(detail.messages) ? detail.messages : []
        const nextEvents = Array.isArray(detail.events) ? detail.events : []

        if (TERMINAL_SESSION_STATUSES.has(detail.session.status)) {
          priorDetailsCacheRef.current.set(detail.session.id, {
            session: detail.session,
            messages: nextMessages,
            events: nextEvents,
          })
        }

        setSession(detail.session)
        sessionRef.current = detail.session
        activeSessionIdRef.current = detail.session.id
        setActiveStream((prev) => ({
          sessionId: detail.session.id,
          messages: nextMessages,
          events: prev.sessionId === detail.session.id ? mergeEventsBySeq(prev.events, nextEvents) : nextEvents,
        }))

        if (isActive(detail.session.status)) {
          void loadSessionQueue(sessionId)
        } else {
          setQueuedMessages([])
        }
      } catch {
        // Keep current stream visible if snapshot refresh fails transiently.
      }
    },
    [loadSessionQueue],
  )

  const archiveCurrentSessionIntoHistory = useCallback(() => {
    const current = sessionRef.current
    const stream = activeStreamRef.current

    if (!current || stream.sessionId !== current.id) {
      return
    }

    if (stream.messages.length === 0 && stream.events.length === 0) {
      return
    }

    const archived: ChatHistorySession = {
      session: current,
      messages: stream.messages,
      events: stream.events,
    }

    if (TERMINAL_SESSION_STATUSES.has(current.status)) {
      priorDetailsCacheRef.current.set(current.id, {
        session: current,
        messages: stream.messages,
        events: stream.events,
      })
    }

    setPriorSessions((prev) => upsertPriorSession(prev, archived))
  }, [])

  const loadSessionsAndApprovals = useCallback(() => {
    const requestId = ++sessionsRequestIdRef.current
    const requestTicketId = ticketId

    listTicketSessions(requestTicketId)
      .then(async (list) => {
        if (
          requestId !== sessionsRequestIdRef.current ||
          ticketIdRef.current !== requestTicketId ||
          !Array.isArray(list)
        ) {
          return
        }

        setRunningStep(pickActiveLeadOrStep(list))

        const chatOnly = list
          .filter((s) => !s.workflowStep)
          .sort((a, b) => (a.createdAt - b.createdAt) || a.id.localeCompare(b.id))
        const chosen = pickChatSession(chatOnly)

        if (!chosen) {
          snapshotRequestIdRef.current += 1
          queueRequestIdRef.current += 1
          activeSessionIdRef.current = null
          sessionRef.current = null
          setSession(null)
          setPriorSessions([])
          setActiveStream(EMPTY_ACTIVE_STREAM)
          setQueuedMessages([])
        } else {
          const priorCandidates = chatOnly
            .filter((s) => s.id !== chosen.id)
            .slice(-MAX_PRIOR_CHAT_SESSIONS)

          const priorDetails = await Promise.all(
            priorCandidates.map(async (item): Promise<ChatHistorySession | null> => {
              const cached = priorDetailsCacheRef.current.get(item.id)

              if (cached && TERMINAL_SESSION_STATUSES.has(item.status)) {
                return {
                  session: item,
                  messages: cached.messages,
                  events: cached.events,
                }
              }

              try {
                const detail = await getSession(item.id)
                const msgs = Array.isArray(detail.messages) ? detail.messages : []
                const evs = Array.isArray(detail.events) ? detail.events : []

                if (TERMINAL_SESSION_STATUSES.has(detail.session.status)) {
                  priorDetailsCacheRef.current.set(item.id, {
                    session: detail.session,
                    messages: msgs,
                    events: evs,
                  })
                }

                return {
                  session: detail.session,
                  messages: msgs,
                  events: evs,
                }
              } catch {
                return null
              }
            }),
          )

          if (requestId !== sessionsRequestIdRef.current || ticketIdRef.current !== requestTicketId) {
            return
          }

          setPriorSessions(
            priorDetails.filter((item): item is ChatHistorySession => item !== null),
          )

          const changedSession = chosen.id !== activeSessionIdRef.current
          setSession(chosen)
          sessionRef.current = chosen
          activeSessionIdRef.current = chosen.id

          if (changedSession) {
            setActiveStream({
              sessionId: chosen.id,
              messages: [],
              events: [],
            })
          }

          await loadSessionSnapshot(chosen.id)
        }

        if (requestId !== sessionsRequestIdRef.current || ticketIdRef.current !== requestTicketId) {
          return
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

        if (requestId !== sessionsRequestIdRef.current || ticketIdRef.current !== requestTicketId) {
          return
        }

        setPendingApprovals(
          resolved.filter((item): item is { sessionId: string; approval: PendingApproval } => item !== null),
        )
      })
      .catch(() => undefined)
  }, [ticketId, loadSessionSnapshot])

  const [resetTicketId, setResetTicketId] = useState(ticketId)

  if (resetTicketId !== ticketId) {
    setResetTicketId(ticketId)
    setTicket(null)
    setWorkflow(null)
    setSession(null)
    setPriorSessions([])
    setActiveStream(EMPTY_ACTIVE_STREAM)
    setRunningStep(null)
    setStepMessages([])
    setQueuedMessages([])
    setPendingApprovals([])
    setSlashCommands([])
    setApprovalError(null)
    setStreamError(null)
    setNotice(null)
    setSelectedProvider(null)
    setSelectedModel(null)
    setSelectedEffort(null)
    setSelectedApprovalMode(null)
    setCompactSession(null)
  }

  useEffect(() => {
    snapshotRequestIdRef.current += 1
    sessionsRequestIdRef.current += 1
    queueRequestIdRef.current += 1
    activeSessionIdRef.current = null
    sessionRef.current = null
    activeStreamRef.current = EMPTY_ACTIVE_STREAM
    lastSeqRef.current = 0
    pendingFullAccessPromptRef.current = null
    freshConversationRef.current = false
    seenFailedSwitchIdsRef.current.clear()
    priorDetailsCacheRef.current.clear()

    loadTicket()
    loadWorkflow()
    loadProviders()
    loadApprovalDefaults()
    loadSessionsAndApprovals()
    void loadStepMessages()
    void loadTicketApprovalMode()
    loadAutoCompact().catch(() => undefined)
  }, [
    ticketId,
    loadTicket,
    loadWorkflow,
    loadProviders,
    loadApprovalDefaults,
    loadSessionsAndApprovals,
    loadStepMessages,
    loadTicketApprovalMode,
  ])

  // Immediately refresh chat workflow/sessions when the board workflow store updates (e.g. starting a Backlog ticket in-place).
  const prevWorkflowCardKeyRef = useRef<string | null>(null)
  const workflowCardKey = workflowCard
    ? `${workflowCard.ticketId}:${workflowCard.column}:${workflowCard.branch ?? ''}:${workflowCard.substate}:${workflowCard.updatedAt}`
    : null

  useEffect(() => {
    if (!workflowCardKey) {
      prevWorkflowCardKeyRef.current = null
      return
    }

    if (prevWorkflowCardKeyRef.current === workflowCardKey) {
      return
    }

    const hadPrevious = prevWorkflowCardKeyRef.current !== null
    prevWorkflowCardKeyRef.current = workflowCardKey

    if (hadPrevious || workflowCard?.branch) {
      loadWorkflow()
      loadSessionsAndApprovals()
    }
  }, [workflowCardKey, workflowCard?.branch, loadWorkflow, loadSessionsAndApprovals])

  // Start ticket saves a permission level while this chat is already open.
  const startedBranch = workflowCard?.branch ?? null

  useEffect(() => {
    if (startedBranch) {
      loadApprovalDefaults()
      void loadTicketApprovalMode()
    }
  }, [startedBranch, loadApprovalDefaults, loadTicketApprovalMode])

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

        const data = raw.data && typeof raw.data === 'object' ? raw.data : {}
        incoming.push({
          seq,
          type: evType,
          at: typeof raw.at === 'number' ? raw.at : envelope.at,
          data,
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
        setActiveStream((prev) => ({
          sessionId: targetSessionId,
          messages: prev.sessionId === targetSessionId ? prev.messages : [],
          events: prev.sessionId === targetSessionId ? mergeEventsBySeq(prev.events, incoming) : incoming,
        }))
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
          if (activeSessionIdRef.current !== sid) {
            return
          }

          const replayEvents = Array.isArray(replay) ? replay : (replay?.events ?? [])
          const truncated = !Array.isArray(replay) && Boolean(replay?.truncated)

          if (truncated) {
            void loadSessionSnapshot(sid)
            return
          }

          if (replayEvents.length > 0) {
            setActiveStream((prev) => ({
              sessionId: sid,
              messages: prev.sessionId === sid ? prev.messages : [],
              events: prev.sessionId === sid ? mergeEventsBySeq(prev.events, replayEvents) : replayEvents,
            }))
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

  const streaming = Boolean(
    session &&
      (session.status === 'queued' || session.status === 'starting' || session.status === 'running'),
  )

  const lead = workflow?.lead ?? null
  const pendingLeadSwitch = useMemo(
    () => lead?.switches.find((item) => item.status === 'pending') ?? null,
    [lead],
  )
  const isTurnRunning = streaming || workflow?.substate === 'running'
  const pendingNext: AgentChoice | null = isTurnRunning && pendingLeadSwitch ? pendingLeadSwitch.to : null

  // Show each failed Lead switch detail once as a dismissible notice in the chat.
  useEffect(() => {
    const failed = workflow?.lead?.switches.find((item) => item.status === 'failed') ?? null

    if (!failed || seenFailedSwitchIdsRef.current.has(failed.id)) {
      return
    }

    seenFailedSwitchIdsRef.current.add(failed.id)
    const toLabel = formatLeadChoiceLabel(failed.to, providers)
    const fromLabel = formatLeadChoiceLabel(failed.from, providers)
    const detail = failed.detail?.trim() ?? ''
    const suffix = detail ? (/[.!?]$/.test(detail) ? detail : `${detail}.`) : null
    setNotice(
      suffix
        ? `Lead switch to ${toLabel} failed: ${suffix} Back on ${fromLabel}.`
        : `Lead switch to ${toLabel} failed. Back on ${fromLabel}.`,
    )
  }, [workflow?.lead?.switches, providers])

  // Provider/model/effort shown as currently active in the toolbar.
  const effectiveProvider: ProviderKind = useMemo(() => {
    if (pendingNext && pendingLeadSwitch) {
      if (streaming && session) {
        return session.provider
      }

      return pendingLeadSwitch.from.provider
    }

    if (lead) {
      return lead.selected.provider
    }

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
  }, [pendingNext, pendingLeadSwitch, streaming, session, lead, selectedProvider, workflow?.codeProvider, providers])

  const effectiveModel: string | null = useMemo(() => {
    if (pendingNext && pendingLeadSwitch) {
      if (streaming && session) {
        return session.model
      }

      return pendingLeadSwitch.from.model ?? null
    }

    if (lead) {
      return lead.selected.model ?? null
    }

    const providerMatchesSession = session?.provider === effectiveProvider
    const providerMatchesWorkflow = workflow?.codeProvider === effectiveProvider
    return (
      selectedModel ??
      (providerMatchesSession ? session?.model : null) ??
      (providerMatchesWorkflow ? workflow?.codeModel : null) ??
      null
    )
  }, [pendingNext, pendingLeadSwitch, streaming, session, lead, effectiveProvider, selectedModel, workflow?.codeProvider, workflow?.codeModel])

  const effectiveEffort: string | null = useMemo(() => {
    if (pendingNext && pendingLeadSwitch) {
      if (streaming && session) {
        return session.effort ?? null
      }

      return pendingLeadSwitch.from.effort ?? null
    }

    if (lead) {
      return lead.selected.effort ?? null
    }

    const providerMatchesSession = session?.provider === effectiveProvider
    const providerMatchesWorkflow = workflow?.codeProvider === effectiveProvider
    return (
      selectedEffort ??
      (providerMatchesSession ? session?.effort : null) ??
      (providerMatchesWorkflow ? workflow?.codeEffort : null) ??
      null
    )
  }, [pendingNext, pendingLeadSwitch, streaming, session, lead, effectiveProvider, selectedEffort, workflow?.codeProvider, workflow?.codeEffort])

  // The provider that the next turn uses (used for sending messages and slash commands).
  const nextAgent: AgentTarget = useMemo(() => {
    if (lead) {
      return {
        provider: lead.selected.provider,
        model: lead.selected.model ?? null,
        effort: lead.selected.effort ?? null,
      }
    }

    return {
      provider: effectiveProvider,
      model: effectiveModel,
      effort: effectiveEffort,
    }
  }, [lead, effectiveProvider, effectiveModel, effectiveEffort])

  const slashCommandProvider = nextAgent.provider

  // Load slash commands for the chosen provider; refreshes when provider changes or a live session starts/settles.
  const sessionRefreshKey = session ? `${session.id}:${session.status === 'idle' ? 'idle' : 'other'}` : ''

  useEffect(() => {
    if (!projectId) {
      return undefined
    }

    const controller = new AbortController()
    listSlashCommands(projectId, slashCommandProvider, ticketId, controller.signal)
      .then((list) => {
        if (!controller.signal.aborted) {
          setSlashCommands(list)
        }
      })
      .catch(() => {
        if (!controller.signal.aborted) {
          setSlashCommands([])
        }
      })
    return () => controller.abort()
  }, [projectId, slashCommandProvider, ticketId, sessionRefreshKey, slashRefresh])

  const sessionApprovalMode = session?.approvalMode ?? null

  const effectiveApprovalMode: ApprovalMode = useMemo(() => {
    const activeProviderStatus = providers.find((item) => item.kind === nextAgent.provider) ?? null
    const supported = supportedApprovalModesFor(
      nextAgent.provider,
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
      nextAgent.provider,
      approvalDefaults,
      activeProviderStatus?.supportedApprovalModes,
    )
    return fromProject === 'readOnly' ? 'ask' : fromProject
  }, [providers, selectedApprovalMode, sessionApprovalMode, nextAgent.provider, approvalDefaults])

  const fullAccessConfirmed = fullAccessConfirmedLocal || Boolean(approvalDefaults?.fullAccessConfirmed)

  useEffect(() => {
    fullAccessConfirmedRef.current = fullAccessConfirmed
  }, [fullAccessConfirmed])

  const planning = [workflow?.column, workflowCard?.column].some((column) => column === 'plan')
  const intent = planning && selectedIntent === 'changeCode' ? 'ask' : selectedIntent
  // D43: one writer per workspace. An edit during a step waits for the choice of the user.
  const chatWrites = Boolean(session && !session.workflowStep && session.mode === 'write' && session.status !== 'idle' && isActive(session.status))
  const workflowWrites = !planning && intent === 'changeCode' && !chatWrites && (runningStep !== null || workflow?.substate === 'running')
  const hasStartedBranch = Boolean(workflow?.branch || workflowCard?.branch)
  const effectiveWorkflowColumn = workflowCard?.branch
    ? workflowCard.column
    : (workflow?.column ?? workflowCard?.column ?? null)
  const isUnconfiguredBacklog = (!effectiveWorkflowColumn || effectiveWorkflowColumn === 'backlog') && !hasStartedBranch

  const timeline = useMemo(() => {
    const activeEntry: ChatHistorySession | null = session
      ? {
          session,
          messages: activeStream.sessionId === session.id ? activeStream.messages : [],
          events: activeStream.sessionId === session.id ? activeStream.events : [],
        }
      : null
    const hasLeadSwitches = Boolean(lead && lead.switches.length > 0)
    return buildMultiSessionTimeline(priorSessions, activeEntry, streaming, {
      suppressProviderSwitchNotices: hasLeadSwitches,
    })
  }, [priorSessions, session, activeStream, streaming, lead])

  const showNotice = useCallback((text: string) => {
    setNotice(text)
  }, [])

  const dismissNotice = useCallback(() => {
    setNotice(null)
  }, [])

  const sendToStep = useCallback(
    async (step: Session, text: string): Promise<boolean> => {
      try {
        await sendChatMessage(step.id, { text, delivery: 'now' })
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not send the message to the running step.'))
        loadSessionsAndApprovals()
        return false
      }

      await loadStepMessages()
      return true
    },
    [loadStepMessages, loadSessionsAndApprovals],
  )

  const tellRunningStep = useMemo(
    () => (runningStep ? (text: string) => sendToStep(runningStep, text) : null),
    [runningStep, sendToStep],
  )

  const executeSendMessage = useCallback(
    async (text: string, confirmedFullAccessOverride?: boolean, target?: AgentTarget): Promise<boolean> => {
      const trimmed = text.trim()

      if (!trimmed) {
        return false
      }

      setBusy(true)
      setStreamError(null)
      const requestTicketId = ticketId

      try {
        if (intent === 'changeScope') {
          const nextWf = await workflowAction(requestTicketId, 'changeScope', trimmed)
          setWorkflow(nextWf)
          setIntent('changeCode')
          onStepStarted?.('plan')
          pendingFullAccessPromptRef.current = null
          return true
        }

        if (intent === 'ask' && !target && !isUnconfiguredBacklog) {
          const accepted = await submitLeadChatMessage(requestTicketId, trimmed)

          if (ticketIdRef.current !== requestTicketId) {
            return accepted
          }

          if (accepted) {
            pendingFullAccessPromptRef.current = null
            setNotice('Question sent to the Lead (read-only).')
          } else {
            setStreamError(getLeadChatTicketState(requestTicketId).error ?? 'Could not send the message to the Lead.')
          }

          return accepted
        }

        if (workflowWrites && !target) {
          try {
            const { outcome } = await requestWriterTurn(requestTicketId, trimmed)
            setWriterRevision((revision) => revision + 1)

            // The step can end meanwhile. The server then sends the message at once.
            if (outcome !== 'needsDecision') {
              loadSessionsAndApprovals()
            }

            return true
          } catch (error: unknown) {
            setStreamError(apiErrorMessage(error, 'Could not send the message.'))
            return false
          }
        }

        const targetMode: 'ask' | 'write' = intent === 'ask' ? 'ask' : 'write'
        const isFullAccessConfirmed = confirmedFullAccessOverride ?? fullAccessConfirmed
        const firstTarget: AgentTarget = target ?? nextAgent

        const startFresh = freshConversationRef.current
        const mayCompact =
          !startFresh &&
          target === undefined &&
          session !== null &&
          !session.workflowStep &&
          session.provider === firstTarget.provider &&
          (session.status === 'idle' || TERMINAL_SESSION_STATUSES.has(session.status))
        const compactRequested =
          !startFresh &&
          session !== null &&
          compactSession === session.id &&
          session.provider === firstTarget.provider
        let autoCompactedAt: number | null = null

        if (mayCompact && !compactRequested && queuedMessages.length === 0) {
          const stream = activeStreamRef.current
          autoCompactedAt = await reachedAutoCompactSize(session, [
            ...priorSessions,
            { session, messages: stream.messages, events: stream.sessionId === session.id ? stream.events : [] },
          ])
          const latest = sessionRef.current

          // A turn started meanwhile, for example from another window: queue the message there instead.
          if (latest && latest.id === session.id && latest.status !== 'idle' && !TERMINAL_SESSION_STATUSES.has(latest.status)) {
            autoCompactedAt = null
          }
        }

        const compact = compactRequested || autoCompactedAt !== null
        const attemptApproval: ApprovalMode =
          targetMode === 'ask'
            ? 'readOnly'
            : target
              ? resolveApprovalModeForProvider(target.provider, targetMode, providers, approvalDefaults, selectedApprovalMode)
              : effectiveApprovalMode
        const forceNewSession = target !== undefined || compact || startFresh
        const canReuseSession = Boolean(
          !forceNewSession &&
            session &&
            !session.workflowStep &&
            isActive(session.status) &&
            session.mode === targetMode &&
            session.provider === firstTarget.provider,
        )

        try {
          let updated: Session

          if (canReuseSession && session) {
            updated = await sendChatMessage(session.id, {
              text: trimmed,
              delivery: 'now',
              approvalMode: attemptApproval,
              confirmFullAccess: attemptApproval === 'fullAccess' && isFullAccessConfirmed,
            })
          } else {
            updated = await startChatSession(requestTicketId, {
              provider: firstTarget.provider,
              mode: targetMode,
              text: trimmed,
              model: firstTarget.model,
              effort: firstTarget.effort,
              approvalMode: attemptApproval,
              confirmFullAccess: attemptApproval === 'fullAccess' && isFullAccessConfirmed,
              continueConversation: !compact && !startFresh,
              includeSummary: startFresh ? false : true,
              ...(autoCompactedAt !== null ? { autoCompactedAt } : {}),
            })
            freshConversationRef.current = false
            setCompactSession(null)
            archiveCurrentSessionIntoHistory()
            setActiveStream({
              sessionId: updated.id,
              messages: [],
              events: [],
            })
          }

          if (ticketIdRef.current !== requestTicketId) {
            return true
          }

          pendingFullAccessPromptRef.current = null
          sessionsRequestIdRef.current += 1
          setSession(updated)
          sessionRef.current = updated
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

          // The app never changes the model by itself: report the error directly.
          setStreamError(apiErrorMessage(error, 'Could not send the message.'))
          return false
        }
      } finally {
        setBusy(false)
      }
    },
    [
      intent,
      isUnconfiguredBacklog,
      workflowWrites,
      loadSessionsAndApprovals,
      compactSession,
      ticketId,
      onStepStarted,
      effectiveApprovalMode,
      session,
      nextAgent,
      fullAccessConfirmed,
      providers,
      approvalDefaults,
      selectedApprovalMode,
      priorSessions,
      queuedMessages.length,
      archiveCurrentSessionIntoHistory,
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
        setActiveStream((prev) =>
          prev.sessionId === activeId
            ? {
                ...prev,
                messages: prev.messages.filter((msg) => !(msg.id === messageId && msg.status === 'queued')),
              }
            : prev,
        )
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
      await loadSessionSnapshot(session.id)
    } catch {
      try {
        const stopped = await stopSession(session.id)
        setSession(stopped)
        sessionRef.current = stopped
        await loadSessionSnapshot(stopped.id)
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not stop the active response.'))
      }
    }
  }, [session, loadSessionSnapshot])

  const updateModelEffort = useCallback(
    async (next: { provider: ProviderKind; model: string; effort: string }) => {
      setStreamError(null)
      const normalizedChoice: AgentChoice = {
        provider: next.provider,
        model: next.model || null,
        effort: next.effort || null,
      }

      // Set-up tickets (D39): change the Lead via PUT /api/tickets/{id}/workflow/lead without a confirmation dialog.
      if (workflow?.lead) {
        try {
          const nextWf = await switchLead(ticketId, normalizedChoice)

          if (ticketIdRef.current !== ticketId) {
            return
          }

          if (nextWf && Array.isArray(nextWf.allowedActions)) {
            setWorkflow(nextWf)
            patchWorkflowCardModels(projectId, nextWf)
          }

          setSelectedProvider(null)
          setSelectedModel(null)
          setSelectedEffort(null)
          loadSessionsAndApprovals()
        } catch (error: unknown) {
          if (ticketIdRef.current === ticketId) {
            setStreamError(apiErrorMessage(error, 'Could not change the model for this ticket.'))
          }
        }

        return
      }

      // Tickets without a set-up workflow keep choosing the chat's agent directly.
      setSelectedProvider(next.provider)
      setSelectedModel(next.model || null)
      setSelectedEffort(next.effort || null)

      if (session && isActive(session.status) && session.provider === next.provider) {
        try {
          const updated = await updateSessionSettings(session.id, {
            model: next.model || null,
            effort: next.effort || null,
          })
          setSession(updated)
          sessionRef.current = updated
        } catch (error: unknown) {
          setStreamError(apiErrorMessage(error, 'Could not change the model of the running session. It applies to the next one.'))
        }
      }
    },
    [workflow?.lead, ticketId, projectId, session, loadSessionsAndApprovals],
  )

  const lastEvent = session && activeStream.sessionId === session.id ? activeStream.events.at(-1) : undefined
  // Anything the agent does after the question means that it was answered.
  const answerInTerminal = Boolean(session && isActive(session.status) && lastEvent?.type === 'notice' && lastEvent.data?.code === 'answer_in_terminal')

  const failure = useMemo((): ChatFailure | null => {
    if (!session || session.status !== 'failed' || nextAgent.provider !== session.provider) {
      return null
    }

    // The ticket moved on since then.
    if (workflow?.steps?.some((step) => step.startedAt > session.createdAt)) {
      return null
    }

    const status = providers.find((p) => p.kind === session.provider)
    const alternative = providers.find(
      (p) => p.kind !== session.provider && isProviderCompatibleWithMode(p, session.mode === 'write' ? 'write' : 'ask', approvalDefaults),
    )
    return {
      provider: session.provider,
      code: session.statusCode,
      message: session.statusDetail ?? 'The agent stopped before it could answer.',
      resetsAt: session.statusCode === 'rate_limited' ? (status?.quota?.resetsAt ?? null) : null,
      prompt: unansweredPrompt(timeline),
      alternative: alternative?.kind ?? null,
    }
  }, [session, workflow?.steps, nextAgent.provider, providers, approvalDefaults, timeline])

  const retryFailed = useCallback(async (): Promise<boolean> => {
    return failure?.prompt ? executeSendMessage(failure.prompt) : false
  }, [failure, executeSendMessage])

  const switchAfterFailure = useCallback(async () => {
    if (!failure?.alternative) {
      return
    }

    const status = providers.find((p) => p.kind === failure.alternative)
    const visible = filterVisibleModels(status?.models ?? [], status?.kind)
    const model = visible.find((m) => m.isDefault) ?? visible[0]
    const nextTarget: AgentTarget = {
      provider: failure.alternative,
      model: model?.id ?? null,
      effort: model?.efforts && model.efforts.length > 0 ? (model.defaultEffort ?? model.efforts[0] ?? null) : null,
    }

    if (workflow?.lead) {
      try {
        const nextWf = await switchLead(ticketId, nextTarget)

        if (ticketIdRef.current !== ticketId) {
          return
        }

        if (nextWf && Array.isArray(nextWf.allowedActions)) {
          setWorkflow(nextWf)
          patchWorkflowCardModels(projectId, nextWf)
        }
      } catch (error: unknown) {
        if (ticketIdRef.current === ticketId) {
          setStreamError(apiErrorMessage(error, 'Could not switch the Lead agent.'))
        }

        return
      }
    } else {
      setSelectedProvider(nextTarget.provider)
      setSelectedModel(nextTarget.model)
      setSelectedEffort(nextTarget.effort)
    }

    if (failure.prompt) {
      await executeSendMessage(failure.prompt, undefined, nextTarget)
    }
  }, [failure, providers, workflow?.lead, ticketId, projectId, executeSendMessage])

  const requestCompact = useCallback(() => {
    if (session && !session.workflowStep) {
      setCompactSession(session.id)
      setNotice('Your next message will start a fresh, summarized conversation.')
    } else {
      setNotice('Nothing to compact yet.')
    }
  }, [session])

  const startNewConversation = useCallback(async () => {
    freshConversationRef.current = true
    setCompactSession(null)
    setStreamError(null)

    if (session && !session.workflowStep && session.status === 'idle') {
      try {
        const stopped = await stopSession(session.id)
        setSession(stopped)
        sessionRef.current = stopped
      } catch {
        // The next message still starts a fresh session via freshConversationRef.
      }
    }

    setNotice('Started a new conversation. Your next message begins fresh.')
  }, [session])

  const applyApprovalMode = useCallback(
    async (nextMode: ApprovalMode, confirmed: boolean) => {
      setSelectedApprovalMode(nextMode)
      setStreamError(null)

      try {
        await saveTicketApprovalMode(ticketId, nextAgent.provider, nextMode, confirmed)
        // Open questions that the new level answers are gone now.
        loadSessionsAndApprovals()
      } catch (error: unknown) {
        if (ticketIdRef.current !== ticketId) {
          return
        }

        setSelectedApprovalMode(selectedApprovalMode)

        if (error instanceof ApiError && error.code === 'full_access_confirmation_required') {
          setFullAccessDialogOpen(true)
          return
        }

        setStreamError(apiErrorMessage(error, 'Could not update permission mode.'))
      }
    },
    [ticketId, nextAgent.provider, selectedApprovalMode, loadSessionsAndApprovals],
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
          provider: nextAgent.provider,
          mode: 'write',
          text: '',
          model: nextAgent.model,
          effort: nextAgent.effort,
          approvalMode: effectiveApprovalMode,
          confirmFullAccess: effectiveApprovalMode === 'fullAccess' && fullAccessConfirmed,
          resumeTerminalId: terminalId,
        })
        archiveCurrentSessionIntoHistory()
        sessionsRequestIdRef.current += 1
        setSession(created)
        sessionRef.current = created
        activeSessionIdRef.current = created.id
        setActiveStream({
          sessionId: created.id,
          messages: [],
          events: [],
        })
        await loadSessionSnapshot(created.id)
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not continue the terminal conversation in chat.'))
      } finally {
        setBusy(false)
      }
    },
    [
      ticketId,
      nextAgent,
      effectiveApprovalMode,
      fullAccessConfirmed,
      archiveCurrentSessionIntoHistory,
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

  const stopStep = useCallback(() => runWorkflowMutation(() => workflowAction(ticketId, 'cancel')), [ticketId, runWorkflowMutation])

  const runAction = useCallback(
    (action: 'approveImplementation' | 'continue' | 'runStep' | 'runTests' | 'retry') =>
      runWorkflowMutation(() => workflowAction(ticketId, action), workflow?.column),
    [ticketId, workflow?.column, runWorkflowMutation],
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
    stepMessages,
    workflowWrites,
    writerRevision,
    tellRunningStep,
    answerInTerminal,
    messageStep: null,
    queuedMessages,
    pendingApprovals,
    provider: effectiveProvider,
    model: effectiveModel,
    effort: effectiveEffort,
    pendingNext,
    slashCommandProvider,
    slashCommands,
    refreshSlashCommands,
    approvalMode: effectiveApprovalMode,
    intent,
    isUnconfiguredBacklog,
    streaming,
    busy,
    workflowBusy,
    approvalBusyId,
    approvalError,
    streamError,
    notice,
    fullAccessDialogOpen,
    failure,
    retryFailed,
    switchAfterFailure,
    setIntent,
    showNotice,
    dismissNotice,
    sendMessage,
    cancelQueuedFollowUp,
    compactNext: compactSession !== null && compactSession === session?.id,
    toggleCompact: () => setCompactSession((id) => (id === session?.id ? null : session?.id ?? null)),
    requestCompact,
    startNewConversation,
    stopStreaming,
    updateModelEffort,
    requestApprovalMode,
    confirmFullAccess,
    cancelFullAccess,
    continueFromTerminal,
    resolvePendingApproval,
    stopStep,
    runAction,
    formatTicketBrief,
  }
}
