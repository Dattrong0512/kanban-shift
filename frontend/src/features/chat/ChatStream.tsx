import { useEffect, useId, useMemo, useRef, useState } from 'react'
import {
  AlertTriangle,
  ArrowRight,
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
  Play,
  RotateCcw,
  Search,
  Sparkles,
  Terminal,
  Wrench,
  XCircle,
} from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Markdown } from '../../shared/ui/Markdown'
import type { ApprovalChoice, PendingApproval, Session } from '../agents/sessionApi'
import type { TicketDetail } from '../jira/jiraApi'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { AcEditor } from '../workflow/AcEditor'
import { ApprovalCard } from '../workflow/ApprovalCard'
import { LiveStepStream } from '../workflow/LiveExplainPanel'
import { ReviewQuestions } from '../workflow/ReviewQuestions'
import { columnLabel, type ReviewAnswer, type Workflow } from '../workflow/workflowApi'
import type { ChatReasoningEntry, ChatTimelineEntry, ChatToolEntry } from './chatStreamModel'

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
  onMoveToPlan?: () => void
  onStartTicket?: () => void
  onRunWorkflowAction?: (action: 'approveImplementation' | 'continue' | 'runStep' | 'runTests' | 'retry') => void
  onConfirmAc?: (items: string[]) => Promise<boolean>
  onAnswerReview?: (answers: ReviewAnswer[]) => Promise<boolean>
  onResolveApproval?: (sessionId: string, requestId: string, choice: ApprovalChoice) => void | Promise<void>
  onRetryPrompt?: (prompt: string) => void
  onOpenInTerminal?: () => void
  onPromoteAskToCode?: (assistantText: string) => void
  onQuickPrompt?: (prompt: string) => void
}

