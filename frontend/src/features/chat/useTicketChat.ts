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
import { terminalProviderLabel } from '../agents/terminalApi'
import { patchWorkflowCardModels, useWorkflowCard } from '../board/useWorkflowCards'
import { getTicket, type TicketDetail } from '../jira/jiraApi'
import { filterVisibleModels } from '../providers/ModelEffortPicker'
import { isProviderReady, listProviders, type ProviderKind, type ProviderStatus } from '../providers/providerApi'
import { loadAutoCompact } from '../usage/autoCompactApi'
import { getSessionStats } from '../usage/usageApi'
import {
  columnLabel,
  getWorkflow,
  updateTicketModels,
  workflowAction,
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
  type StepMessage,
} from './chatApi'
import type { PendingAgentSwitch } from './SwitchAgentDialog'
import {
  buildMultiSessionTimeline,
  unansweredPrompt,
  type ChatHistorySession,
  type ChatTimelineEntry,
} from './chatStreamModel'

const WORKFLOW_EVENTS = ['WorkflowChanged', 'WorkflowWaitingChanged', 'WorkflowDeliveryChanged'] as const
const SESSION_EVENTS = ['SessionChanged'] as const
const PROVIDER_EVENTS = ['ProviderChanged'] as const

const MAX_PRIOR_CHAT_SESSIONS = 10
const MAX_AUTO_SWITCHES_PER_PROMPT = 2

/** The context check may delay a message by this much at most; after that the message goes out as usual. */
const CONTEXT_CHECK_TIMEOUT_MS = 5000

const TERMINAL_SESSION_STATUSES = new Set<SessionStatus>([
  'completed',
  'failed',
  'cancelled',
  'interrupted',
])

const NON_SWITCHABLE_ERROR_CODES = new Set([
  'full_access_confirmation_required',
  'ticket_busy',
  'busy',
  'workspace_busy',
  'not_started',
  'workspace_missing',
  'workspace_invalid',
  'branch_changed',
  'cancelled',
  'interrupted',
  'not_found',
  'validation_error',
  'invalid_request',
  'policy_denied',
  'internal_error',
])

const MODEL_ERROR_CODES = new Set([
  'model_unavailable',
  'invalid_model',
  'model_not_found',
  'unsupported_model',
  'model_error',
  'model_overloaded',
  'context_length_exceeded',
  'model_capacity',
])

const PROVIDER_ERROR_CODES = new Set([
  'rate_limited',
  'auth_expired',
  'provider_unavailable',
  'provider_policy',
  'quota_exceeded',
  'overloaded',
  'service_unavailable',
  'auth_source_mismatch',
  'cli_unavailable',
  'cli_not_found',
  'provider_error',
  'billing_error',
  'insufficient_quota',
  'subscription_limit',
])

type AutoSwitchCategory = 'model' | 'provider' | 'generic'

interface FallbackCandidate {
  provider: ProviderKind
  model: string | null
  effort: string | null
  providerLabel: string
}

interface PromptAutoSwitchState {
  promptText: string
  intent: ChatIntent
  activeSessionId: string | null
  switchesUsed: number
  triedKeys: Set<string>
  /** The prompt starts a compacted conversation, so a retry must not reopen the old one. */
  compact: boolean
  autoCompactedAt: number | null
  handledErrorKeys: Set<string>
  inFlight: boolean
}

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

