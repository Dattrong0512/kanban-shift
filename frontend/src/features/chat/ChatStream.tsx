import {
  useCallback,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type RefObject,
} from 'react'
import { useVirtualizer } from '@tanstack/react-virtual'
import {
  AlertTriangle,
  ArrowDown,
  ArrowRight,
  ArrowRightLeft,
  Brain,
  Check,
  CheckCircle2,
  ChevronRight,
  Code2,
  Copy,
  FileEdit,
  FileText,
  Hand,
  Loader2,
  LogIn,
  Play,
  RotateCcw,
  Search,
  Sparkles,
  Terminal,
  Wrench,
  X,
  XCircle,
} from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { useTabReturnRefresh } from '../../lib/useTabReturnRefresh'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Markdown } from '../../shared/ui/Markdown'
import type { ApprovalChoice, PendingApproval, Session } from '../agents/sessionApi'
import type { TicketDetail } from '../jira/jiraApi'
import { openProviderLogin, refreshProvider, type ProviderKind } from '../providers/providerApi'
import { AcEditor } from '../workflow/AcEditor'
import { ApprovalCard } from '../workflow/ApprovalCard'
import { LiveStepStream } from '../workflow/LiveExplainPanel'
import { ReviewQuestions } from '../workflow/ReviewQuestions'
import { columnLabel, type ReviewAnswer, type Workflow } from '../workflow/workflowApi'
import {
  buildDisplayTimeline,
  type AggregatableActionKind,
  type ChatDisplayEntry,
  type ChatReasoningEntry,
  type ChatTimelineEntry,
  type ChatToolEntry,
  type ChatToolGroupEntry,
} from './chatStreamModel'

const IDLE_TAIL_ROWS = 8
const STREAMING_TAIL_ROWS = 24
const UPWARD_SCROLL_RELEASE_PX = 5
const BOTTOM_LOCK_THRESHOLD_PX = 24
const ACCORDION_ANCHOR_FREEZE_MS = 250

export interface ChatStreamProps {
  ticketId: string
  ticket: TicketDetail | null
  workflow: Workflow | null
  realtime: Realtime | null
  session: Session | null
  timeline: readonly ChatTimelineEntry[]
  pendingApprovals: ReadonlyArray<{ sessionId: string; approval: PendingApproval }>
  approvalBusyId: string | null
  approvalError: string | null
  workflowBusy: boolean
  streamError: string | null
  autoSwitchNotice?: string | null
  isBacklogUnconfigured?: boolean
  composerRef?: RefObject<HTMLDivElement | null>
  onMoveToPlan?: () => void
  onStartTicket?: () => void
  onDismissAutoSwitchNotice?: () => void
  onRunWorkflowAction?: (action: 'approveImplementation' | 'continue' | 'runStep' | 'runTests' | 'retry') => void
  onConfirmAc?: (items: string[]) => Promise<boolean>
  onAnswerReview?: (answers: ReviewAnswer[]) => Promise<boolean>
  onResolveApproval?: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
  onRetryPrompt?: (prompt: string) => void
  onOpenInTerminal?: () => void
  onPromoteAskToCode?: (assistantText: string) => void
  onQuickPrompt?: (prompt: string) => void
}

function ToolIcon({ name, actionKind, className }: { name: string; actionKind?: string; className?: string }) {
  if (actionKind === 'commandRun') {
    return <Terminal aria-hidden="true" className={className} />
  }

  if (actionKind === 'fileRead') {
    return <FileText aria-hidden="true" className={className} />
  }

  if (actionKind === 'fileEdit') {
    return <FileEdit aria-hidden="true" className={className} />
  }

  if (actionKind === 'search') {
    return <Search aria-hidden="true" className={className} />
  }

  const lower = name.toLowerCase()

  if (lower.includes('bash') || lower.includes('shell') || lower.includes('exec') || lower.includes('command')) {
    return <Terminal aria-hidden="true" className={className} />
  }

  if (lower.includes('read') || lower.includes('cat') || lower.includes('view')) {
    return <FileText aria-hidden="true" className={className} />
  }

  if (lower.includes('edit') || lower.includes('write') || lower.includes('patch') || lower.includes('replace')) {
    return <FileEdit aria-hidden="true" className={className} />
  }

  if (lower.includes('grep') || lower.includes('glob') || lower.includes('search') || lower.includes('find')) {
    return <Search aria-hidden="true" className={className} />
  }

  return <Wrench aria-hidden="true" className={className} />
}

function GroupActionIcon({ actionKind, className }: { actionKind: AggregatableActionKind; className?: string }) {
  if (actionKind === 'fileRead') {
    return <FileText aria-hidden="true" className={className} />
  }

  if (actionKind === 'search') {
    return <Search aria-hidden="true" className={className} />
  }

  return <Terminal aria-hidden="true" className={className} />
}

function formatDetailBlock(value: unknown): string {
  if (value === null || value === undefined) {
    return ''
  }

  if (typeof value === 'string') {
    return value
  }

  try {
    return JSON.stringify(value, null, 2)
  } catch {
    return String(value)
  }
}