function ToolIcon({ name, className }: { name: string; className?: string }) {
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

function ToolCallRow({ entry }: { entry: ChatToolEntry }) {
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
        onClick={() => setExpanded((prev) => !prev)}
        className="group flex w-full cursor-pointer items-center gap-2 rounded-[8px] px-1.5 py-1 text-left text-[12.5px] text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
      >
        <span aria-hidden="true" className={`size-1.5 shrink-0 rounded-full ${dotClass}`} />
        <ToolIcon name={entry.name} className="size-3.5 shrink-0 text-muted-foreground" />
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
        <div className="mt-1 ml-5 flex flex-col gap-2 rounded-card border border-border bg-surface p-2.5 text-[12px]">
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

function ReasoningRow({ entry }: { entry: ChatReasoningEntry }) {
  const [expanded, setExpanded] = useState(false)
  const preview = entry.text.trim().split(/\r?\n/)[0] ?? ''

  return (
    <div className="flex flex-col">
      <button
        type="button"
        aria-expanded={expanded}
        onClick={() => setExpanded((prev) => !prev)}
        className="group flex w-full cursor-pointer items-center gap-2 rounded-[8px] px-1.5 py-1 text-left text-[12.5px] text-muted-foreground transition-colors duration-150 hover:bg-muted/60 hover:text-foreground"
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
        <div className="mt-1 ml-5 rounded-card border border-border bg-surface p-2.5 text-[12.5px] text-muted-foreground">
          <Markdown text={entry.text} className="text-[12.5px]" />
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

  const handleCopy = () => {
    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(text).catch(() => undefined)
    }

    setCopied(true)
    window.setTimeout(() => {
      setCopied(false)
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
            className="inline-flex size-7 cursor-pointer items-center justify-center rounded-[8px] transition-colors duration-150 hover:bg-muted hover:text-foreground"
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
              className="inline-flex size-7 cursor-pointer items-center justify-center rounded-[8px] transition-colors duration-150 hover:bg-muted hover:text-foreground"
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
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-[8px] px-2 text-[12px] transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <Terminal aria-hidden="true" className="size-3.5" />
              <span>Open in terminal</span>
            </button>
          )}

          {isAskSession && onPromoteAskToCode && (
            <button
              type="button"
              onClick={() => onPromoteAskToCode(text)}
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-[8px] px-2 text-[12px] font-medium text-primary transition-colors duration-150 hover:bg-primary/10"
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

/**
 * Claude-Desktop-inspired pure-canvas message & workflow stream.
 * Renders borderless assistant Markdown prose, muted user pills, 1-line expandable tool/reasoning rows,
 * and inline workflow banners (Explain ready -> Move to Plan, single LiveStepStream, approvals, questions).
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
  onMoveToPlan,
  onStartTicket,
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
  const acFormId = useId()
  const answerFormId = useId()

  const handleScroll = () => {
    const el = scrollRef.current

    if (!el) {
      return
    }

    const distanceFromBottom = el.scrollHeight - el.scrollTop - el.clientHeight
    stuckToBottomRef.current = distanceFromBottom < 80
  }

  useEffect(() => {
    const el = scrollRef.current

    if (el && stuckToBottomRef.current) {
      el.scrollTop = el.scrollHeight
    }
  }, [timeline, pendingApprovals.length, workflow?.column, workflow?.substate])

  const isBacklogUnconfigured = (!workflow || workflow.column === 'backlog') && !workflow?.branch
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

  const hasWorkflowRunning = Boolean(workflow && workflow.substate === 'running')
  const isEmpty =
    timeline.length === 0 &&
    !hasWorkflowRunning &&
    !explainReady &&
    pendingApprovals.length === 0 &&
    !showConfirmAc &&
    !showReviewQuestions &&
    !showApproveImpl &&
    !showContinue &&
    !showRetry

  const precedingUserPrompts = useMemo(() => {
    const prompts: Array<string | null> = []
    let latestUser: string | null = null

    for (const entry of timeline) {
      if (entry.kind === 'user') {
        latestUser = entry.text
      }

      prompts.push(latestUser)
    }

    return prompts
  }, [timeline])

  return (
    <div
      ref={scrollRef}
      onScroll={handleScroll}
      className="min-h-0 flex-1 overflow-y-auto bg-background"
    >
      <div className="mx-auto flex w-full max-w-[740px] flex-col gap-5 px-5 py-5">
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
        {workflow && workflow.substate === 'running' && (
          workflow.column === 'testing' ? (
            <div
              role="status"
              className="flex items-center gap-2 rounded-card border border-running/35 bg-surface px-3.5 py-2.5 text-[13px] text-foreground"
            >
              <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
              <span className="font-medium">Testing running</span>
              {workflow.waitingDetail && (
                <span className="text-[12.5px] text-muted-foreground">· {workflow.waitingDetail}</span>
              )}
            </div>
          ) : (
            <LiveStepStream ticketId={ticketId} workflow={workflow} realtime={realtime} />
          )
        )}

        {/* D16 Explain Ready Banner with explicit Move to Plan CTA */}
        {explainReady && workflow?.explain && (
          <section
            aria-label="Explain ready"
            className="flex flex-col gap-3 rounded-card border border-border bg-surface/60 p-4"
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
                  className="h-8 gap-1.5 px-3 text-[13px]"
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

        {/* Inline Needs-Your-Input workflow cards */}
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

        {(showConfirmAc || showReviewQuestions || showApproveImpl || showContinue || showRunTests || showRetry) && workflow && (
          <Card
            as="section"
            padding="md"
            aria-label="Workflow attention"
            className={workflow.substate === 'blocked' ? 'border-danger/40' : 'border-warning/45'}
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
                      className="h-8 px-3 text-[12.5px]"
                    >
                      Approve &amp; Implement
                    </Button>
                  )}
                  {showContinue && (
                    <Button
                      variant="primary"
                      disabled={workflowBusy}
                      onClick={() => onRunWorkflowAction?.('continue')}
                      className="h-8 px-3 text-[12.5px]"
                    >
                      Continue
                    </Button>
                  )}
                  {showRunTests && (
                    <Button
                      variant="primary"
                      disabled={workflowBusy}
                      onClick={() => onRunWorkflowAction?.('runTests')}
                      className="h-8 px-3 text-[12.5px]"
                    >
                      Run tests
                    </Button>
                  )}
                  {showRetry && (
                    <Button
                      variant="primary"
                      disabled={workflowBusy}
                      onClick={() => onRunWorkflowAction?.('retry')}
                      className="h-8 px-3 text-[12.5px]"
                    >
                      <RotateCcw aria-hidden="true" className="size-3.5" />
                      <span>Retry</span>
                    </Button>
                  )}
                </div>
              </div>

              {workflow.detail && (
                <p className="text-[13px] text-muted-foreground">{workflow.detail}</p>
              )}

              {workflow.reason === 'authExpired' && !workflow.signInRestored && authProvider && (
                <ProviderSignIn key={authProvider} kind={authProvider} />
              )}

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

        {/* Chat message & compact tool timeline */}
        {timeline.map((entry, idx) => {
          if (entry.kind === 'user') {
            return (
              <div key={entry.id} className="flex justify-end">
                <div className="max-w-[85%] rounded-[18px] bg-muted px-4 py-2.5 text-[14px] leading-relaxed whitespace-pre-wrap text-foreground">
                  {entry.text}
                </div>
              </div>
            )
          }

          if (entry.kind === 'assistant') {
            const promptForRetry = precedingUserPrompts[idx] ?? null
            return (
              <AssistantMessageBlock
                key={entry.id}
                text={entry.text}
                streaming={entry.streaming}
                isAskSession={session?.mode === 'ask'}
                precedingUserPrompt={promptForRetry}
                onRetryPrompt={onRetryPrompt}
                onOpenInTerminal={onOpenInTerminal}
                onPromoteAskToCode={onPromoteAskToCode}
              />
            )
          }

          if (entry.kind === 'tool') {
            return <ToolCallRow key={entry.id} entry={entry} />
          }

          if (entry.kind === 'reasoning') {
            return <ReasoningRow key={entry.id} entry={entry} />
          }

          return (
            <div
              key={entry.id}
              role="alert"
              className="flex items-start gap-2 rounded-card border border-danger/35 bg-danger/5 px-3.5 py-2.5 text-[13px] text-danger"
            >
              <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span>{entry.message}</span>
            </div>
          )
        })}

        {streamError && (
          <div
            role="alert"
            className="flex items-start gap-2 rounded-card border border-danger/35 bg-danger/5 px-3.5 py-2.5 text-[13px] text-danger"
          >
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{streamError}</span>
          </div>
        )}

        {/* Calm empty-stream conversation starters */}
        {isEmpty && !isBacklogUnconfigured && (
          <div className="flex flex-col items-start gap-3 py-8">
            <div className="flex items-center gap-2 text-[13px] text-muted-foreground">
              <Sparkles aria-hidden="true" className="size-4 text-primary" />
              <span>Ready to work on {ticket?.issueKey ?? 'this ticket'}</span>
            </div>
            {ticket?.title && (
              <h3 className="text-[18px] font-medium tracking-[-0.015em] text-foreground">
                {ticket.title}
              </h3>
            )}
            <p className="max-w-lg text-[13.5px] leading-relaxed text-muted-foreground">
              Send a message below to steer the agent in structured chat, or use the live terminal on the right.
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
                    className="inline-flex cursor-pointer items-center rounded-pill border border-border bg-surface px-3 py-1.5 text-[12.5px] text-foreground transition-colors duration-150 hover:bg-muted"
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
  )
}
