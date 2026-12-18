import { useCallback, useEffect, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  CircleDot,
  Clock,
  Hand,
  History,
  ListStart,
  Loader2,
  LogIn,
  MoreHorizontal,
  PauseCircle,
  Power,
  RotateCw,
  Send,
  Square,
  StopCircle,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { Chip, type ChipTone } from '../../components/Chip'
import { QuotaMeter } from '../../components/QuotaMeter'
import {
  APPROVAL_MODES,
  defaultApprovalModeFor,
  listProjectApprovalModes,
  setProjectApprovalMode,
  supportedApprovalModesFor,
  type ApprovalMode,
  type ProjectApprovalModes,
} from '../../lib/approvals'
import { FullAccessConfirmDialog } from '../../components/FullAccessConfirmDialog'
import { ApiError } from '../../lib/api'
import {
  isProviderReady,
  listAdditionalProviders,
  listProviders,
  openProviderLogin,
  type AdditionalCliReadiness,
  type ProviderKind,
  type ProviderQuota,
  type ProviderStatus,
} from '../../lib/providers'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import {
  interruptSession,
  isActive,
  resolveApproval,
  runNextSession,
  sendSessionMessage,
  setSessionApprovalMode,
  startTicketSession,
  stopSession,
  type AgentMode,
  type MessageDelivery,
  type Session,
  type SessionStatus,
} from '../../lib/sessions'
import { columnLabel, getWorkflow, workflowAction, type Workflow } from '../../lib/workflow'
import { DEFAULT_CHOICE, effortLabel, ModelEffortPicker, type ModelChoice } from '../providers/ModelEffortPicker'
import { ApprovalMenu } from './ApprovalMenu'
import { CalmError } from './CalmError'
import { ChatTimeline } from './ChatTimeline'
import { selectDefaultSession, useTicketSession } from './useTicketSession'

const STATUS: Record<SessionStatus, { icon: LucideIcon; label: string; tone: ChipTone; spin?: boolean }> = {
  queued: { icon: Clock, label: 'Queued', tone: 'neutral' },
  starting: { icon: Loader2, label: 'Starting', tone: 'running', spin: true },
  running: { icon: Loader2, label: 'Working', tone: 'running', spin: true },
  awaitingApproval: { icon: Hand, label: 'Needs approval', tone: 'warning' },
  idle: { icon: CircleDot, label: 'Idle', tone: 'neutral' },
  completed: { icon: CheckCircle2, label: 'Ended', tone: 'neutral' },
  failed: { icon: XCircle, label: 'Failed', tone: 'danger' },
  cancelled: { icon: StopCircle, label: 'Stopped', tone: 'neutral' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'warning' },
}

const FAILED_STATUS: Record<string, { icon: LucideIcon; label: string; tone: ChipTone }> = {
  auth_expired: { icon: AlertTriangle, label: 'Sign-in expired', tone: 'warning' },
  rate_limited: { icon: AlertTriangle, label: 'Rate limited', tone: 'warning' },
}

const PROVIDER_NAME: Record<ProviderKind, string> = {
  claudeCode: 'Claude Code',
  codex: 'Codex',
  geminiCli: 'Gemini CLI',
}

const SESSION_MODE: Record<AgentMode, string> = {
  ask: 'Ask (read-only)',
  write: 'Workflow step (writes code)',
  review: 'Review (read-only)',
}

/** D8: the intent is chosen explicitly; nothing classifies a message behind the user's back. */
type ChatMode = 'ask' | 'changeCode' | 'changeScope'

const CHAT_MODES: readonly { id: ChatMode; label: string }[] = [
  { id: 'ask', label: 'Ask' },
  { id: 'changeCode', label: 'Change code' },
  { id: 'changeScope', label: 'Change scope' },
]

const WORKFLOW_EVENTS = ['WorkflowChanged'] as const
const PROVIDER_EVENTS = ['ProviderChanged'] as const
const APPROVAL_EVENTS = ['ApprovalModesChanged'] as const

/** Scroll position per session, kept while the user switches tickets or tabs (the panel remounts). */
const scrollMemory = new Map<string, { top: number; pinned: boolean }>()

function sessionLabel(s: Session, index: number, total: number): string {
  const when = new Date(s.createdAt).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
  return `#${total - index} · ${SESSION_MODE[s.mode] ?? s.mode} · ${STATUS[s.status].label} · ${when}`
}

const isTurnRunning = (s: SessionStatus) => s === 'starting' || s === 'running' || s === 'awaitingApproval'

/** D17: why a queued session has not launched yet (its status code while queued). */
const QUEUE_REASON: Record<string, string> = {
  waiting_subscription: 'Waiting for the subscription: another session of this provider is running',
  waiting_workspace: 'Waiting for the workspace: another run is writing in it',
  waiting_slot: 'Waiting for a free agent slot',
}

function SessionStatusBadge({ session }: { session: Session }) {
  const override = session.status === 'failed' && session.statusCode ? FAILED_STATUS[session.statusCode] : undefined
  const s = override ?? STATUS[session.status]
  const label = session.status === 'queued' && session.queuePosition ? `Queued #${session.queuePosition}` : s.label
  const why = session.status === 'queued' && session.statusCode ? QUEUE_REASON[session.statusCode] : undefined
  const spin = !override && STATUS[session.status].spin === true

  return (
    <Chip tone={s.tone} icon={s.icon} spin={spin} title={why} className="text-[12px]">
      {label}
      {why && <span className="sr-only">. {why}</span>}
    </Chip>
  )
}

function SessionApprovalBadge({ session }: { session: Session }) {
  const effective: ApprovalMode = session.mode === 'write' ? (session.approvalMode ?? 'ask') : 'readOnly'
  const meta = APPROVAL_MODES[effective] ?? APPROVAL_MODES.ask
  const pending =
    session.mode === 'write' && session.pendingApprovalMode && session.pendingApprovalMode !== effective ? session.pendingApprovalMode : null
  const pendingMeta = pending ? APPROVAL_MODES[pending] : null
  const title =
    session.mode !== 'write'
      ? 'Explain, Plan, reviews and Ask only read files. The access level you pick applies when an agent changes code (Implement or Change code).'
      : pendingMeta
        ? `${meta.help} Next turn: ${pendingMeta.label}.`
        : meta.help

  return (
    <Chip tone={meta.tone} icon={meta.icon} title={title} className="text-[12px]">
      {meta.label}
      {pendingMeta && <span className="text-[12px] text-muted-foreground"> → {pendingMeta.label}</span>}
    </Chip>
  )
}

interface ActionError {
  message: string
  detail?: string | null
  code?: string | null
  retry?: () => void
}

interface Props {
  ticketId: string
  projectId?: string | null
  realtime: Realtime | null
}

/** Chat tab: Ask the ticket's agent (read-only), stream the reply, steer/queue/interrupt, answer approvals. */
export function ChatPanel({ ticketId, projectId = null, realtime }: Props) {
  const [viewSessionId, setViewSessionId] = useState<string | null>(null)
  const { chat, sessions, loading, error: loadError, reload } = useTicketSession(ticketId, realtime, viewSessionId)
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [mode, setMode] = useState<ChatMode>('ask')
  const [providers, setProviders] = useState<ProviderStatus[] | null>(null)
  const [additional, setAdditional] = useState<AdditionalCliReadiness[]>([])
  const [provider, setProvider] = useState<ProviderKind | ''>('')
  const [modelChoices, setModelChoices] = useState<Partial<Record<ProviderKind, ModelChoice>>>({})
  const [text, setText] = useState('')
  const [proposal, setProposal] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<ActionError | null>(null)
  const [loginNotice, setLoginNotice] = useState<{ sessionId: string; text: string } | null>(null)
  const [menuOpen, setMenuOpen] = useState(false)
  const [projectApprovals, setProjectApprovals] = useState<ProjectApprovalModes | null>(null)
  const [localApprovals, setLocalApprovals] = useState<Partial<Record<ProviderKind, ApprovalMode>>>({})
  const [localFullAccessConfirmed, setLocalFullAccessConfirmed] = useState(false)
  const [pendingFullAccess, setPendingFullAccess] = useState<{ provider: ProviderKind; target: 'session' | 'project' } | null>(null)
  const scroller = useRef<HTMLDivElement>(null)
  const pinned = useRef(true)
  const providerLoadSeq = useRef(0)
  const menuRef = useRef<HTMLDivElement>(null)
  const menuButtonRef = useRef<HTMLButtonElement>(null)

  const loadProviders = useCallback(() => {
    const seq = ++providerLoadSeq.current
    Promise.all([
      listProviders().catch(() => [] as ProviderStatus[]),
      listAdditionalProviders().catch(() => [] as AdditionalCliReadiness[]),
    ])
      .then(([list, extra]) => {
        if (seq !== providerLoadSeq.current) {
          return
        }

        const primary = Array.isArray(list) ? list : []
        const extraList = Array.isArray(extra) ? extra.filter((a) => typeof a?.kind === 'string') : []
        setProviders(primary)
        setAdditional(extraList)
        const readyKinds = new Set<ProviderKind>([
          ...primary.filter(isProviderReady).map((p) => p.kind),
          ...extraList.filter((a) => a.readyForAsk).map((a) => a.kind),
        ])
        const firstReady = primary.find(isProviderReady)?.kind ?? extraList.find((a) => a.readyForAsk)?.kind ?? ''
        setProvider((current) => (current && readyKinds.has(current) ? current : firstReady))
      })
      .catch(() => {
        if (seq !== providerLoadSeq.current) {
          return
        }

        setProviders([])
        setAdditional([])
      })
  }, [])

  useEffect(() => {
    loadProviders()
    return () => {
      providerLoadSeq.current += 1
    }
  }, [loadProviders])

  useRealtimeEvents(realtime, PROVIDER_EVENTS, null, loadProviders)

  const loadWorkflow = useCallback(() => {
    getWorkflow(ticketId)
      .then((w) => setWorkflow(typeof w?.column === 'string' ? w : null))
      .catch(() => setWorkflow(null))
  }, [ticketId])

  useEffect(() => {
    loadWorkflow()
  }, [loadWorkflow])

  useRealtimeEvents(realtime, WORKFLOW_EVENTS, projectId, loadWorkflow)

  const loadApprovals = useCallback(() => {
    if (!projectId) {
      return
    }

    listProjectApprovalModes(projectId)
      .then((res) => {
        if (res && Array.isArray(res.providers)) {
          setProjectApprovals(res)
        }
      })
      .catch(() => {
        // Optional when older mocks or offline tests omit this endpoint.
      })
  }, [projectId])

  useEffect(() => {
    loadApprovals()
  }, [loadApprovals])

  useRealtimeEvents(realtime, APPROVAL_EVENTS, projectId, loadApprovals)

  // Close the session/quota menu on Escape or outside click.
  useEffect(() => {
    if (!menuOpen) {
      return undefined
    }

    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault()
        setMenuOpen(false)
        menuButtonRef.current?.focus()
      }
    }

    const onPointerDown = (e: MouseEvent) => {
      if (menuRef.current && !menuRef.current.contains(e.target as Node)) {
        setMenuOpen(false)
      }
    }

    document.addEventListener('keydown', onKey)
    document.addEventListener('mousedown', onPointerDown)
    return () => {
      document.removeEventListener('keydown', onKey)
      document.removeEventListener('mousedown', onPointerDown)
    }
  }, [menuOpen])

  const inWorkflow = workflow !== null && workflow.column !== 'backlog'
  const stepRunning = inWorkflow && workflow.substate === 'running'
  // D17: one agent session per ticket. Ask steers a running Implement step; read-only steps (Explain, Plan, reviews) are left alone.
  const askBlocked = mode === 'ask' && stepRunning && workflow.column !== 'implement' && workflow.column !== 'testing'
  const rework = mode !== 'ask'

  const session = chat?.detail.session ?? null
  const defaultSession = selectDefaultSession(sessions)
  const active = session !== null && isActive(session.status)
  // Viewing a non-active earlier session is read-only: messages go to the active or latest session.
  const viewingOld = viewSessionId !== null && !active && defaultSession !== undefined && defaultSession.id !== viewSessionId
  const running = session !== null && isTurnRunning(session.status)

  const sessionId = session?.id ?? null

  // Restore where the user was in this session before the panel was closed.
  useLayoutEffect(() => {
    const el = scroller.current
    const memory = sessionId ? scrollMemory.get(sessionId) : undefined

    if (el && memory) {
      pinned.current = memory.pinned

      if (!memory.pinned) {
        el.scrollTop = memory.top
      }
    }
  }, [sessionId])

  // Keep the newest output in view unless the user scrolled up to read.
  useLayoutEffect(() => {
    const el = scroller.current

    if (el && pinned.current) {
      el.scrollTop = el.scrollHeight
    }
  }, [chat])

  const run = async (action: () => Promise<unknown>, fallback: string, retry?: () => void) => {
    setBusy(true)
    setError(null)

    try {
      await action()
      await reload()
      return true
    } catch (e) {
      if (e instanceof ApiError) {
        setError({ message: e.message, detail: e.detail, code: e.code, retry })
      } else {
        setError({ message: fallback, retry })
      }

      return false
    } finally {
      setBusy(false)
    }
  }

  // D8: Ask (read-only) may only continue an ended Ask session — never resume an ended workflow write or review session.
  const choice: ModelChoice = (provider ? modelChoices[provider] : undefined) ?? DEFAULT_CHOICE
  const choiceChanged =
    session !== null && ((choice.model !== '' && choice.model !== session.model) || (choice.effort !== '' && choice.effort !== (session.effort ?? '')))
  // A different model or reasoning effort needs a new session: a CLI session keeps the model it started with.
  const canContinueAsk = session !== null && !active && session.mode === 'ask' && (provider === '' || provider === session.provider) && !choiceChanged

  const send = async (delivery: MessageDelivery) => {
    const value = text.trim()

    if (!value || busy || askBlocked || viewingOld) {
      return
    }

    if (rework) {
      const ok = await run(
        () => workflowAction(ticketId, mode, value),
        'Could not send the change request.',
        () => void send(delivery),
      )

      if (ok) {
        setText('')
        setMode('ask')
        loadWorkflow()
      }

      return
    }

    const ok = await run(
      async () => {
        if (session && (active || canContinueAsk)) {
          await sendSessionMessage(session.id, value, delivery)
        } else {
          if (!provider) {
            throw new ApiError(400, 'Choose an agent first. Set one up in Settings → Providers.')
          }

          await startTicketSession(ticketId, {
            provider,
            mode: 'ask',
            text: value,
            model: choice.model || undefined,
            effort: choice.effort || undefined,
          })
        }
      },
      'Could not send the message.',
      () => void send(delivery),
    )

    if (ok) {
      setText('')
      pinned.current = true
    }
  }

  const onSubmit = (e: FormEvent) => {
    e.preventDefault()
    void send(running && session?.steering === 'inject' ? 'steer' : 'queue')
  }

  const onKeyDown = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    // Alt+M cycles the mode (Tab stays focus navigation, WCAG 2.1.2).
    if (e.altKey && !e.ctrlKey && e.key.toLowerCase() === 'm' && inWorkflow) {
      e.preventDefault()
      setMode((m) => (m === 'ask' ? 'changeCode' : m === 'changeCode' ? 'changeScope' : 'ask'))
      return
    }

    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
      e.preventDefault()
      void send(running && session?.steering === 'inject' ? 'steer' : 'queue')
    }
  }

  const onModeKeyDown = (e: KeyboardEvent<HTMLButtonElement>) => {
    const currentIndex = CHAT_MODES.findIndex((m) => m.id === mode)

    if (e.key === 'ArrowRight' || e.key === 'ArrowDown') {
      e.preventDefault()
      const next = CHAT_MODES[(currentIndex + 1) % CHAT_MODES.length]!
      setMode(next.id)
    } else if (e.key === 'ArrowLeft' || e.key === 'ArrowUp') {
      e.preventDefault()
      const prev = CHAT_MODES[(currentIndex - 1 + CHAT_MODES.length) % CHAT_MODES.length]!
      setMode(prev.id)
    }
  }

  const askLabel =
    !session || !active ? (session && session.mode === 'ask' && provider === session.provider ? 'Continue' : 'Ask') : running ? (session.steering === 'inject' ? 'Steer' : 'Queue') : 'Send'
  const primaryLabel = mode === 'changeCode' ? 'Change code' : mode === 'changeScope' ? 'Change scope' : askLabel
  const primaryHint = viewingOld
    ? 'Viewing an earlier session (read-only). Choose Latest session to chat.'
    : rework
      ? mode === 'changeCode'
        ? 'Starts a new revision: back to Implement with your request.'
        : 'Starts a new revision: back to Plan with your request.'
      : askBlocked
        ? `The ${columnLabel(workflow!.column)} step is running. Ask when it finishes, or stop it in Overview.`
        : stepRunning && workflow!.column === 'implement' && active
          ? running && session?.steering === 'inject'
            ? 'Goes into the Implement step that is running.'
            : 'Goes to the Implement step when its current turn ends.'
          : running && session?.steering === 'inject'
            ? 'Adds your message to the turn that is running.'
            : running
              ? 'Sends your message when the current turn ends.'
              : undefined

  if (loading && !chat) {
    return (
      <p className="flex items-center gap-2 p-4 text-[13px] text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Loading conversation…
      </p>
    )
  }

  const usableProviders = (providers ?? []).filter(isProviderReady)
  const readyAdditional = additional.filter((a) => a.readyForAsk)
  const blockedAdditional = additional.filter((a) => !a.readyForAsk && a.installed && a.blockedReason)
  const selectedAdditional = readyAdditional.find((a) => a.kind === provider) ?? null
  const selectableAskAgents: Array<{ kind: ProviderKind; label: string }> = [
    ...usableProviders.map((p) => ({ kind: p.kind, label: p.displayName })),
    ...readyAdditional.map((a) => ({ kind: a.kind, label: a.allowedModes.includes('write') ? a.name : `${a.name} (Ask only)` })),
  ]
  // D5: use whichever quota report is fresher — the latest streamed event or the provider record updated via ProviderChanged.
  const liveQuota = chat?.detail.events.findLast((e) => e.type === 'quota')?.data.quota as ProviderQuota | undefined
  const savedQuota = session ? (providers?.find((p) => p.kind === session.provider)?.quota ?? null) : null
  const quota = liveQuota && savedQuota ? (savedQuota.updatedAt > liveQuota.updatedAt ? savedQuota : liveQuota) : (liveQuota ?? savedQuota)
  const surfaceQuota = quota !== null && (quota.limited || quota.usingOverage)

  const canRelogin =
    !viewingOld &&
    session !== null &&
    session.status === 'failed' &&
    session.statusCode === 'auth_expired' &&
    (session.provider === 'claudeCode' || session.provider === 'codex')

  const relogin = async () => {
    if (!session) {
      return
    }

    setBusy(true)
    setError(null)
    setLoginNotice(null)

    try {
      await openProviderLogin(session.provider)
      setLoginNotice({
        sessionId: session.id,
        text: 'A console window opened with the official login command. Finish signing in there, then continue the chat.',
      })
    } catch (e) {
      setError({
        message: e instanceof ApiError ? e.message : 'Could not open the login command.',
        detail: e instanceof ApiError ? e.detail : null,
        retry: () => void relogin(),
      })
    } finally {
      setBusy(false)
    }
  }

  const sessionFailed = session !== null && session.status === 'failed' && !active
  const activeWriteSession = active && session !== null && session.mode === 'write'
  const composerProvider: ProviderKind | '' = activeWriteSession
    ? session.provider
    : inWorkflow && mode === 'changeCode' && workflow?.codeProvider
      ? workflow.codeProvider
      : !active && !rework && provider
        ? provider
        : session?.provider ?? provider
  const currentProjectApprovals = projectId && projectApprovals?.projectId === projectId ? projectApprovals : null
  const composerAdditional = additional.find((a) => a.kind === composerProvider) ?? null
  const supportedApprovalModes = supportedApprovalModesFor(composerProvider, currentProjectApprovals, composerAdditional?.supportedApprovalModes)
  const isReadOnlyProvider = supportedApprovalModes.length === 1 && supportedApprovalModes[0] === 'readOnly'
  const composerApprovalMode: ApprovalMode = isReadOnlyProvider
    ? 'readOnly'
    : activeWriteSession
      ? (session.approvalMode ?? 'ask')
      : currentProjectApprovals
        ? defaultApprovalModeFor(composerProvider, currentProjectApprovals, composerAdditional?.supportedApprovalModes)
        : (composerProvider ? localApprovals[composerProvider] : undefined) ??
          defaultApprovalModeFor(composerProvider, null, composerAdditional?.supportedApprovalModes)
  const composerPendingApproval: ApprovalMode | null = activeWriteSession ? (session.pendingApprovalMode ?? null) : null
  const fullAccessConfirmed = currentProjectApprovals?.fullAccessConfirmed ?? localFullAccessConfirmed
  const approvalMenuNote = isReadOnlyProvider
    ? 'This provider only supports read-only Ask sessions.'
    : activeWriteSession && running
      ? 'Changes apply from the next turn without restarting the running turn.'
      : mode === 'ask' && !activeWriteSession
        ? 'Ask mode stays read-only; this level applies to code changes.'
        : null

  const applyApprovalSelection = async (targetProvider: ProviderKind, nextMode: ApprovalMode, target: 'session' | 'project', confirmFullAccess: boolean) => {
    if (target === 'session' && session) {
      const ok = await run(
        async () => {
          await setSessionApprovalMode(session.id, nextMode, confirmFullAccess)

          if (confirmFullAccess) {
            if (projectId) {
              loadApprovals()
            } else {
              setLocalFullAccessConfirmed(true)
            }
          }
        },
        'Could not update the approval level.',
      )

      if (ok && confirmFullAccess) {
        setLocalFullAccessConfirmed(true)
      }

      return
    }

    if (projectId) {
      setBusy(true)
      setError(null)

      try {
        const updated = await setProjectApprovalMode(projectId, targetProvider, nextMode, confirmFullAccess)
        setProjectApprovals(updated)
      } catch (e) {
        if (e instanceof ApiError) {
          setError({ message: e.message, detail: e.detail, code: e.code })
        } else {
          setError({ message: 'Could not update the approval level.' })
        }
      } finally {
        setBusy(false)
      }

      return
    }

    setLocalApprovals((prev) => ({ ...prev, [targetProvider]: nextMode }))

    if (confirmFullAccess) {
      setLocalFullAccessConfirmed(true)
    }
  }

  const handleApprovalSelect = (nextMode: ApprovalMode) => {
    if (!composerProvider) {
      return
    }

    const target: 'session' | 'project' = activeWriteSession && mode !== 'changeScope' ? 'session' : 'project'

    if (nextMode === 'fullAccess' && !fullAccessConfirmed) {
      setPendingFullAccess({ provider: composerProvider, target })
      return
    }

    void applyApprovalSelection(composerProvider, nextMode, target, false)
  }

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-surface">
      {session && (
        <header className="flex flex-col gap-2 border-b border-border bg-surface px-4 py-2.5">
          <div className="flex items-center gap-2 text-[13px]">
            <SessionStatusBadge session={session} />
            <SessionApprovalBadge session={session} />
            <span
              className="min-w-0 flex-1 truncate text-[12px] text-muted-foreground"
              title={`${PROVIDER_NAME[session.provider]}${session.model ? ` · ${session.model}` : ''} · ${SESSION_MODE[session.mode] ?? session.mode}`}
            >
              {PROVIDER_NAME[session.provider]}
              {session.model && <span className="font-mono text-[12.5px]"> · {session.model}</span>}
              {session.effort && <span> · {effortLabel(session.effort)}</span>}
              <span> · {SESSION_MODE[session.mode] ?? session.mode}</span>
            </span>
            <div ref={menuRef} className="relative shrink-0">
              <Button
                ref={menuButtonRef}
                variant="icon"
                aria-label="Session options"
                title="Sessions and usage"
                aria-haspopup="true"
                aria-expanded={menuOpen}
                onClick={() => setMenuOpen((o) => !o)}
              >
                <MoreHorizontal aria-hidden="true" className="size-4" />
              </Button>
              {menuOpen && (
                <div
                  role="region"
                  aria-label="Session options"
                  className="absolute right-0 top-10 z-20 flex w-80 max-w-[calc(100vw-2rem)] flex-col gap-3 rounded-card border border-border bg-card p-3 shadow-card-drag"
                >
                  {quota && (
                    <section aria-label="Usage" className="flex flex-col gap-1.5">
                      <h3 className="text-[13px] font-semibold text-muted-foreground">Usage</h3>
                      <div className="text-[13px] text-foreground">
                        <QuotaMeter quota={quota} />
                      </div>
                    </section>
                  )}
                  <section aria-label="Sessions" className={`flex flex-col gap-1.5 ${quota ? 'border-t border-border pt-2.5' : ''}`}>
                    <h3 className="text-[13px] font-semibold text-muted-foreground">Sessions ({sessions.length})</h3>
                    <div
                      role="menu"
                      aria-label="Session history"
                      onKeyDown={(e) => {
                        if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') {
                          return
                        }

                        e.preventDefault()
                        const items = Array.from(e.currentTarget.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]'))
                        const index = items.indexOf(document.activeElement as HTMLButtonElement)

                        if (items.length === 0) {
                          return
                        }

                        const nextIndex = e.key === 'ArrowDown' ? (index + 1) % items.length : (index - 1 + items.length) % items.length
                        items[nextIndex]?.focus()
                      }}
                      className="flex max-h-56 flex-col gap-0.5 overflow-y-auto"
                    >
                      <button
                        type="button"
                        role="menuitemradio"
                        aria-checked={viewSessionId === null}
                        onClick={() => {
                          setViewSessionId(null)
                          setMenuOpen(false)
                          menuButtonRef.current?.focus()
                        }}
                        className={`flex w-full cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-[13px] transition-colors duration-150 ease-out hover:bg-muted ${
                          viewSessionId === null ? 'bg-muted font-medium text-foreground' : 'text-muted-foreground'
                        }`}
                      >
                        <Check aria-hidden="true" className={`size-3.5 shrink-0 ${viewSessionId === null ? 'text-primary' : 'opacity-0'}`} />
                        <span className="min-w-0 flex-1 truncate">Latest session</span>
                      </button>
                      {sessions.map((s, i) => {
                        const selected = viewSessionId === s.id
                        return (
                          <button
                            key={s.id}
                            type="button"
                            role="menuitemradio"
                            aria-checked={selected}
                            onClick={() => {
                              setViewSessionId(s.id)
                              setMenuOpen(false)
                              menuButtonRef.current?.focus()
                            }}
                            className={`flex w-full cursor-pointer items-center gap-2 rounded-input px-2.5 py-1.5 text-left text-[12px] transition-colors duration-150 ease-out hover:bg-muted ${
                              selected ? 'bg-muted font-medium text-foreground' : 'text-muted-foreground'
                            }`}
                          >
                            <Check aria-hidden="true" className={`size-3.5 shrink-0 ${selected ? 'text-primary' : 'opacity-0'}`} />
                            <span className="min-w-0 flex-1 truncate">{sessionLabel(s, i, sessions.length)}</span>
                          </button>
                        )
                      })}
                    </div>
                  </section>
                </div>
              )}
            </div>
          </div>

          {!viewingOld && (session.status === 'queued' || running || active) && (
            <div className="flex flex-wrap items-center gap-1.5">
              {session.status === 'queued' && (
                <button
                  type="button"
                  onClick={() => void run(() => runNextSession(session.id), 'Could not move the session forward.')}
                  disabled={busy}
                  className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[12px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                >
                  <ListStart aria-hidden="true" className="size-3.5" /> Run next
                </button>
              )}
              {running && (
                <button
                  type="button"
                  onClick={() => void run(() => interruptSession(session.id), 'Could not interrupt.')}
                  disabled={busy}
                  className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[12px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                >
                  <Square aria-hidden="true" className="size-3.5" /> Interrupt
                </button>
              )}
              {active && (
                <button
                  type="button"
                  onClick={() => void run(() => stopSession(session.id), 'Could not stop the session.')}
                  disabled={busy}
                  className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[12px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                >
                  <Power aria-hidden="true" className="size-3.5 text-danger" /> End session
                </button>
              )}
            </div>
          )}

          {surfaceQuota && (
            <div className="flex items-center gap-2 text-[12px]">
              <QuotaMeter quota={quota} compact />
            </div>
          )}

          {viewingOld && (
            <div className="flex items-center gap-2 rounded-input bg-muted px-3 py-1.5 text-[12px] text-muted-foreground">
              <History aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="min-w-0 flex-1">Viewing an earlier session (read-only).</span>
              <button
                type="button"
                onClick={() => setViewSessionId(null)}
                className="cursor-pointer rounded-pill px-2 py-0.5 text-[12px] font-medium text-foreground hover:bg-card"
              >
                Latest session
              </button>
            </div>
          )}

          {sessionFailed && (
            <CalmError
              message={
                session.statusDetail ??
                (canRelogin
                  ? 'Your provider sign-in expired.'
                  : session.statusCode === 'rate_limited'
                    ? "The provider's usage limit was reached."
                    : 'The session stopped with an error.')
              }
              actionLabel={canRelogin ? 'Re-login' : 'Retry'}
              actionIcon={canRelogin ? LogIn : RotateCw}
              actionPrimary={canRelogin}
              actionDisabled={busy}
              onAction={canRelogin ? () => void relogin() : () => void reload()}
            />
          )}

          {session.statusDetail && !active && !sessionFailed && (
            <p role="status" className="text-[12px] text-muted-foreground">
              {session.statusDetail}
            </p>
          )}

          {loginNotice?.sessionId === session.id && (
            <p role="status" className="flex items-center gap-1.5 text-[12px] text-success">
              <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{loginNotice.text}</span>
            </p>
          )}
        </header>
      )}

      <div
        ref={scroller}
        onScroll={(e) => {
          const el = e.currentTarget
          pinned.current = el.scrollHeight - el.scrollTop - el.clientHeight < 48

          if (sessionId) {
            scrollMemory.set(sessionId, { top: el.scrollTop, pinned: pinned.current })
          }
        }}
        className="min-h-0 flex-1 overflow-y-auto px-4 py-3"
      >
        {chat ? (
          <ChatTimeline
            detail={chat.detail}
            onApply={inWorkflow && !viewingOld && !running && workflow.allowedActions.includes('changeCode') ? setProposal : undefined}
            busy={busy}
            onDecide={(requestId, choice) =>
              void run(
                () => resolveApproval(chat.detail.session.id, requestId, choice),
                'Could not send your decision.',
                () => void run(() => resolveApproval(chat.detail.session.id, requestId, choice), 'Could not send your decision.'),
              )
            }
          />
        ) : (
          <div className="flex h-full flex-col items-center justify-center gap-1.5 p-6 text-center">
            <h2 className="font-serif text-[20px] font-medium text-foreground">Ask the agent about this ticket</h2>
            <p className="max-w-sm text-[13px] text-muted-foreground">
              Ask mode is read-only: the agent can read the repository and the ticket without changing files.
            </p>
          </div>
        )}
      </div>

      {proposal !== null && (
        <section
          role="alertdialog"
          aria-label="Confirm code change"
          className="mx-3 mb-2 flex flex-col gap-2.5 rounded-[16px] border border-border bg-card p-3.5 shadow-card"
        >
          <label className="flex flex-col gap-1.5 text-[13px] font-medium text-foreground">
            <span>Review the request before starting a new implementation revision.</span>
            <textarea
              rows={5}
              value={proposal}
              disabled={busy}
              onChange={(e) => setProposal(e.target.value)}
              className="rounded-input border border-input bg-background p-2.5 text-[13px] text-foreground"
            />
          </label>
          <div className="flex justify-end gap-2">
            <Button variant="secondary" disabled={busy} onClick={() => setProposal(null)}>
              Cancel
            </Button>
            <Button
              variant="primary"
              disabled={busy || !proposal.trim() || viewingOld || running || !workflow?.allowedActions.includes('changeCode')}
              onClick={async () => {
                if (await run(() => workflowAction(ticketId, 'changeCode', proposal.trim()), 'Could not apply the code change.')) {
                  setProposal(null)
                  loadWorkflow()
                }
              }}
            >
              Confirm code change
            </Button>
          </div>
        </section>
      )}

      <form onSubmit={onSubmit} className="flex flex-col gap-2 border-t border-border bg-surface p-3">
        {(error || loadError) && (
          <CalmError
            message={error?.message ?? loadError ?? 'Something went wrong.'}
            detail={error?.detail}
            actionLabel={error?.code === 'auth_expired' && session ? 'Re-login' : 'Retry'}
            actionIcon={error?.code === 'auth_expired' && session ? LogIn : RotateCw}
            actionPrimary={error?.code === 'auth_expired' && session !== null}
            actionDisabled={busy}
            onAction={
              error?.code === 'auth_expired' && session
                ? () => void relogin()
                : error?.retry
                  ? error.retry
                  : () => void reload()
            }
          />
        )}

        <div className="flex flex-col gap-2 rounded-[16px] border border-input bg-card p-2.5 shadow-card transition-[border-color,box-shadow] duration-150 ease-out focus-within:border-primary">
          <label htmlFor={`chat-input-${ticketId}`} className="sr-only">
            Message to the agent
          </label>
          <textarea
            id={`chat-input-${ticketId}`}
            value={text}
            onChange={(e) => setText(e.target.value)}
            onKeyDown={onKeyDown}
            rows={3}
            placeholder={rework ? 'Describe what should change…' : running ? 'Add to the current task…' : 'Ask about this ticket…'}
            className="w-full resize-y rounded-input border-0 bg-transparent px-1.5 py-1 text-[14px] leading-[1.55] text-foreground placeholder:text-muted-foreground"
          />

          <div className="flex flex-wrap items-center gap-2 border-t border-border/60 pt-2">
            {inWorkflow && (
              <div role="radiogroup" aria-label="Mode" className="inline-flex items-center rounded-pill border border-border bg-muted p-0.5">
                {CHAT_MODES.map((m) => {
                  const selected = mode === m.id
                  return (
                    <button
                      key={m.id}
                      type="button"
                      role="radio"
                      aria-checked={selected}
                      onClick={() => setMode(m.id)}
                      onKeyDown={onModeKeyDown}
                      className={`h-7 cursor-pointer rounded-pill border px-2.5 text-[12px] transition-colors duration-150 ease-out ${
                        selected
                          ? 'border-primary bg-card font-semibold text-foreground shadow-card'
                          : 'border-transparent text-muted-foreground hover:text-foreground'
                      }`}
                    >
                      {m.label}
                    </button>
                  )
                })}
              </div>
            )}

            {composerProvider && (
              <ApprovalMenu
                value={composerApprovalMode}
                pendingValue={composerPendingApproval}
                options={supportedApprovalModes}
                disabled={busy || viewingOld}
                note={approvalMenuNote}
                onSelect={handleApprovalSelect}
              />
            )}

            {!active && !rework && (
              <label className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
                <span>Agent</span>
                <select
                  value={provider}
                  onChange={(e) => setProvider(e.target.value as ProviderKind)}
                  className="h-8 rounded-pill border border-input bg-surface px-2.5 text-[12px] text-foreground"
                >
                  {selectableAskAgents.length === 0 && <option value="">No agent ready</option>}
                  {selectableAskAgents.map((a) => (
                    <option key={a.kind} value={a.kind}>
                      {a.label}
                    </option>
                  ))}
                </select>
              </label>
            )}

            {!active && !rework && provider && (
              <ModelEffortPicker
                idPrefix={`chat-${ticketId}`}
                models={providers?.find((p) => p.kind === provider)?.models ?? []}
                value={choice}
                disabled={busy || viewingOld}
                onChange={(next) => setModelChoices((prev) => ({ ...prev, [provider]: next }))}
              />
            )}

            <div className="ml-auto flex items-center gap-2">
              {running && !rework && session?.steering !== 'inject' && (
                <button
                  type="button"
                  onClick={() => void send('interrupt')}
                  disabled={busy || text.trim().length === 0}
                  title="Interrupt the current turn, then send"
                  className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[13px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
                >
                  Stop &amp; send
                </button>
              )}
              <button
                type="submit"
                disabled={busy || askBlocked || viewingOld || text.trim().length === 0 || (!rework && !active && !canContinueAsk && !provider)}
                className="inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill bg-primary px-3.5 text-[13px] font-medium text-primary-foreground transition-opacity duration-150 ease-out hover:opacity-92 disabled:cursor-not-allowed disabled:opacity-50"
              >
                {busy ? (
                  <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                ) : (
                  <Send aria-hidden="true" className="size-3.5" />
                )}
                <span>{primaryLabel}</span>
              </button>
            </div>
          </div>
        </div>

        {!active && !rework && selectedAdditional && !selectedAdditional.allowedModes.includes('write') && (
          <p className="flex items-center gap-1.5 px-1 text-[12px] text-foreground">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
            <span>Write mode — Blocked: {selectedAdditional.writeBlockedReason ?? 'The CLI cannot request host approval before executing tools.'}</span>
          </p>
        )}

        {!active &&
          !rework &&
          blockedAdditional.map((a) => (
            <p key={a.kind} className="flex items-center gap-1.5 px-1 text-[12px] text-foreground">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>
                {a.name} — Blocked: {a.blockedReason}
              </span>
            </p>
          ))}

        <p className="px-1 text-[12px] text-muted-foreground">
          {primaryHint ?? (inWorkflow ? 'Ctrl+Enter to send · Alt+M mode' : 'Ctrl+Enter to send')}
        </p>
      </form>

      <FullAccessConfirmDialog
        open={pendingFullAccess !== null}
        busy={busy}
        onCancel={() => setPendingFullAccess(null)}
        onConfirm={() => {
          if (!pendingFullAccess) {
            return
          }

          const { provider: targetProvider, target } = pendingFullAccess
          setPendingFullAccess(null)
          void applyApprovalSelection(targetProvider, 'fullAccess', target, true)
        }}
      />
    </div>
  )
}