/** The agent of the workflow step that works now. An idle one has finished and is closing. */
function pickRunningStep(sessions: readonly Session[]): Session | null {
  return sessions.find((s) => s.workflowStep && s.status !== 'idle' && isActive(s.status)) ?? null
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

function classifyAutoSwitchError(
  code: string | null,
  message: string | null,
  source: 'sync' | 'async',
): AutoSwitchCategory | null {
  const normCode = code?.trim().toLowerCase() ?? ''
  const normMsg = message?.trim() ?? ''

  if (normCode && NON_SWITCHABLE_ERROR_CODES.has(normCode)) {
    return null
  }

  if (normCode && MODEL_ERROR_CODES.has(normCode)) {
    return 'model'
  }

  if (normCode && PROVIDER_ERROR_CODES.has(normCode)) {
    return 'provider'
  }

  if (
    /\bmodel\b.*(unavailable|not found|invalid|unsupported|does not exist|overloaded|deprecated|error|failed|denied|not supported|unknown)|\b(invalid|unknown|unsupported)\s+model\b/i.test(
      normMsg,
    )
  ) {
    return 'model'
  }

  if (
    /rate.?limit|quota|429|auth.?expired|sign.?in expired|unauthenticated|unauthorized|provider.*unavailable|overloaded|capacity|temporarily unavailable|\b503\b|usage limit/i.test(
      normMsg,
    )
  ) {
    return 'provider'
  }

  if (source === 'async') {
    return 'generic'
  }

  return null
}

function candidateKey(provider: ProviderKind, model: string | null): string {
  return `${provider}:${(model ?? '').trim().toLowerCase()}`
}

function resolveCanonicalModelId(providerStatus: ProviderStatus | undefined, model: string | null): string | null {
  const trimmed = model?.trim() ?? ''

  if (!providerStatus) {
    return trimmed || null
  }

  const visible = filterVisibleModels(providerStatus.models)

  if (trimmed) {
    const matched = visible.find((m) => m.id === trimmed || m.id.toLowerCase() === trimmed.toLowerCase())
    return matched ? matched.id : trimmed
  }

  const fallback = visible.find((m) => m.isDefault) ?? visible[0]
  return fallback ? fallback.id : null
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

function pickFallbackCandidate(params: {
  currentProvider: ProviderKind
  currentModel: string | null
  category: AutoSwitchCategory
  targetMode: 'ask' | 'write'
  providers: readonly ProviderStatus[]
  approvalDefaults: ProjectApprovalModes | null
  triedKeys: ReadonlySet<string>
}): FallbackCandidate | null {
  const { currentProvider, currentModel, category, targetMode, providers, approvalDefaults, triedKeys } = params

  const sameProviderCandidates = (): FallbackCandidate[] => {
    const status = providers.find((p) => p.kind === currentProvider)

    if (!status || !isProviderCompatibleWithMode(status, targetMode, approvalDefaults)) {
      return []
    }

    const visible = filterVisibleModels(status.models)
    const ordered = [
      ...visible.filter((m) => m.isDefault),
      ...visible.filter((m) => !m.isDefault),
    ]
    const list: FallbackCandidate[] = []

    for (const model of ordered) {
      const key = candidateKey(currentProvider, model.id)

      if (triedKeys.has(key) || (currentModel && model.id.toLowerCase() === currentModel.trim().toLowerCase())) {
        continue
      }

      list.push({
        provider: currentProvider,
        model: model.id,
        effort: currentProvider === 'geminiCli' ? null : (model.defaultEffort ?? model.efforts?.[0] ?? null),
        providerLabel: status.displayName,
      })
    }

    return list
  }

  // D5: only a broken model is replaced automatically, and only by the same provider. Changing provider ends the
  // conversation and sends it elsewhere, so the user decides that.
  return category === 'model' ? (sameProviderCandidates()[0] ?? null) : null
}

function formatAutoSwitchNotice(
  fromProvider: ProviderKind,
  fromModel: string | null,
  next: FallbackCandidate,
  reason: string | null,
  providers: readonly ProviderStatus[],
): string {
  const fromProviderLabel =
    providers.find((p) => p.kind === fromProvider)?.displayName ?? terminalProviderLabel(fromProvider)
  const fromTarget =
    fromProvider === next.provider && fromModel ? `${fromProviderLabel} (${fromModel})` : fromProviderLabel
  const toTarget = next.model ? `${next.providerLabel} (${next.model})` : next.providerLabel
  const cleanReason = reason?.trim() || 'Model error'
  return `Switched to ${toTarget} because ${fromTarget} failed: ${cleanReason}`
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

function readEventString(data: Record<string, unknown> | undefined, key: string): string | null {
  const value = data?.[key]

  if (typeof value === 'string' && value.trim().length > 0) {
    return value.trim()
  }

  return null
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
  queuedMessages: QueuedFollowUpMessage[]
  pendingApprovals: Array<{ sessionId: string; approval: PendingApproval }>
  provider: ProviderKind
  model: string | null
  effort: string | null
  approvalMode: ApprovalMode
  intent: ChatIntent
  isUnconfiguredBacklog: boolean
  streaming: boolean
  busy: boolean
  workflowBusy: boolean
  approvalBusyId: string | null
  approvalError: string | null
  streamError: string | null
  autoSwitchNotice: string | null
  fullAccessDialogOpen: boolean
  failure: ChatFailure | null
  pendingSwitch: PendingAgentSwitch | null
  confirmSwitch: (includeSummary: boolean) => Promise<boolean>
  cancelSwitch: () => void
  retryFailed: () => Promise<boolean>
  switchAfterFailure: () => void
  setIntent: (intent: ChatIntent) => void
  dismissAutoSwitchNotice: () => void
  sendMessage: (text: string) => Promise<boolean>
  cancelQueuedFollowUp: (messageId: string) => Promise<string | null>
  compactNext: boolean
  toggleCompact: () => void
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

  const [selectedProvider, setSelectedProvider] = useState<ProviderKind | null>(null)
  const [selectedModel, setSelectedModel] = useState<string | null>(null)
  const [selectedEffort, setSelectedEffort] = useState<string | null>(null)
  /** The level of the whole ticket: the saved one, or what the user just picked. */
  const [selectedApprovalMode, setSelectedApprovalMode] = useState<ApprovalMode | null>(null)
  const [selectedIntent, setIntent] = useState<ChatIntent>('changeCode')

  const [busy, setBusy] = useState(false)
  const [workflowBusy, setWorkflowBusy] = useState(false)
  const [approvalBusyId, setApprovalBusyId] = useState<string | null>(null)
  const [approvalError, setApprovalError] = useState<string | null>(null)
  const [streamError, setStreamError] = useState<string | null>(null)
  const [autoSwitchNotice, setAutoSwitchNotice] = useState<string | null>(null)
  const [fullAccessDialogOpen, setFullAccessDialogOpen] = useState(false)
  const [pendingSwitch, setPendingSwitch] = useState<PendingAgentSwitch | null>(null)
  const [fullAccessConfirmedLocal, setFullAccessConfirmedLocal] = useState(false)

  const ticketIdRef = useRef(ticketId)
  const projectIdRef = useRef(projectId)
  const activeSessionIdRef = useRef<string | null>(null)
  const sessionRef = useRef<Session | null>(null)
  const activeStreamRef = useRef<ActiveStreamState>(EMPTY_ACTIVE_STREAM)
  const providersRef = useRef<ProviderStatus[]>([])
  const approvalDefaultsRef = useRef<ProjectApprovalModes | null>(null)
  const selectedApprovalModeRef = useRef<ApprovalMode | null>(null)
  const fullAccessConfirmedRef = useRef(false)
  const lastSeqRef = useRef(0)
  const pendingFullAccessPromptRef = useRef<string | null>(null)
  /** The user's choice in the switch dialog, used by the next new session. */
  const includeSummaryRef = useRef(true)
  const [compactSession, setCompactSession] = useState<string | null>(null)
  const snapshotRequestIdRef = useRef(0)
  const sessionsRequestIdRef = useRef(0)
  const queueRequestIdRef = useRef(0)
  const priorDetailsCacheRef = useRef<Map<string, SessionDetail>>(new Map())
  const autoSwitchStateRef = useRef<PromptAutoSwitchState | null>(null)
  const asyncSwitchRef = useRef<
    (failedSession: Session, errorCode: string | null, errorMessage: string | null, errorKey: string) => Promise<void>
  >(async () => undefined)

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
    providersRef.current = providers
  }, [providers])

  useEffect(() => {
    approvalDefaultsRef.current = approvalDefaults
  }, [approvalDefaults])

  useEffect(() => {
    selectedApprovalModeRef.current = selectedApprovalMode
  }, [selectedApprovalMode])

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

        const switchState = autoSwitchStateRef.current

        if (switchState && switchState.activeSessionId === detail.session.id) {
          if (detail.session.status === 'failed') {
            const latestErrorEvent = [...nextEvents].reverse().find((ev) => ev.type === 'error')
            const errCode =
              readEventString(latestErrorEvent?.data, 'code') ?? detail.session.statusCode ?? null
            const errDetail =
              readEventString(latestErrorEvent?.data, 'message') ??
              readEventString(latestErrorEvent?.data, 'detail') ??
              detail.session.statusDetail ??
              null
            void asyncSwitchRef.current(detail.session, errCode, errDetail, `${detail.session.id}:failed`)
          } else if (detail.session.status === 'idle' || detail.session.status === 'completed') {
            autoSwitchStateRef.current = null
          }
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

        setRunningStep(pickRunningStep(list))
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
    setApprovalError(null)
    setStreamError(null)
    setAutoSwitchNotice(null)
    setSelectedProvider(null)
    setSelectedModel(null)
    setSelectedEffort(null)
    setSelectedApprovalMode(null)
    setPendingSwitch(null)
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
    includeSummaryRef.current = true
    autoSwitchStateRef.current = null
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
      let asyncErrorEvent: { seq: number; code: string | null; message: string | null } | null = null
      let succeededTurn = false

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

        if (evType === 'error') {
          asyncErrorEvent = {
            seq,
            code: readEventString(data, 'code'),
            message: readEventString(data, 'message') ?? readEventString(data, 'detail') ?? readEventString(data, 'error'),
          }
        } else if (evType === 'turnCompleted') {
          const outcome = readEventString(data, 'outcomeStatus') ?? readEventString(data, 'status')

          if (!outcome || outcome === 'ok' || outcome === 'completed' || outcome === 'success') {
            succeededTurn = true
          }
        }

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

      if (asyncErrorEvent && sessionRef.current && sessionRef.current.id === targetSessionId) {
        void asyncSwitchRef.current(
          sessionRef.current,
          asyncErrorEvent.code,
          asyncErrorEvent.message,
          `${targetSessionId}:err:${asyncErrorEvent.seq}`,
        )
      } else if (succeededTurn && autoSwitchStateRef.current?.activeSessionId === targetSessionId) {
        autoSwitchStateRef.current = null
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

  useEffect(() => {
    fullAccessConfirmedRef.current = fullAccessConfirmed
  }, [fullAccessConfirmed])

  const planning = [workflow?.column, workflowCard?.column].some((column) => column === 'plan' || column === 'planReview')
  const intent = planning && selectedIntent === 'changeCode' ? 'ask' : selectedIntent
  // Every step takes messages. Outside planning, Ask stays a read-only side question that leaves the step alone.
  const messageStep = runningStep && intent === (planning ? 'ask' : 'changeCode') ? runningStep : null
  const hasStartedBranch = Boolean(workflow?.branch || workflowCard?.branch)
  const effectiveWorkflowColumn = workflowCard?.branch
    ? workflowCard.column
    : (workflow?.column ?? workflowCard?.column ?? null)
  const isUnconfiguredBacklog = (!effectiveWorkflowColumn || effectiveWorkflowColumn === 'backlog') && !hasStartedBranch

  const streaming = Boolean(
    session &&
      (session.status === 'queued' || session.status === 'starting' || session.status === 'running'),
  )

  const timeline = useMemo(() => {
    const activeEntry: ChatHistorySession | null = session
      ? {
          session,
          messages: activeStream.sessionId === session.id ? activeStream.messages : [],
          events: activeStream.sessionId === session.id ? activeStream.events : [],
        }
      : null
    return buildMultiSessionTimeline(priorSessions, activeEntry, streaming)
  }, [priorSessions, session, activeStream, streaming])

  const triggerAsyncAutoSwitch = useCallback(
    async (
      failedSession: Session,
      errorCode: string | null,
      errorMessage: string | null,
      errorKey: string,
    ): Promise<void> => {
      if (failedSession.workflowStep) {
        return
      }

      const state = autoSwitchStateRef.current

      if (
        !state ||
        state.inFlight ||
        state.activeSessionId !== failedSession.id ||
        state.handledErrorKeys.has(errorKey) ||
        state.switchesUsed >= MAX_AUTO_SWITCHES_PER_PROMPT
      ) {
        return
      }

      const category = classifyAutoSwitchError(errorCode, errorMessage, 'async')

      if (!category) {
        return
      }

      const currentProviders = providersRef.current
      const currentDefaults = approvalDefaultsRef.current
      const targetMode = state.intent === 'ask' ? 'ask' : 'write'
      const canonicalFailed = resolveCanonicalModelId(
        currentProviders.find((p) => p.kind === failedSession.provider),
        failedSession.model,
      )
      state.triedKeys.add(candidateKey(failedSession.provider, failedSession.model))

      if (canonicalFailed) {
        state.triedKeys.add(candidateKey(failedSession.provider, canonicalFailed))
      }

      let currentFromProvider: ProviderKind = failedSession.provider
      let currentFromModel: string | null = failedSession.model
      let currentCategory: AutoSwitchCategory = category
      let currentReason: string | null = errorMessage ?? errorCode

      state.handledErrorKeys.add(errorKey)
      state.inFlight = true
      const requestTicketId = ticketIdRef.current

      try {
        while (state.switchesUsed < MAX_AUTO_SWITCHES_PER_PROMPT) {
          const fallback = pickFallbackCandidate({
            currentProvider: currentFromProvider,
            currentModel: currentFromModel,
            category: currentCategory,
            targetMode,
            providers: currentProviders,
            approvalDefaults: currentDefaults,
            triedKeys: state.triedKeys,
          })

          if (!fallback) {
            return
          }

          state.switchesUsed += 1
          state.triedKeys.add(candidateKey(fallback.provider, fallback.model))

          archiveCurrentSessionIntoHistory()
          setSelectedProvider(fallback.provider)
          setSelectedModel(fallback.model)
          setSelectedEffort(fallback.effort)
          setStreamError(null)
          setAutoSwitchNotice(
            formatAutoSwitchNotice(currentFromProvider, currentFromModel, fallback, currentReason, currentProviders),
          )

          const fallbackApproval = resolveApprovalModeForProvider(
            fallback.provider,
            targetMode,
            currentProviders,
            currentDefaults,
            selectedApprovalModeRef.current,
          )

          try {
            const created = await startChatSession(requestTicketId, {
              provider: fallback.provider,
              mode: targetMode,
              text: state.promptText,
              model: fallback.model,
              effort: fallback.effort,
              approvalMode: fallbackApproval,
              confirmFullAccess: fallbackApproval === 'fullAccess' && fullAccessConfirmedRef.current,
              continueConversation: !state.compact,
              includeSummary: state.compact || includeSummaryRef.current,
              ...(state.autoCompactedAt !== null ? { autoCompactedAt: state.autoCompactedAt } : {}),
            })

            if (ticketIdRef.current !== requestTicketId) {
              return
            }

            state.activeSessionId = created.id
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

            if (isActive(created.status)) {
              await loadSessionQueue(created.id)
            }

            return
          } catch (retryError: unknown) {
            const retryCode = retryError instanceof ApiError ? retryError.code : null
            const retryMessage = apiErrorMessage(retryError, 'Could not retry on fallback model.')
            const retryCategory = classifyAutoSwitchError(retryCode, retryMessage, 'sync')

            if (!retryCategory || state.switchesUsed >= MAX_AUTO_SWITCHES_PER_PROMPT) {
              if (ticketIdRef.current === requestTicketId) {
                setStreamError(retryMessage)
              }

              return
            }

            currentFromProvider = fallback.provider
            currentFromModel = fallback.model
            currentCategory = retryCategory
            currentReason = retryMessage
          }
        }
      } finally {
        state.inFlight = false
      }
    },
    [archiveCurrentSessionIntoHistory, loadSessionSnapshot, loadSessionQueue],
  )

  useEffect(() => {
    asyncSwitchRef.current = triggerAsyncAutoSwitch
  }, [triggerAsyncAutoSwitch])

  const dismissAutoSwitchNotice = useCallback(() => {
    setAutoSwitchNotice(null)
  }, [])

  const executeSendMessage = useCallback(
    async (text: string, confirmedFullAccessOverride?: boolean, target?: AgentTarget): Promise<boolean> => {
      const trimmed = text.trim()

      if (!trimmed) {
        return false
      }

      setBusy(true)
      setStreamError(null)
      setAutoSwitchNotice(null)
      const requestTicketId = ticketId

      try {
        if (intent === 'changeScope') {
          const nextWf = await workflowAction(requestTicketId, 'changeScope', trimmed)
          setWorkflow(nextWf)
          setIntent('changeCode')
          onStepStarted?.('plan')
          pendingFullAccessPromptRef.current = null
          autoSwitchStateRef.current = null
          return true
        }

        if (messageStep && !target) {
          try {
            await sendChatMessage(messageStep.id, { text: trimmed, delivery: 'now' })
          } catch (error: unknown) {
            setStreamError(apiErrorMessage(error, 'Could not send the message to the running step.'))
            loadSessionsAndApprovals()
            return false
          }

          await loadStepMessages()
          return true
        }

        const targetMode: 'ask' | 'write' = intent === 'ask' ? 'ask' : 'write'
        const isFullAccessConfirmed = confirmedFullAccessOverride ?? fullAccessConfirmed
        const firstTarget: AgentTarget = target ?? {
          provider: effectiveProvider,
          model: effectiveModel,
          effort: effectiveEffort,
        }
        const initialCanonical = resolveCanonicalModelId(
          providers.find((p) => p.kind === firstTarget.provider),
          firstTarget.model,
        )
        const triedKeys = new Set<string>([candidateKey(firstTarget.provider, firstTarget.model)])

        if (initialCanonical) {
          triedKeys.add(candidateKey(firstTarget.provider, initialCanonical))
        }

        const mayCompact =
          target === undefined &&
          session !== null &&
          !session.workflowStep &&
          session.provider === firstTarget.provider &&
          (session.status === 'idle' || TERMINAL_SESSION_STATUSES.has(session.status))
        const compactRequested = session !== null && compactSession === session.id && session.provider === firstTarget.provider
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
        const switchState: PromptAutoSwitchState = {
          promptText: trimmed,
          intent,
          activeSessionId: null,
          switchesUsed: 0,
          triedKeys,
          compact,
          autoCompactedAt,
          handledErrorKeys: new Set<string>(),
          inFlight: false,
        }
        autoSwitchStateRef.current = switchState

        let attemptProvider: ProviderKind = firstTarget.provider
        let attemptModel: string | null = firstTarget.model
        let attemptEffort: string | null = firstTarget.effort
        let attemptApproval: ApprovalMode =
          targetMode === 'ask'
            ? 'readOnly'
            : target
              ? resolveApprovalModeForProvider(target.provider, targetMode, providers, approvalDefaults, selectedApprovalMode)
              : effectiveApprovalMode
        let forceNewSession = target !== undefined || compact

        while (true) {
          const canReuseSession = Boolean(
            !forceNewSession &&
              session &&
              !session.workflowStep &&
              isActive(session.status) &&
              session.mode === targetMode &&
              session.provider === attemptProvider,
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
                provider: attemptProvider,
                mode: targetMode,
                text: trimmed,
                model: attemptModel,
                effort: attemptEffort,
                approvalMode: attemptApproval,
                confirmFullAccess: attemptApproval === 'fullAccess' && isFullAccessConfirmed,
                continueConversation: !compact,
                includeSummary: compact || includeSummaryRef.current,
                ...(autoCompactedAt !== null ? { autoCompactedAt } : {}),
              })
              setCompactSession(null)
              includeSummaryRef.current = true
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
            switchState.activeSessionId = updated.id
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

            const errCode = error instanceof ApiError ? error.code : null
            const errMessage = apiErrorMessage(error, 'Could not send the message.') || 'Could not send the message.'
            const category = classifyAutoSwitchError(errCode, errMessage, 'sync')

            if (category && switchState.switchesUsed < MAX_AUTO_SWITCHES_PER_PROMPT) {
              const fallback = pickFallbackCandidate({
                currentProvider: attemptProvider,
                currentModel: attemptModel,
                category,
                targetMode,
                providers,
                approvalDefaults,
                triedKeys: switchState.triedKeys,
              })

              if (fallback) {
                switchState.switchesUsed += 1
                switchState.triedKeys.add(candidateKey(fallback.provider, fallback.model))
                setSelectedProvider(fallback.provider)
                setSelectedModel(fallback.model)
                setSelectedEffort(fallback.effort)
                setAutoSwitchNotice(
                  formatAutoSwitchNotice(attemptProvider, attemptModel, fallback, errMessage, providers),
                )
                attemptProvider = fallback.provider
                attemptModel = fallback.model
                attemptEffort = fallback.effort
                attemptApproval = resolveApprovalModeForProvider(
                  fallback.provider,
                  targetMode,
                  providers,
                  approvalDefaults,
                  selectedApprovalMode,
                )
                forceNewSession = true
                continue
              }
            }

            setStreamError(errMessage)
            return false
          }
        }
      } finally {
        setBusy(false)
      }
    },
    [
      intent,
      messageStep,
      loadStepMessages,
      loadSessionsAndApprovals,
      compactSession,
      ticketId,
      onStepStarted,
      effectiveApprovalMode,
      session,
      effectiveProvider,
      effectiveModel,
      effectiveEffort,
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
    autoSwitchStateRef.current = null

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

  const priorProviders = useMemo(
    () => new Set([...priorSessions.map((item) => item.session), session].filter((s) => s?.cliSessionId).map((s) => s!.provider)),
    [priorSessions, session],
  )

  /** Changing provider ends the conversation, so it is confirmed first (D8). Returns false when there is nothing to confirm. */
  const askToSwitch = useCallback(
    (target: AgentTarget, resendText: string | null): boolean => {
      if (!session || session.provider === target.provider || timeline.length === 0) {
        return false
      }

      setPendingSwitch({
        from: session.provider,
        ...target,
        returning: priorProviders.has(target.provider),
        running: streaming || session.status === 'awaitingApproval',
        resendText,
      })
      return true
    },
    [session, timeline.length, priorProviders, streaming],
  )

  const confirmSwitch = useCallback(
    async (includeSummary: boolean): Promise<boolean> => {
      const next = pendingSwitch

      if (!next) {
        return false
      }

      setBusy(true)
      setStreamError(null)
      autoSwitchStateRef.current = null

      try {
        if (session && isActive(session.status)) {
          const ended = await stopSession(session.id, 'switched_agent')
          setSession(ended)
          sessionRef.current = ended
        }
      } catch (error: unknown) {
        setStreamError(apiErrorMessage(error, 'Could not stop the current agent.'))
        setPendingSwitch(null)
        setBusy(false)
        return false
      }

      includeSummaryRef.current = includeSummary
      setSelectedProvider(next.provider)
      setSelectedModel(next.model)
      setSelectedEffort(next.effort)
      setPendingSwitch(null)
      setBusy(false)

      if (next.resendText) {
        return executeSendMessage(next.resendText, undefined, next)
      }

      setAutoSwitchNotice(`${terminalProviderLabel(next.provider)} answers your next message.`)
      return true
    },
    [pendingSwitch, session, executeSendMessage],
  )

  const cancelSwitch = useCallback(() => {
    setPendingSwitch(null)
  }, [])

  const failure = useMemo((): ChatFailure | null => {
    if (!session || session.status !== 'failed' || effectiveProvider !== session.provider) {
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
  }, [session, workflow?.steps, effectiveProvider, providers, approvalDefaults, timeline])

  const retryFailed = useCallback(async (): Promise<boolean> => {
    return failure?.prompt ? executeSendMessage(failure.prompt) : false
  }, [failure, executeSendMessage])

  const switchAfterFailure = useCallback(() => {
    if (!failure?.alternative) {
      return
    }

    const status = providers.find((p) => p.kind === failure.alternative)
    const visible = filterVisibleModels(status?.models ?? [])
    const model = visible.find((m) => m.isDefault) ?? visible[0]
    askToSwitch(
      {
        provider: failure.alternative,
        model: model?.id ?? null,
        effort: failure.alternative === 'geminiCli' ? null : (model?.defaultEffort ?? null),
      },
      failure.prompt,
    )
  }, [failure, providers, askToSwitch])

  const updateModelEffort = useCallback(
    async (next: { provider: ProviderKind; model: string; effort: string }) => {
      if (askToSwitch({ provider: next.provider, model: next.model || null, effort: next.effort || null }, null)) {
        return
      }

      setSelectedProvider(next.provider)
      setSelectedModel(next.model || null)
      setSelectedEffort(next.effort || null)
      setStreamError(null)
      setAutoSwitchNotice(null)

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
              patchWorkflowCardModels(projectId, nextWf)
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
          .catch((error: unknown) => {
            setStreamError(apiErrorMessage(error, 'Could not save the model for this ticket. Its next step uses the previous one.'))
          })
      }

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
    [askToSwitch, session, workflow, ticketId, projectId],
  )

  const applyApprovalMode = useCallback(
    async (nextMode: ApprovalMode, confirmed: boolean) => {
      setSelectedApprovalMode(nextMode)
      setStreamError(null)

      try {
        await saveTicketApprovalMode(ticketId, effectiveProvider, nextMode, confirmed)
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
    [ticketId, effectiveProvider, selectedApprovalMode, loadSessionsAndApprovals],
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
      autoSwitchStateRef.current = null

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
      effectiveProvider,
      effectiveModel,
      effectiveEffort,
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
    messageStep: messageStep?.workflowStep ? columnLabel(messageStep.workflowStep as Column) : null,
    queuedMessages,
    pendingApprovals,
    provider: effectiveProvider,
    model: effectiveModel,
    effort: effectiveEffort,
    approvalMode: effectiveApprovalMode,
    intent,
    isUnconfiguredBacklog,
    streaming,
    busy,
    workflowBusy,
    approvalBusyId,
    approvalError,
    streamError,
    autoSwitchNotice,
    fullAccessDialogOpen,
    failure,
    pendingSwitch,
    confirmSwitch,
    cancelSwitch,
    retryFailed,
    switchAfterFailure,
    setIntent,
    dismissAutoSwitchNotice,
    sendMessage,
    cancelQueuedFollowUp,
    compactNext: compactSession !== null && compactSession === session?.id,
    toggleCompact: () => setCompactSession((id) => (id === session?.id ? null : session?.id ?? null)),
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