function ToolCallRow({ entry, onToggleAccordion }: { entry: ChatToolEntry; onToggleAccordion?: () => void }) {
  const [expanded, setExpanded] = useState(false)
  const dotClass =
    entry.status === 'error'
      ? 'bg-danger'
      : entry.status === 'running'
        ? 'bg-running animate-pulse motion-reduce:animate-none'
        : 'bg-success'
  const statusLabel =
    entry.status === 'error' ? 'Failed' : entry.status === 'running' ? 'Running' : 'Completed'

  const inputText = formatDetailBlock(entry.input)
  const outputText = formatDetailBlock(entry.output)
  const hasDetails = inputText.length > 0 || outputText.length > 0

  return (
    <div className="flex flex-col">
      <button
        type="button"
        aria-expanded={expanded}
        onClick={() => {
          onToggleAccordion?.()
          setExpanded((prev) => !prev)
        }}
        className="group flex w-full cursor-pointer items-center gap-2 rounded-md px-1.5 py-1 text-left text-[12.5px] text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
      >
        <span aria-hidden="true" className={`size-1.5 shrink-0 rounded-full ${dotClass}`} />
        <ToolIcon name={entry.name} actionKind={entry.actionType.kind} className="size-3.5 shrink-0 text-muted-foreground" />
        <span className="min-w-0 flex-1 truncate font-mono text-[12.5px]" title={entry.summary}>
          {entry.summary}
        </span>
        <span className="sr-only">{statusLabel}</span>
        {hasDetails && (
          <ChevronRight
            aria-hidden="true"
            className={`size-3.5 shrink-0 opacity-60 transition-transform duration-150 group-hover:opacity-100 ${
              expanded ? 'rotate-90' : ''
            }`}
          />
        )}
      </button>

      {expanded && hasDetails && (
        <div className="mt-1 ml-5 flex flex-col gap-2 rounded-md border border-border bg-surface p-2.5 text-[12px]">
          {inputText && (
            <div className="flex flex-col gap-1">
              <span className="font-semibold text-muted-foreground">Input</span>
              <pre className="max-h-48 overflow-auto whitespace-pre-wrap break-words font-mono text-[12px] text-foreground">
                {inputText}
              </pre>
            </div>
          )}
          {outputText && (
            <div className="flex flex-col gap-1">
              <span className="font-semibold text-muted-foreground">Output</span>
              <pre className="max-h-60 overflow-auto whitespace-pre-wrap break-words font-mono text-[12px] text-foreground">
                {outputText}
              </pre>
            </div>
          )}
        </div>
      )}
    </div>
  )
}

function ToolGroupRow({
  entry,
  onToggleAccordion,
}: {
  entry: ChatToolGroupEntry
  onToggleAccordion?: () => void
}) {
  const [expanded, setExpanded] = useState(false)
  const dotClass =
    entry.status === 'error'
      ? 'bg-danger'
      : entry.status === 'running'
        ? 'bg-running animate-pulse motion-reduce:animate-none'
        : 'bg-success'
  const statusLabel =
    entry.status === 'error' ? 'Failed' : entry.status === 'running' ? 'Running' : 'Completed'

  return (
    <div className="flex flex-col">
      <button
        type="button"
        aria-expanded={expanded}
        onClick={() => {
          onToggleAccordion?.()
          setExpanded((prev) => !prev)
        }}
        className="group flex w-full cursor-pointer items-center gap-2 rounded-md px-1.5 py-1 text-left text-[12.5px] text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
      >
        <span aria-hidden="true" className={`size-1.5 shrink-0 rounded-full ${dotClass}`} />
        <GroupActionIcon actionKind={entry.actionKind} className="size-3.5 shrink-0 text-muted-foreground" />
        <span className="min-w-0 flex-1 truncate font-medium text-foreground/85">{entry.label}</span>
        <span className="sr-only">{statusLabel}</span>
        <ChevronRight
          aria-hidden="true"
          className={`size-3.5 shrink-0 opacity-60 transition-transform duration-150 group-hover:opacity-100 ${
            expanded ? 'rotate-90' : ''
          }`}
        />
      </button>

      {expanded && (
        <div className="mt-0.5 ml-4 flex flex-col gap-0.5 border-l border-border pl-2">
          {entry.items.map((child) => (
            <ToolCallRow key={child.id} entry={child} onToggleAccordion={onToggleAccordion} />
          ))}
        </div>
      )}
    </div>
  )
}

