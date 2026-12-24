import {
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type RefObject,
} from 'react'
import { useVirtualizer } from '@tanstack/react-virtual'
import {
  ArrowDown,
  ArrowRightLeft,
  Brain,
  Check,
  ChevronRight,
  Code2,
  Copy,
  FileEdit,
  FileText,
  Loader2,
  Play,
  RotateCcw,
  Search,
  Sparkles,
  Terminal,
  Wrench,
  XCircle,
} from 'lucide-react'
import { plainMarkdown } from '../../lib/plainMarkdown'
import type { Realtime } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Markdown } from '../../shared/ui/Markdown'
import type { Session } from '../agents/sessionApi'
import type { TicketDetail } from '../jira/jiraApi'
import { LiveStepStream } from '../workflow/LiveExplainPanel'
import type { Workflow } from '../workflow/workflowApi'
import {
  buildDisplayTimeline,
  type AggregatableActionKind,
  type ChatDisplayEntry,
  type ChatReasoningEntry,
  type ChatTimelineEntry,
  type ChatToolEntry,
  type ChatToolGroupEntry,
} from './chatStreamModel'
import { StepRow } from './StepRow'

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
  workflowBusy: boolean
  isBacklogUnconfigured?: boolean
  composerRef?: RefObject<HTMLDivElement | null>
  onStartTicket?: () => void
  onOpenTab?: (tab: 'plan' | 'changes' | 'test') => void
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
        className="group flex w-full cursor-pointer items-center gap-2 rounded-md px-1.5 py-1 text-left text-meta text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
      >
        <span aria-hidden="true" className={`size-1.5 shrink-0 rounded-full ${dotClass}`} />
        <ToolIcon name={entry.name} actionKind={entry.actionType.kind} className="size-3.5 shrink-0 text-muted-foreground" />
        <span className="min-w-0 flex-1 truncate font-mono text-code" title={entry.summary}>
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
        <div className="mt-1 ml-5 flex flex-col gap-2 rounded-md border border-border bg-surface p-2.5 text-meta">
          {inputText && (
            <div className="flex flex-col gap-1">
              <span className="font-semibold text-muted-foreground">Input</span>
              <pre className="max-h-48 overflow-auto whitespace-pre-wrap break-words font-mono text-code text-foreground">
                {inputText}
              </pre>
            </div>
          )}
          {outputText && (
            <div className="flex flex-col gap-1">
              <span className="font-semibold text-muted-foreground">Output</span>
              <pre className="max-h-60 overflow-auto whitespace-pre-wrap break-words font-mono text-code text-foreground">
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
        className="group flex w-full cursor-pointer items-center gap-2 rounded-md px-1.5 py-1 text-left text-meta text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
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
        className="group flex w-full cursor-pointer items-center gap-2 rounded-md px-1.5 py-1 text-left text-meta text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
      >
        <span
          aria-hidden="true"
          className={`size-1.5 shrink-0 rounded-full ${
            entry.streaming ? 'bg-running animate-pulse motion-reduce:animate-none' : 'bg-subtle-foreground'
          }`}
        />
        <Brain aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
        <span className="shrink-0 font-medium">{entry.streaming ? 'Thinking…' : 'Thought'}</span>
        {preview && <span className="min-w-0 flex-1 truncate text-meta text-muted-foreground">{preview}</span>}
        <ChevronRight
          aria-hidden="true"
          className={`size-3.5 shrink-0 opacity-60 transition-transform duration-150 group-hover:opacity-100 ${
            expanded ? 'rotate-90' : ''
          }`}
        />
      </button>

      {expanded && (
        <div className="mt-1 ml-5 rounded-md border border-border bg-surface p-2.5 text-meta text-muted-foreground">
          <Markdown text={entry.text} className="text-meta" />
        </div>
      )}
    </div>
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
      <div className="text-body text-foreground">
        <Markdown text={text} className="text-body" />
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
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md px-2 text-meta transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <Terminal aria-hidden="true" className="size-3.5" />
              <span>Open in terminal</span>
            </button>
          )}

          {isAskSession && onPromoteAskToCode && (
            <button
              type="button"
              onClick={() => onPromoteAskToCode(text)}
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md px-2 text-meta font-medium text-primary transition-colors duration-150 hover:bg-primary/10"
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

  if (entry.kind === 'step') {
    return 72
  }

  return 56
}

/**
 * Pure-canvas message & workflow stream (`#FFFFFF`, `max-w-[768px]`).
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
  workflowBusy,
  isBacklogUnconfigured: isBacklogUnconfiguredProp,
  composerRef,
  onStartTicket,
  onOpenTab,
  onRetryPrompt,
  onOpenInTerminal,
  onPromoteAskToCode,
  onQuickPrompt,
}: ChatStreamProps) {
  const scrollRef = useRef<HTMLDivElement>(null)
  const contentRef = useRef<HTMLDivElement>(null)
  const stuckToBottomRef = useRef(true)
  const lastScrollTopRef = useRef(0)
  const lastSizeRef = useRef({ scrollHeight: 0, clientHeight: 0 })
  const accordionAnchorUntilRef = useRef(0)
  const prevComposerHeightRef = useRef<number | null>(null)
  const [jumpState, setJumpState] = useState<{ ticketId: string; visible: boolean }>({
    ticketId,
    visible: false,
  })
  const showJumpToBottom = jumpState.ticketId === ticketId && jumpState.visible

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
      // A caption marks what the user told the workflow; the answer below it belongs to the last chat message.
      if (entry.kind === 'user' && !entry.caption) {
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
  const virtualizerRef = useRef(virtualizer)

  // At the bottom the lock owns the position, so the virtualizer must not correct it when older rows are measured.
  const setStuckToBottom = useCallback((stuck: boolean) => {
    stuckToBottomRef.current = stuck
    virtualizerRef.current.shouldAdjustScrollPositionOnItemSizeChange = stuck ? () => false : undefined
  }, [])

  useLayoutEffect(() => {
    setStuckToBottom(true)
    lastScrollTopRef.current = 0
  }, [ticketId, setStuckToBottom])

  const pinToBottom = useCallback((el: HTMLElement) => {
    el.scrollTop = el.scrollHeight
    lastScrollTopRef.current = el.scrollTop
    lastSizeRef.current = { scrollHeight: el.scrollHeight, clientHeight: el.clientHeight }
  }, [])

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
    const lastSize = lastSizeRef.current
    lastSizeRef.current = { scrollHeight: el.scrollHeight, clientHeight: el.clientHeight }

    // Shorter content or a taller pane moves the scroll position up on its own; only the user releases the lock.
    if (distanceFromBottom <= UPWARD_SCROLL_RELEASE_PX) {
      setStuckToBottom(true)
      setJumpState({ ticketId, visible: false })
      return
    }

    if (stuckToBottomRef.current && (el.scrollHeight < lastSize.scrollHeight || el.clientHeight > lastSize.clientHeight)) {
      pinToBottom(el)
      return
    }

    if (deltaUp > UPWARD_SCROLL_RELEASE_PX || (deltaUp > 0 && distanceFromBottom > BOTTOM_LOCK_THRESHOLD_PX)) {
      setStuckToBottom(false)
      setJumpState({ ticketId, visible: true })
      return
    }

    if (distanceFromBottom <= BOTTOM_LOCK_THRESHOLD_PX) {
      setStuckToBottom(true)
      setJumpState({ ticketId, visible: false })
    } else if (!stuckToBottomRef.current) {
      setJumpState({ ticketId, visible: true })
    }
  }, [ticketId, pinToBottom, setStuckToBottom])

  const handleJumpToBottom = useCallback(() => {
    const el = scrollRef.current
    setStuckToBottom(true)
    setJumpState({ ticketId, visible: false })

    if (el) {
      pinToBottom(el)
    }
  }, [ticketId, pinToBottom, setStuckToBottom])

  // useLayoutEffect bottom-lock: stays pinned during live streaming unless user scrolled up > 5px or toggled an accordion within 250ms.
  useLayoutEffect(() => {
    const el = scrollRef.current

    if (!el || !stuckToBottomRef.current || Date.now() < accordionAnchorUntilRef.current) {
      return
    }

    pinToBottom(el)
  }, [displayTimeline, pinToBottom, workflow?.column, workflow?.substate])

  // Live step output and the action area above the composer also change the height; keep the newest line in view.
  useEffect(() => {
    const el = scrollRef.current
    const content = contentRef.current

    if (!el || !content || typeof ResizeObserver === 'undefined') {
      return undefined
    }

    const observer = new ResizeObserver(() => {
      if (stuckToBottomRef.current && Date.now() >= accordionAnchorUntilRef.current) {
        pinToBottom(el)
      }
    })
    observer.observe(el)
    observer.observe(content)
    return () => observer.disconnect()
  }, [pinToBottom])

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
        pinToBottom(scrollEl)
        return
      }

      scrollEl.scrollTop += delta
      lastScrollTopRef.current = scrollEl.scrollTop
    })

    observer.observe(composerEl)
    return () => observer.disconnect()
  }, [composerRef, pinToBottom])

  const isBacklogUnconfigured =
    isBacklogUnconfiguredProp !== undefined
      ? isBacklogUnconfiguredProp
      : (!workflow || workflow.column === 'backlog') && !workflow?.branch
  const hasWorkflowRunning = Boolean(workflow && workflow.substate === 'running')
  const isEmpty =
    displayTimeline.length === 0 &&
    !hasWorkflowRunning

  const renderEntry = (entry: ChatDisplayEntry, absoluteIndex: number) => {
    if (entry.kind === 'user') {
      return (
        <div key={entry.id} className="flex flex-col items-end gap-1">
          {entry.caption && <p className="text-ui text-muted-foreground">{entry.caption}</p>}
          <div className="max-w-[85%] rounded-2xl bg-muted px-4 py-2.5 text-ui leading-relaxed whitespace-pre-wrap text-foreground">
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

    if (entry.kind === 'step') {
      return <StepRow key={entry.id} entry={entry} onOpenTab={onOpenTab} onToggleAccordion={handleToggleAccordion} />
    }

    if (entry.kind === 'notice') {
      return (
        <div key={entry.id} role="note" className="flex items-center gap-3 text-ui text-muted-foreground">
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
        className="flex items-start gap-2 rounded-lg border border-danger/35 bg-danger/5 px-3.5 py-2.5 text-ui text-danger"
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
        <div ref={contentRef} className="mx-auto flex w-full max-w-[768px] flex-col gap-4 px-5 py-5">
          {/* Keep ticket brief header visible whenever there are no chat turns yet so there is never a dead void */}
          {displayTimeline.length === 0 && ticket && !isBacklogUnconfigured && (
            <header
              data-testid="chat-ticket-brief-header"
              className="flex flex-col gap-1.5 border-b border-border/70 pb-3.5"
            >
              <div className="flex items-center gap-2 text-meta text-muted-foreground">
                <span className="font-mono font-medium text-foreground">{ticket.issueKey}</span>
                {ticket.jiraStatus && <span>· {ticket.jiraStatus}</span>}
              </div>
              <h3 className="text-title font-semibold tracking-[-0.015em] text-foreground">{ticket.title}</h3>
              {ticket.description?.trim() && (
                <p className="line-clamp-3 text-body text-muted-foreground">
                  {plainMarkdown(ticket.description)}
                </p>
              )}
            </header>
          )}

          {/* Backlog unconfigured start prompt */}
          {isBacklogUnconfigured && (
            <Card as="section" padding="md" aria-label="Start ticket" className="flex flex-col gap-2.5 bg-surface">
              <div className="flex items-start justify-between gap-3">
                <div className="flex flex-col gap-1">
                  <h3 className="text-ui font-semibold text-foreground">
                    {ticket ? `${ticket.issueKey} — ${ticket.title}` : 'Unconfigured ticket'}
                  </h3>
                  <p className="text-ui text-muted-foreground">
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

          {/* Virtualized older timeline rows */}
          {virtualizedEntries.length > 0 && (
            <div
              className="relative -mb-4 w-full"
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

          {/* The running step comes after the history, where the newest line is */}
          {workflow &&
            workflow.substate === 'running' &&
            (workflow.column === 'testing' ? (
              <div
                role="status"
                className="flex items-center gap-2 rounded-lg border border-running/35 bg-surface px-3.5 py-2.5 text-ui text-foreground"
              >
                <Loader2
                  aria-hidden="true"
                  className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none"
                />
                <span className="font-medium">Testing running</span>
                {workflow.waitingDetail && (
                  <span className="text-meta text-muted-foreground">· {workflow.waitingDetail}</span>
                )}
              </div>
            ) : (
              <LiveStepStream ticketId={ticketId} workflow={workflow} realtime={realtime} />
            ))}

          {/* Calm empty-stream conversation starters */}
          {isEmpty && !isBacklogUnconfigured && (
            <div className="flex flex-col items-start gap-3 py-4">
              <div className="flex items-center gap-2 text-ui text-muted-foreground">
                <Sparkles aria-hidden="true" className="size-4 text-primary" />
                <span>Ready to work on {ticket?.issueKey ?? 'this ticket'}</span>
              </div>
              <p className="max-w-lg text-ui leading-relaxed text-muted-foreground">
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
                      className="inline-flex cursor-pointer items-center rounded-md border border-border bg-surface px-3 py-1.5 text-meta text-foreground transition-colors duration-150 hover:bg-muted"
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
            className="pointer-events-auto inline-flex h-8 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-meta font-medium text-foreground shadow-card-drag transition-colors duration-150 hover:bg-muted"
          >
            <ArrowDown aria-hidden="true" className="size-3.5" />
            <span>Jump to bottom</span>
          </button>
        </div>
      )}
    </div>
  )
}
