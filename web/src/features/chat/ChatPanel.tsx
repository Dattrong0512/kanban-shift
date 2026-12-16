import { useCallback, useEffect, useLayoutEffect, useRef, useState, type FormEvent, type KeyboardEvent } from 'react'
import {
  AlertTriangle,
  CheckCircle2,
  CircleDot,
  Clock,
  Hand,
  ListStart,
  Loader2,
  LogIn,
  PauseCircle,
  Power,
  Send,
  Square,
  StopCircle,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { ApiError } from '../../lib/api'
import {
  listAdditionalProviders,
  listProviders,
  openProviderLogin,
  type AdditionalCliReadiness,
  type ProviderKind,
  type ProviderQuota,
  type ProviderStatus,
} from '../../lib/providers'
import { QuotaMeter } from '../../components/QuotaMeter'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import { columnLabel, getWorkflow, workflowAction, type Workflow } from '../../lib/workflow'
import {
  interruptSession,
  isActive,
  resolveApproval,
  sendSessionMessage,
  startTicketSession,
  runNextSession,
  stopSession,
  type AgentMode,
  type MessageDelivery,
  type Session,
  type SessionStatus,
} from '../../lib/sessions'
import { ChatTimeline } from './ChatTimeline'
import { useTicketSession } from './useTicketSession'

const STATUS: Record<SessionStatus, { icon: LucideIcon; label: string; tone: string; spin?: boolean }> = {
  queued: { icon: Clock, label: 'Queued', tone: 'text-muted-foreground' },
  starting: { icon: Loader2, label: 'Starting', tone: 'text-running', spin: true },
  running: { icon: Loader2, label: 'Working', tone: 'text-running', spin: true },
  awaitingApproval: { icon: Hand, label: 'Needs approval', tone: 'text-warning' },
  idle: { icon: CircleDot, label: 'Idle', tone: 'text-muted-foreground' },
  completed: { icon: CheckCircle2, label: 'Ended', tone: 'text-muted-foreground' },
  failed: { icon: XCircle, label: 'Failed', tone: 'text-danger' },
  cancelled: { icon: StopCircle, label: 'Stopped', tone: 'text-muted-foreground' },
  interrupted: { icon: PauseCircle, label: 'Interrupted', tone: 'text-warning' },
}

const PROVIDER_NAME: Record<ProviderKind, string> = {
  claudeCode: 'Claude Code',
  codex: 'Codex',
  geminiCli: 'Gemini CLI',
  openCode: 'OpenCode',
}

const SESSION_MODE: Record<AgentMode, string> = { ask: 'Ask (read-only)', write: 'Workflow step (writes code)', review: 'Review (read-only)' }

/** D8: the intent is chosen explicitly; nothing classifies a message behind the user's back. */
type ChatMode = 'ask' | 'changeCode' | 'changeScope'

const WORKFLOW_EVENTS = ['WorkflowChanged'] as const
const PROVIDER_EVENTS = ['ProviderChanged'] as const

/** Scroll position per session, kept while the user switches tickets or tabs (the panel remounts). */
const scrollMemory = new Map<string, { top: number; pinned: boolean }>()

function sessionLabel(s: Session, index: number, total: number): string {
  const when = new Date(s.createdAt).toLocaleString(undefined, { month: 'short', day: 'numeric', hour: '2-digit', minute: '2-digit' })
  return `#${total - index} · ${SESSION_MODE[s.mode] ?? s.mode} · ${STATUS[s.status].label} · ${when}`
}

const isTurnRunning = (s: SessionStatus) => s === 'starting' || s === 'running' || s === 'awaitingApproval'

function usable(p: ProviderStatus) {
  return p.installed && (p.auth.state === 'loggedIn' || p.profiles.some((f) => f.isDefault && f.authMode === 'apiKey'))
}

/** D17: why a queued session has not launched yet (its status code while queued). */
const QUEUE_REASON: Record<string, string> = {
  waiting_subscription: 'Waiting for the subscription: another session of this provider is running',
  waiting_workspace: 'Waiting for the workspace: another run is writing in it',
  waiting_slot: 'Waiting for a free agent slot',
}

const FAILED_STATUS: Record<string, { icon: LucideIcon; label: string; tone: string }> = {
  auth_expired: { icon: AlertTriangle, label: 'Sign-in expired', tone: 'text-warning' },
  rate_limited: { icon: AlertTriangle, label: 'Rate limited', tone: 'text-warning' },
}

function SessionStatusBadge({ session }: { session: Session }) {
  const override = session.status === 'failed' && session.statusCode ? FAILED_STATUS[session.statusCode] : undefined
  const s = override ?? STATUS[session.status]
  const label = session.status === 'queued' && session.queuePosition ? `Queued #${session.queuePosition}` : s.label
  const why = session.status === 'queued' && session.statusCode ? QUEUE_REASON[session.statusCode] : undefined
  const spin = !override && STATUS[session.status].spin
  return (
    <span title={why} className={`inline-flex items-center gap-1 rounded-badge border border-border px-1.5 py-px text-[12px] ${s.tone}`}>
      <s.icon aria-hidden="true" className={`size-3.5 ${spin ? 'animate-spin motion-reduce:animate-none' : ''}`} />
      <span>{label}</span>
      {why && <span className="sr-only">. {why}</span>}
    </span>
  )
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
  const [text, setText] = useState('')
  const [proposal, setProposal] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [loginNotice, setLoginNotice] = useState<{ sessionId: string; text: string } | null>(null)
  const scroller = useRef<HTMLDivElement>(null)
  const pinned = useRef(true)
  const providerLoadSeq = useRef(0)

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
          ...primary.filter(usable).map((p) => p.kind),
          ...extraList.filter((a) => a.readyForAsk).map((a) => a.kind),
        ])
        const firstReady = primary.find(usable)?.kind ?? extraList.find((a) => a.readyForAsk)?.kind ?? ''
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

  const inWorkflow = workflow !== null && workflow.column !== 'backlog'
  const stepRunning = inWorkflow && workflow.substate === 'running'
  // D17: one agent session per ticket. Ask steers a running Implement step; read-only steps (Explain, Plan, reviews) are left alone.
  const askBlocked = mode === 'ask' && stepRunning && workflow.column !== 'implement' && workflow.column !== 'testing'
  const rework = mode !== 'ask'

  const session = chat?.detail.session ?? null
  // Viewing an earlier session is read-only: messages always go to the ticket's latest session.
  const viewingOld = viewSessionId !== null && sessions.length > 0 && sessions[0]!.id !== viewSessionId
  const active = session !== null && isActive(session.status)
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

  const run = async (action: () => Promise<unknown>, fallback: string) => {
    setBusy(true)
    setError(null)

    try {
      await action()
      await reload()
      return true
    } catch (e) {
      setError(e instanceof ApiError ? e.message : fallback)
      return false
    } finally {
      setBusy(false)
    }
  }

  // D8: Ask (read-only) may only continue an ended Ask session — never resume an ended workflow write or review session.
  const canContinueAsk = session !== null && !active && session.mode === 'ask' && (provider === '' || provider === session.provider)

  const send = async (delivery: MessageDelivery) => {
    const value = text.trim()

    if (!value || busy || askBlocked || viewingOld) {
      return
    }

    if (rework) {
      const ok = await run(() => workflowAction(ticketId, mode, value), 'Could not send the change request.')

      if (ok) {
        setText('')
        setMode('ask')
        loadWorkflow()
      }

      return
    }

    const ok = await run(async () => {
      if (session && (active || canContinueAsk)) {
        await sendSessionMessage(session.id, value, delivery)
      } else {
        if (!provider) {
          throw new ApiError(400, 'Choose an agent first. Set one up in Settings → Providers.')
        }

        await startTicketSession(ticketId, { provider, mode: 'ask', text: value })
      }
    }, 'Could not send the message.')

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
      ? `The ${columnLabel(workflow!.column)} step is running. Ask when it finishes, or stop it in the Workflow tab.`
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
      <p className="flex items-center gap-2 p-3 text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Loading conversation…
      </p>
    )
  }

  const usableProviders = (providers ?? []).filter(usable)
  const readyAdditional = additional.filter((a) => a.readyForAsk)
  const blockedAdditional = additional.filter((a) => !a.readyForAsk && a.installed && a.blockedReason)
  const selectedAdditional = readyAdditional.find((a) => a.kind === provider) ?? null
  const selectableAskAgents: Array<{ kind: ProviderKind; label: string }> = [
    ...usableProviders.map((p) => ({ kind: p.kind, label: p.displayName })),
    ...readyAdditional.map((a) => ({ kind: a.kind, label: `${a.name} (Ask only)` })),
  ]
  // D5: use whichever quota report is fresher — the latest streamed event or the provider record updated via ProviderChanged.
  const liveQuota = chat?.detail.events.findLast((e) => e.type === 'quota')?.data.quota as ProviderQuota | undefined
  const savedQuota = session ? (providers?.find((p) => p.kind === session.provider)?.quota ?? null) : null
  const quota = liveQuota && savedQuota ? (savedQuota.updatedAt > liveQuota.updatedAt ? savedQuota : liveQuota) : (liveQuota ?? savedQuota)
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
      setError(e instanceof ApiError ? e.message : 'Could not open the login command.')
    } finally {
      setBusy(false)
    }
  }

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      {session && (
        <header className="flex flex-wrap items-center gap-2 border-b border-border px-3 py-2 text-[12px]">
          <SessionStatusBadge session={session} />
          <span className="text-muted-foreground">
            {PROVIDER_NAME[session.provider]}
            {session.model && <span className="font-mono"> · {session.model}</span>}
            <span> · {SESSION_MODE[session.mode] ?? session.mode}</span>
          </span>
          {quota && <QuotaMeter quota={quota} compact />}
          {sessions.length > 1 && (
            <label className="flex items-center gap-1 text-muted-foreground">
              <span className="sr-only">Session</span>
              <select
                value={viewSessionId ?? ''}
                onChange={(e) => setViewSessionId(e.target.value || null)}
                className="h-7 max-w-[260px] rounded-card border border-border bg-background px-1.5 text-[12px] text-foreground"
              >
                <option value="">Latest session</option>
                {sessions.map((s, i) => (
                  <option key={s.id} value={s.id}>
                    {sessionLabel(s, i, sessions.length)}
                  </option>
                ))}
              </select>
            </label>
          )}
          <div className="ml-auto flex gap-1">
            {canRelogin && (
              <button
                type="button"
                onClick={() => void relogin()}
                disabled={busy}
                className="inline-flex h-7 items-center gap-1.5 rounded-card bg-primary px-2.5 font-semibold text-primary-foreground disabled:opacity-50"
              >
                <LogIn aria-hidden="true" className="size-3.5" /> Re-login
              </button>
            )}
            {session.status === 'queued' && !viewingOld && (
              <button
                type="button"
                onClick={() => void run(() => runNextSession(session.id), 'Could not move the session forward.')}
                disabled={busy}
                className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 font-semibold hover:bg-muted disabled:opacity-50"
              >
                <ListStart aria-hidden="true" className="size-3.5" /> Run next
              </button>
            )}
            {running && !viewingOld && (
              <button
                type="button"
                onClick={() => void run(() => interruptSession(session.id), 'Could not interrupt.')}
                disabled={busy}
                className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 font-semibold hover:bg-muted disabled:opacity-50"
              >
                <Square aria-hidden="true" className="size-3.5" /> Interrupt
              </button>
            )}
            {active && !viewingOld && (
              <button
                type="button"
                onClick={() => void run(() => stopSession(session.id), 'Could not stop the session.')}
                disabled={busy}
                className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 font-semibold text-danger hover:bg-muted disabled:opacity-50"
              >
                <Power aria-hidden="true" className="size-3.5" /> End session
              </button>
            )}
          </div>
          {session.statusDetail && !active && (
            <p role="status" className="w-full text-muted-foreground">
              {session.statusDetail}
            </p>
          )}
          {loginNotice?.sessionId === session.id && (
            <p role="status" className="flex w-full items-center gap-1.5 text-success">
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
        className="min-h-0 flex-1 overflow-y-auto px-3 py-2"
      >
        {chat ? (
          <ChatTimeline
            detail={chat.detail}
            onApply={inWorkflow && !viewingOld && !running && workflow.allowedActions.includes('changeCode') ? setProposal : undefined}
            busy={busy}
            onDecide={(requestId, choice) => void run(() => resolveApproval(chat.detail.session.id, requestId, choice), 'Could not send your decision.')}
          />
        ) : (
          <div className="flex h-full flex-col items-center justify-center gap-1 p-6 text-center text-muted-foreground">
            <p className="text-[13px] font-semibold text-foreground">Ask the agent about this ticket</p>
            <p className="text-[12px]">Ask mode is read-only: the agent can read the repository and the ticket but cannot change files.</p>
          </div>
        )}
      </div>

      {proposal !== null && (
        <section role="alertdialog" aria-label="Confirm code change" className="flex flex-col gap-2 border-t border-border bg-surface p-3">
          <label className="flex flex-col gap-1">
            Review the request before starting a new implementation revision.
            <textarea rows={5} value={proposal} disabled={busy} onChange={(e) => setProposal(e.target.value)}
              className="rounded-card border border-input bg-background p-2" />
          </label>
          <div className="flex justify-end gap-2">
            <button type="button" disabled={busy} onClick={() => setProposal(null)} className="rounded-card border border-border px-2 py-1">Cancel</button>
            <button type="button" disabled={busy || !proposal.trim() || viewingOld || running || !workflow?.allowedActions.includes('changeCode')}
              className="rounded-card bg-primary px-3 py-1 text-primary-foreground disabled:opacity-50"
              onClick={async () => {
                if (await run(() => workflowAction(ticketId, 'changeCode', proposal.trim()), 'Could not apply the code change.')) {
                  setProposal(null)
                  loadWorkflow()
                }
              }}>Confirm code change</button>
          </div>
        </section>
      )}
      <form onSubmit={onSubmit} className="flex flex-col gap-2 border-t border-border p-3">
        {(loadError || error) && (
          <p role="alert" className="flex items-start gap-1 text-[12px] text-danger">
            <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" /> {error ?? loadError}
          </p>
        )}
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
          className="w-full resize-y rounded-card border border-border bg-background px-2 py-1.5 text-[13px] placeholder:text-muted-foreground focus-visible:outline-2 focus-visible:outline-ring"
        />
        <div className="flex flex-wrap items-center gap-2">
          {inWorkflow && (
            <label className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
              Mode
              <select
                value={mode}
                onChange={(e) => setMode(e.target.value as ChatMode)}
                className="h-7 rounded-card border border-border bg-background px-1.5 text-[12px] text-foreground"
              >
                <option value="ask">Ask (read-only)</option>
                <option value="changeCode">Change code</option>
                <option value="changeScope">Change scope</option>
              </select>
            </label>
          )}
          {!active && !rework && (
            <label className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
              Agent
              <select
                value={provider}
                onChange={(e) => setProvider(e.target.value as ProviderKind)}
                className="h-7 rounded-card border border-border bg-background px-1.5 text-[12px] text-foreground"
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
          {!active && !rework && selectedAdditional && (
            <span className="inline-flex items-center gap-1 text-[12px] text-warning">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Write mode — Blocked: {selectedAdditional.writeBlockedReason ?? 'The CLI cannot request host approval before executing tools.'}</span>
            </span>
          )}
          {!active && !rework && blockedAdditional.map((a) => (
            <span key={a.kind} className="inline-flex items-center gap-1 text-[12px] text-warning">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>
                {a.name} — Blocked: {a.blockedReason}
              </span>
            </span>
          ))}
          <span className="text-[12px] text-muted-foreground">{primaryHint ?? (inWorkflow ? 'Ctrl+Enter to send · Alt+M mode' : 'Ctrl+Enter to send')}</span>
          <div className="ml-auto flex gap-2">
            {running && !rework && session?.steering !== 'inject' && (
              <button
                type="button"
                onClick={() => void send('interrupt')}
                disabled={busy || text.trim().length === 0}
                title="Interrupt the current turn, then send"
                className="inline-flex h-8 items-center gap-1.5 rounded-card border border-border px-2.5 text-[13px] font-semibold hover:bg-muted disabled:opacity-50"
              >
                Stop &amp; send
              </button>
            )}
            <button
              type="submit"
              disabled={busy || askBlocked || viewingOld || text.trim().length === 0 || (!rework && !active && !canContinueAsk && !provider)}
              className="inline-flex h-8 items-center gap-1.5 rounded-card bg-primary px-3 text-[13px] font-semibold text-primary-foreground disabled:opacity-50"
            >
              {busy ? <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> : <Send aria-hidden="true" className="size-3.5" />}
              {primaryLabel}
            </button>
          </div>
        </div>
      </form>
    </div>
  )
}