function ReasoningRow({
  entry,
  onToggleAccordion,
}: {
  entry: ChatReasoningEntry & { isPreviousTurn: boolean }
  onToggleAccordion?: () => void
}) {
  const [expanded, setExpanded] = useState(false)
  const preview = entry.text.trim().split(/\r?\n/)[0] ?? ''

  return (
    <div className="flex flex-col">
      <button
        type="button"
        aria-expanded={expanded}
        data-previous-turn={entry.isPreviousTurn ? 'true' : 'false'}
        onClick={() => {
          onToggleAccordion?.()
          setExpanded((prev) => !prev)
        }}
        className="group flex w-full cursor-pointer items-center gap-2 rounded-md px-1.5 py-1 text-left text-[12.5px] text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
      >
        <span
          aria-hidden="true"
          className={`size-1.5 shrink-0 rounded-full ${
            entry.streaming ? 'bg-running animate-pulse motion-reduce:animate-none' : 'bg-subtle-foreground'
          }`}
        />
        <Brain aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
        <span className="shrink-0 font-medium">{entry.streaming ? 'Thinking…' : 'Thought'}</span>
        {preview && <span className="min-w-0 flex-1 truncate text-[12px] text-muted-foreground">{preview}</span>}
        <ChevronRight
          aria-hidden="true"
          className={`size-3.5 shrink-0 opacity-60 transition-transform duration-150 group-hover:opacity-100 ${
            expanded ? 'rotate-90' : ''
          }`}
        />
      </button>

      {expanded && (
        <div className="mt-1 ml-5 rounded-md border border-border bg-surface p-2.5 text-[12.5px] text-muted-foreground">
          <Markdown text={entry.text} className="text-[12.5px]" />
        </div>
      )}
    </div>
  )
}

function AuthExpiredInlineCard({
  columnName,
  detail,
  provider,
  showRetry,
  workflowBusy,
  onRetry,
}: {
  columnName: string
  detail: string | null
  provider: ProviderKind
  showRetry: boolean
  workflowBusy: boolean
  onRetry?: () => void
}) {
  const [signingIn, setSigningIn] = useState(false)
  const [waiting, setWaiting] = useState(false)
  const [error, setError] = useState(false)

  const handleSignIn = async () => {
    setSigningIn(true)
    setError(false)

    try {
      await openProviderLogin(provider)
      setWaiting(true)
    } catch {
      setError(true)
    } finally {
      setSigningIn(false)
    }
  }

  useTabReturnRefresh(() => {
    void refreshProvider(provider)
      .then((status) => {
        if (status.auth.state === 'loggedIn') {
          setWaiting(false)
        }
      })
      .catch(() => setError(true))
  }, waiting)

  return (
    <section
      aria-label="Sign-in required"
      data-testid="auth-expired-card"
      className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4"
    >
      <div className="flex items-start gap-2.5">
        <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
        <div className="flex min-w-0 flex-1 flex-col gap-1">
          <h3 className="text-[13.5px] font-semibold text-foreground">{columnName} · Sign-in required</h3>
          <p className="text-[13px] leading-relaxed text-muted-foreground">
            {detail ?? 'Your provider sign-in session expired. Sign in again, then retry to continue this step.'}
          </p>
        </div>
      </div>

      <div className="flex flex-wrap items-center gap-2 pl-6">
        {provider === 'geminiCli' ? (
          <p className="text-[13px] text-muted-foreground">Sign in through Gemini CLI, then retry.</p>
        ) : (
          <Button
            variant="primary"
            disabled={signingIn}
            onClick={() => void handleSignIn()}
            className="h-8 rounded-md px-3.5 text-[13px]"
          >
            <LogIn aria-hidden="true" className="size-3.5" />
            <span>Sign in</span>
          </Button>
        )}

        {showRetry && onRetry && (
          <Button
            variant="secondary"
            disabled={workflowBusy}
            onClick={onRetry}
            className="h-8 rounded-md px-3 text-[13px]"
          >
            <RotateCcw aria-hidden="true" className="size-3.5" />
            <span>Retry</span>
          </Button>
        )}

        {error ? (
          <span role="alert" className="text-[12.5px] text-danger">
            Could not check sign-in. Check Settings → Providers.
          </span>
        ) : waiting ? (
          <span role="status" className="text-[12.5px] text-muted-foreground">
            Complete sign-in in the CLI window, then retry.
          </span>
        ) : null}
      </div>
    </section>
  )
}

function AssistantMessageBlock({
  text,
  streaming,
  isAskSession,
  precedingUserPrompt,
  onRetryPrompt,
  onOpenInTerminal,
  onPromoteAskToCode,
}: {
  text: string
  streaming: boolean
  isAskSession: boolean
  precedingUserPrompt: string | null
  onRetryPrompt?: (prompt: string) => void
  onOpenInTerminal?: () => void
  onPromoteAskToCode?: (assistantText: string) => void
}) {
  const [copied, setCopied] = useState(false)
  const copyTimerRef = useRef<number | null>(null)

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }
    }
  }, [])

  const handleCopy = () => {
    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(text).catch(() => undefined)
    }

    setCopied(true)

    if (copyTimerRef.current !== null) {
      window.clearTimeout(copyTimerRef.current)
    }

    copyTimerRef.current = window.setTimeout(() => {
      setCopied(false)
      copyTimerRef.current = null
    }, 1500)
  }

  return (
    <article className="flex flex-col gap-2">
      {/* Pure clean borderless Claude-style prose directly on --background */}
      <div className="text-[14.5px] leading-[1.65] text-foreground">
        <Markdown text={text} className="text-[14.5px] leading-[1.65]" />
        {streaming && (
          <span
            aria-label="Streaming response"
            className="ml-1 inline-block h-3.5 w-1.5 animate-pulse rounded-full bg-primary align-middle motion-reduce:animate-none"
          />
        )}
      </div>

      {!streaming && (
        <div className="flex flex-wrap items-center gap-1 text-muted-foreground">
          <button
            type="button"
            onClick={handleCopy}
            aria-label={copied ? 'Copied reply' : 'Copy reply'}
            title={copied ? 'Copied' : 'Copy'}
            className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 hover:bg-muted hover:text-foreground"
          >
            {copied ? (
              <Check aria-hidden="true" className="size-3.5 text-success" />
            ) : (
              <Copy aria-hidden="true" className="size-3.5" />
            )}
          </button>

          {precedingUserPrompt && onRetryPrompt && (
            <button
              type="button"
              onClick={() => onRetryPrompt(precedingUserPrompt)}
              aria-label="Retry prompt"
              title="Retry"
              className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <RotateCcw aria-hidden="true" className="size-3.5" />
            </button>
          )}

          {onOpenInTerminal && (
            <button
              type="button"
              onClick={onOpenInTerminal}
              aria-label="Open in terminal"
              title="Open in terminal"
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md px-2 text-[12px] transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <Terminal aria-hidden="true" className="size-3.5" />
              <span>Open in terminal</span>
            </button>
          )}

          {isAskSession && onPromoteAskToCode && (
            <button
              type="button"
              onClick={() => onPromoteAskToCode(text)}
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md px-2 text-[12px] font-medium text-primary transition-colors duration-150 hover:bg-primary/10"
            >
              <Code2 aria-hidden="true" className="size-3.5" />
              <span>Apply as code change</span>
            </button>
          )}
        </div>
      )}
    </article>
  )
}

function estimateRowHeight(entry: ChatDisplayEntry): number {
  if (entry.kind === 'tool' || entry.kind === 'toolGroup' || entry.kind === 'reasoning') {
    return 32
  }

  if (entry.kind === 'user') {
    return Math.min(200, Math.max(48, 36 + Math.ceil(entry.text.length / 60) * 22))
  }

  if (entry.kind === 'assistant') {
    return Math.min(480, Math.max(64, 40 + Math.ceil(entry.text.length / 72) * 24))
  }

  return 56
}

/**
 * Claude-Desktop / vibe-kanban pure-canvas message & workflow stream (`#FFFFFF`, `max-w-[768px]`).
 * Uses a hybrid virtualizer (older rows virtualized via @tanstack/react-virtual, last 8/24 rows unvirtualized
 * so streaming prose never jitters), useLayoutEffect bottom-lock with 5px upward release, 250ms accordion freeze,
 * composer ResizeObserver scrollTop compensation, consecutive tool grouping, and calm inline AuthExpired UX.
 */
export function ChatStream({
  ticketId,
  ticket,
  workflow,
  realtime,
  session,
  timeline,
  pendingApprovals,
  approvalBusyId,
  approvalError,
  workflowBusy,
  streamError,
  autoSwitchNotice = null,
  isBacklogUnconfigured: isBacklogUnconfiguredProp,
  composerRef,
  onMoveToPlan,
  onStartTicket,
  onDismissAutoSwitchNotice,
  onRunWorkflowAction,
  onConfirmAc,
  onAnswerReview,
  onResolveApproval,
  onRetryPrompt,
  onOpenInTerminal,
  onPromoteAskToCode,
  onQuickPrompt,
}: ChatStreamProps) {
  const scrollRef = useRef<HTMLDivElement>(null)
  const stuckToBottomRef = useRef(true)
  const lastScrollTopRef = useRef(0)
  const accordionAnchorUntilRef = useRef(0)
  const prevComposerHeightRef = useRef<number | null>(null)
  const [jumpState, setJumpState] = useState<{ ticketId: string; visible: boolean }>({
    ticketId,
    visible: false,
  })
  const showJumpToBottom = jumpState.ticketId === ticketId && jumpState.visible
  const acFormId = useId()
  const answerFormId = useId()

  useEffect(() => {
    stuckToBottomRef.current = true
    lastScrollTopRef.current = 0
  }, [ticketId])

  const displayTimeline = useMemo(() => buildDisplayTimeline(timeline), [timeline])
  const hasStreamingEntry = useMemo(
    () =>
      Boolean(
        session &&
          (session.status === 'queued' || session.status === 'starting' || session.status === 'running'),
      ) ||
      displayTimeline.some(
        (item) =>
          (item.kind === 'assistant' && item.streaming) ||
          (item.kind === 'reasoning' && item.streaming) ||
          (item.kind === 'tool' && item.status === 'running') ||
          (item.kind === 'toolGroup' && item.status === 'running'),
      ),
    [session, displayTimeline],
  )

  const tailCount = hasStreamingEntry ? STREAMING_TAIL_ROWS : IDLE_TAIL_ROWS
  const splitIndex = Math.max(0, displayTimeline.length - tailCount)
  const virtualizedEntries = useMemo(() => displayTimeline.slice(0, splitIndex), [displayTimeline, splitIndex])
  const tailEntries = useMemo(() => displayTimeline.slice(splitIndex), [displayTimeline, splitIndex])

  const precedingUserPrompts = useMemo(() => {
    const prompts: Array<string | null> = []
    let latestUser: string | null = null

    for (const entry of displayTimeline) {
      if (entry.kind === 'user') {
        latestUser = entry.text
      }

      prompts.push(latestUser)
    }

    return prompts
  }, [displayTimeline])

  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: virtualizedEntries.length,
    getScrollElement: () => scrollRef.current,
    estimateSize: (index) => {
      const item = virtualizedEntries[index]
      return item ? estimateRowHeight(item) : 48
    },
    overscan: 6,
    initialRect: { width: 720, height: 600 },
  })

  const handleToggleAccordion = useCallback(() => {
    accordionAnchorUntilRef.current = Date.now() + ACCORDION_ANCHOR_FREEZE_MS
  }, [])

  const handleScroll = useCallback(() => {
    const el = scrollRef.current

    if (!el) {
      return
    }

    const currentScrollTop = el.scrollTop
    const deltaUp = lastScrollTopRef.current - currentScrollTop
    lastScrollTopRef.current = currentScrollTop
    const distanceFromBottom = el.scrollHeight - currentScrollTop - el.clientHeight

    if (deltaUp > UPWARD_SCROLL_RELEASE_PX || (deltaUp > 0 && distanceFromBottom > BOTTOM_LOCK_THRESHOLD_PX)) {
      stuckToBottomRef.current = false
      setJumpState({ ticketId, visible: true })
      return
    }

    if (distanceFromBottom <= BOTTOM_LOCK_THRESHOLD_PX) {
      stuckToBottomRef.current = true
      setJumpState({ ticketId, visible: false })
    } else if (!stuckToBottomRef.current) {
      setJumpState({ ticketId, visible: true })
    }
  }, [ticketId])

  const handleJumpToBottom = useCallback(() => {
    const el = scrollRef.current
    stuckToBottomRef.current = true
    setJumpState({ ticketId, visible: false })

    if (el) {
      el.scrollTop = el.scrollHeight
      lastScrollTopRef.current = el.scrollTop
    }
  }, [ticketId])

  // useLayoutEffect bottom-lock: stays pinned during live streaming unless user scrolled up > 5px or toggled an accordion within 250ms.
  useLayoutEffect(() => {
    const el = scrollRef.current

    if (!el || !stuckToBottomRef.current || Date.now() < accordionAnchorUntilRef.current) {
      return
    }

    el.scrollTop = el.scrollHeight
    lastScrollTopRef.current = el.scrollTop
  }, [displayTimeline, pendingApprovals.length, workflow?.column, workflow?.substate, autoSwitchNotice, streamError])

  // Compensate scrollTop when composer grows/shrinks so chat content stays visually anchored.
  useEffect(() => {
    const composerEl = composerRef?.current

    if (!composerEl || typeof ResizeObserver === 'undefined') {
      return undefined
    }

    const readComposerHeight = (entry?: ResizeObserverEntry): number => {
      const borderBoxSize = entry?.borderBoxSize?.[0]?.blockSize

      if (typeof borderBoxSize === 'number' && Number.isFinite(borderBoxSize)) {
        return borderBoxSize
      }

      return composerEl.getBoundingClientRect().height
    }

    prevComposerHeightRef.current = readComposerHeight()
    const observer = new ResizeObserver((entries) => {
      const nextHeight = readComposerHeight(entries[0])

      if (!Number.isFinite(nextHeight)) {
        return
      }

      const prevHeight = prevComposerHeightRef.current
      prevComposerHeightRef.current = nextHeight

      if (prevHeight === null) {
        return
      }

      const delta = nextHeight - prevHeight
      const scrollEl = scrollRef.current

      if (!scrollEl || Math.abs(delta) < 1) {
        return
      }

      if (stuckToBottomRef.current) {
        scrollEl.scrollTop = scrollEl.scrollHeight
      } else {
        scrollEl.scrollTop += delta
      }

      lastScrollTopRef.current = scrollEl.scrollTop
    })

    observer.observe(composerEl)
    return () => observer.disconnect()
  }, [composerRef])

  const isBacklogUnconfigured =
    isBacklogUnconfiguredProp !== undefined
      ? isBacklogUnconfiguredProp
      : (!workflow || workflow.column === 'backlog') && !workflow?.branch
  const explainReady = Boolean(
    workflow &&
      workflow.column === 'explain' &&
      workflow.substate === 'idle' &&
      workflow.explain,
  )
  const allowedActions = Array.isArray(workflow?.allowedActions) ? workflow.allowedActions : []
  const reviews = Array.isArray(workflow?.reviews) ? workflow.reviews : []
  const canStartPlan = allowedActions.includes('startPlan')
  const pendingQuestions = reviews.find((r) => r.questions.length > 0 && !r.answers) ?? null
  const showConfirmAc = Boolean(allowedActions.includes('confirmAc') && workflow?.acceptanceCriteria && onConfirmAc)
  const showReviewQuestions = Boolean(allowedActions.includes('answer') && pendingQuestions && onAnswerReview)
  const showApproveImpl = Boolean(allowedActions.includes('approveImplementation') && onRunWorkflowAction)
  const showContinue = Boolean(allowedActions.includes('continue') && onRunWorkflowAction)
  const showRunTests = Boolean(
    workflow?.substate === 'awaitingUser' && allowedActions.includes('runTests') && onRunWorkflowAction,
  )
  const showRetry = Boolean(
    (workflow?.substate === 'blocked' || workflow?.substate === 'interrupted') &&
      allowedActions.includes('retry') &&
      onRunWorkflowAction,
  )
  const authProvider =
    workflow?.column === 'planReview' || workflow?.column === 'codeReview'
      ? (workflow.reviewProvider ?? workflow.codeProvider)
      : workflow?.codeProvider
  const isAuthExpiredBlocked = Boolean(
    workflow &&
      workflow.substate === 'blocked' &&
      workflow.reason === 'authExpired' &&
      !workflow.signInRestored &&
      authProvider,
  )

  const hasWorkflowRunning = Boolean(workflow && workflow.substate === 'running')
  const hasWorkflowAttention =
    !isAuthExpiredBlocked &&
    (showConfirmAc || showReviewQuestions || showApproveImpl || showContinue || showRunTests || showRetry)
  const isEmpty =
    displayTimeline.length === 0 &&
    !hasWorkflowRunning &&
    !explainReady &&
    pendingApprovals.length === 0 &&
    !isAuthExpiredBlocked &&
    !hasWorkflowAttention &&
    !autoSwitchNotice

  const renderEntry = (entry: ChatDisplayEntry, absoluteIndex: number) => {
    if (entry.kind === 'user') {
      return (
        <div key={entry.id} className="flex justify-end">
          <div className="max-w-[85%] rounded-2xl bg-muted px-4 py-2.5 text-[14px] leading-relaxed whitespace-pre-wrap text-foreground">
            {entry.text}
          </div>
        </div>
      )
    }

    if (entry.kind === 'assistant') {
      const promptForRetry = precedingUserPrompts[absoluteIndex] ?? null
      return (
        <AssistantMessageBlock
          key={entry.id}
          text={entry.text}
          streaming={entry.streaming}
          isAskSession={entry.sessionMode ? entry.sessionMode === 'ask' : session?.mode === 'ask'}
          precedingUserPrompt={promptForRetry}
          onRetryPrompt={onRetryPrompt}
          onOpenInTerminal={onOpenInTerminal}
          onPromoteAskToCode={onPromoteAskToCode}
        />
      )
    }

    if (entry.kind === 'tool') {
      return <ToolCallRow key={entry.id} entry={entry} onToggleAccordion={handleToggleAccordion} />
    }

    if (entry.kind === 'toolGroup') {
      return <ToolGroupRow key={entry.id} entry={entry} onToggleAccordion={handleToggleAccordion} />
    }

    if (entry.kind === 'reasoning') {
      return <ReasoningRow key={entry.id} entry={entry} onToggleAccordion={handleToggleAccordion} />
    }

    if (entry.kind === 'notice') {
      return (
        <div key={entry.id} role="note" className="flex items-center gap-3 text-[13px] text-muted-foreground">
          <span aria-hidden="true" className="h-px flex-1 bg-border" />
          <ArrowRightLeft aria-hidden="true" className="size-3.5 shrink-0" />
          <span>{entry.text}</span>
          <span aria-hidden="true" className="h-px flex-1 bg-border" />
        </div>
      )
    }

    return (
      <div
        key={entry.id}
        role="alert"
        className="flex items-start gap-2 rounded-lg border border-danger/35 bg-danger/5 px-3.5 py-2.5 text-[13px] text-danger"
      >
        <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
        <span>{entry.message}</span>
      </div>
    )
  }

  return (
    <div className="relative flex min-h-0 flex-1 flex-col bg-background">
      <div
        ref={scrollRef}
        onScroll={handleScroll}
        data-testid="chat-stream-scroll"
        className="min-h-0 flex-1 overflow-y-auto bg-background"
      >
        <div className="mx-auto flex w-full max-w-[768px] flex-col gap-4 px-5 py-5">
          {/* Keep ticket brief header visible whenever there are no chat turns yet so there is never a dead void */}
          {displayTimeline.length === 0 && ticket && !isBacklogUnconfigured && (
            <header
              data-testid="chat-ticket-brief-header"
              className="flex flex-col gap-1.5 border-b border-border/70 pb-3.5"
            >
              <div className="flex items-center gap-2 text-[12px] text-muted-foreground">
                <span className="font-mono font-medium text-foreground">{ticket.issueKey}</span>
                {ticket.jiraStatus && <span>· {ticket.jiraStatus}</span>}
              </div>
              <h3 className="text-[17px] font-semibold tracking-[-0.015em] text-foreground">{ticket.title}</h3>
              {ticket.description?.trim() && (
                <p className="line-clamp-2 text-[13px] leading-relaxed text-muted-foreground">
                  {ticket.description.trim()}
                </p>
              )}
            </header>
          )}

          {/* Backlog unconfigured start prompt */}
          {isBacklogUnconfigured && (
            <Card as="section" padding="md" aria-label="Start ticket" className="flex flex-col gap-2.5 bg-surface">
              <div className="flex items-start justify-between gap-3">
                <div className="flex flex-col gap-1">
                  <h3 className="text-[14px] font-semibold text-foreground">
                    {ticket ? `${ticket.issueKey} — ${ticket.title}` : 'Unconfigured ticket'}
                  </h3>
                  <p className="text-[13px] text-muted-foreground">
                    Start this ticket to create its workspace worktree, branch, and run Explain.
                  </p>
                </div>
                {onStartTicket && (
                  <Button variant="primary" disabled={workflowBusy} onClick={onStartTicket} className="shrink-0">
                    <Play aria-hidden="true" className="size-3.5" />
                    <span>Start ticket</span>
                  </Button>
                )}
              </div>
            </Card>
          )}

          {/* Single authoritative LiveStepStream for running structured workflow steps */}
          {workflow &&
            workflow.substate === 'running' &&
            (workflow.column === 'testing' ? (
              <div
                role="status"
                className="flex items-center gap-2 rounded-lg border border-running/35 bg-surface px-3.5 py-2.5 text-[13px] text-foreground"
              >
                <Loader2
                  aria-hidden="true"
                  className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none"
                />
                <span className="font-medium">Testing running</span>
                {workflow.waitingDetail && (
                  <span className="text-[12.5px] text-muted-foreground">· {workflow.waitingDetail}</span>
                )}
              </div>
            ) : (
              <LiveStepStream ticketId={ticketId} workflow={workflow} realtime={realtime} />
            ))}

          {/* D16 Explain Ready Banner with explicit Move to Plan CTA */}
          {explainReady && workflow?.explain && (
            <section
              aria-label="Explain ready"
              className="flex flex-col gap-3 rounded-lg border border-border bg-surface p-4"
            >
              <div className="flex flex-wrap items-center justify-between gap-2">
                <span className="inline-flex items-center gap-1.5 text-[13px] font-semibold text-foreground">
                  <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
                  <span>Explain ready</span>
                </span>
                {canStartPlan && onMoveToPlan && (
                  <Button
                    variant="primary"
                    disabled={workflowBusy}
                    onClick={onMoveToPlan}
                    className="h-8 gap-1.5 rounded-md px-3 text-[13px]"
                  >
                    <span>Move to Plan</span>
                    <ArrowRight aria-hidden="true" className="size-3.5" />
                  </Button>
                )}
              </div>

              <div className="text-[14px] leading-[1.6] text-foreground">
                <Markdown text={workflow.explain.summary} className="text-[14px]" />
              </div>

              {workflow.explain.questions.length > 0 && (
                <div className="flex flex-col gap-1 border-t border-border pt-2.5">
                  <p className="text-[12.5px] font-semibold text-muted-foreground">Open questions</p>
                  <ul className="list-disc space-y-1 pl-4 text-[13px] text-foreground">
                    {workflow.explain.questions.map((question) => (
                      <li key={question}>{question}</li>
                    ))}
                  </ul>
                </div>
              )}
            </section>
          )}

          {/* Inline Needs-Your-Input approval cards */}
          {pendingApprovals.map(({ sessionId: approvalSessionId, approval }) =>
            onResolveApproval ? (
              <ApprovalCard
                key={`${approvalSessionId}:${approval.requestId}`}
                sessionId={approvalSessionId}
                approval={approval}
                busy={workflowBusy || approvalBusyId === approval.requestId}
                error={approvalError}
                onDecide={onResolveApproval}
              />
            ) : null,
          )}

          {/* Calm AuthExpired card: Sign in is PRIMARY CTA, Retry is SECONDARY */}
          {isAuthExpiredBlocked && workflow && authProvider && (
            <AuthExpiredInlineCard
              columnName={columnLabel(workflow.column)}
              detail={workflow.detail}
              provider={authProvider}
              showRetry={showRetry}
              workflowBusy={workflowBusy}
              onRetry={onRunWorkflowAction ? () => onRunWorkflowAction('retry') : undefined}
            />
          )}

          {/* Other non-authExpired workflow attention cards */}
          {hasWorkflowAttention && workflow && (
            <Card
              as="section"
              padding="md"
              aria-label="Workflow attention"
              className="border-border bg-surface"
            >
              <div className="flex flex-col gap-2.5">
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="inline-flex items-center gap-1.5 text-[13px] font-semibold text-foreground">
                    {workflow.substate === 'blocked' ? (
                      <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-danger" />
                    ) : (
                      <Hand aria-hidden="true" className="size-4 shrink-0 text-warning" />
                    )}
                    <span>
                      {columnLabel(workflow.column)} · {workflow.substate === 'blocked' ? 'Blocked' : 'Needs your input'}
                    </span>
                  </span>

                  <div className="flex flex-wrap items-center gap-1.5">
                    {showApproveImpl && (
                      <Button
                        variant="primary"
                        disabled={workflowBusy}
                        onClick={() => onRunWorkflowAction?.('approveImplementation')}
                        className="h-8 rounded-md px-3 text-[12.5px]"
                      >
                        Approve &amp; Implement
                      </Button>
                    )}
                    {showContinue && (
                      <Button
                        variant="primary"
                        disabled={workflowBusy}
                        onClick={() => onRunWorkflowAction?.('continue')}
                        className="h-8 rounded-md px-3 text-[12.5px]"
                      >
                        Continue
                      </Button>
                    )}
                    {showRunTests && (
                      <Button
                        variant="primary"
                        disabled={workflowBusy}
                        onClick={() => onRunWorkflowAction?.('runTests')}
                        className="h-8 rounded-md px-3 text-[12.5px]"
                      >
                        Run tests
                      </Button>
                    )}
                    {showRetry && (
                      <Button
                        variant="primary"
                        disabled={workflowBusy}
                        onClick={() => onRunWorkflowAction?.('retry')}
                        className="h-8 rounded-md px-3 text-[12.5px]"
                      >
                        <RotateCcw aria-hidden="true" className="size-3.5" />
                        <span>Retry</span>
                      </Button>
                    )}
                  </div>
                </div>

                {workflow.detail && <p className="text-[13px] text-muted-foreground">{workflow.detail}</p>}

                {showConfirmAc && workflow.acceptanceCriteria && onConfirmAc && (
                  <AcEditor
                    key={workflow.acceptanceCriteria.ticketVersion}
                    formId={acFormId}
                    primarySubmit
                    initial={workflow.acceptanceCriteria.items.map((a) => a.text)}
                    busy={workflowBusy}
                    onConfirm={onConfirmAc}
                  />
                )}

                {showReviewQuestions && pendingQuestions && onAnswerReview && (
                  <ReviewQuestions
                    key={pendingQuestions.id}
                    formId={answerFormId}
                    primarySubmit
                    review={pendingQuestions}
                    busy={workflowBusy}
                    onAnswer={onAnswerReview}
                  />
                )}
              </div>
            </Card>
          )}

          {/* Virtualized older timeline rows */}
          {virtualizedEntries.length > 0 && (
            <div
              className="relative w-full"
              style={{ height: `${virtualizer.getTotalSize()}px` }}
            >
              {virtualizer.getVirtualItems().map((virtualRow) => {
                const entry = virtualizedEntries[virtualRow.index]

                if (!entry) {
                  return null
                }

                return (
                  <div
                    key={entry.id}
                    data-index={virtualRow.index}
                    ref={virtualizer.measureElement}
                    className="absolute top-0 left-0 w-full pb-4"
                    style={{ transform: `translateY(${virtualRow.start}px)` }}
                  >
                    {renderEntry(entry, virtualRow.index)}
                  </div>
                )
              })}
            </div>
          )}

          {/* Unvirtualized tail rows (8 idle / 24 streaming) so streaming prose never jitters */}
          {tailEntries.map((entry, idx) => renderEntry(entry, splitIndex + idx))}

          {autoSwitchNotice && (
            <div
              role="status"
              data-testid="chat-auto-switch-notice"
              className="flex items-start gap-2 rounded-lg border border-border bg-surface px-3.5 py-2.5 text-[13px] text-foreground"
            >
              <ArrowRightLeft aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-primary" />
              <span className="min-w-0 flex-1">{autoSwitchNotice}</span>
              {onDismissAutoSwitchNotice && (
                <button
                  type="button"
                  aria-label="Dismiss model switch notice"
                  onClick={onDismissAutoSwitchNotice}
                  className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
                >
                  <X aria-hidden="true" className="size-3.5" />
                </button>
              )}
            </div>
          )}

          {streamError && (
            <div
              role="alert"
              className="flex items-start gap-2 rounded-lg border border-danger/35 bg-danger/5 px-3.5 py-2.5 text-[13px] text-danger"
            >
              <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span>{streamError}</span>
            </div>
          )}

          {/* Calm empty-stream conversation starters */}
          {isEmpty && !isBacklogUnconfigured && (
            <div className="flex flex-col items-start gap-3 py-4">
              <div className="flex items-center gap-2 text-[13px] text-muted-foreground">
                <Sparkles aria-hidden="true" className="size-4 text-primary" />
                <span>Ready to work on {ticket?.issueKey ?? 'this ticket'}</span>
              </div>
              <p className="max-w-lg text-[13.5px] leading-relaxed text-muted-foreground">
                Send a message below to steer the agent in structured chat, or inspect workspace changes on the right.
              </p>
              {onQuickPrompt && (
                <div className="mt-1 flex flex-wrap gap-2">
                  {[
                    'Summarize the relevant files for this ticket',
                    'Review the current workspace changes',
                    'Run checks and explain any failures',
                  ].map((suggestion) => (
                    <button
                      key={suggestion}
                      type="button"
                      onClick={() => onQuickPrompt(suggestion)}
                      className="inline-flex cursor-pointer items-center rounded-md border border-border bg-surface px-3 py-1.5 text-[12.5px] text-foreground transition-colors duration-150 hover:bg-muted"
                    >
                      {suggestion}
                    </button>
                  ))}
                </div>
              )}
            </div>
          )}
        </div>
      </div>

      {showJumpToBottom && (
        <div className="pointer-events-none absolute inset-x-0 bottom-3 z-20 flex justify-center">
          <button
            type="button"
            onClick={handleJumpToBottom}
            aria-label="Jump to bottom"
            className="pointer-events-auto inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[12.5px] font-medium text-foreground shadow-card-drag transition-colors duration-150 hover:bg-muted"
          >
            <ArrowDown aria-hidden="true" className="size-3.5" />
            <span>Jump to bottom</span>
          </button>
        </div>
      )}
    </div>
  )
}
