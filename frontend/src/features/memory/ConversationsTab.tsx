import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react'
import {
  AlertTriangle,
  BookmarkPlus,
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  Copy,
  CornerDownRight,
  MessageSquare,
  Terminal,
  Wrench,
  X,
} from 'lucide-react'
import { Button, CalmError, FIELD_INPUT_CLASS } from '../../shared/ui'
import { AGENT_WORKFLOW_STEP_OPTIONS, PROVIDER_OPTIONS, formatProviderScope, formatStepScope } from '../../lib/agentLabels'
import { apiErrorMessage } from '../../lib/api'
import type { ProviderKind } from '../providers/providerApi'
import { normalizeProviderKind, startTerminal } from '../agents/terminalApi'
import {
  formatConversationMarkdown,
  getConversationDetail,
  mutateMemory,
  searchConversations,
  type ConversationDetail,
  type ConversationMatch,
  type ConversationSearchResponse,
  type SnippetHighlight,
} from './memoryApi'

const PAGE_SIZE = 20

const FILTER_SELECT_CLASS = `${FIELD_INPUT_CLASS.replace(/\bw-full\b/, 'w-auto')} min-w-[152px]`

export interface ResumeConversationRequest {
  ticketId: string
  provider: ProviderKind
  cliSessionId: string
  conversationId: string
}

export interface ConversationsTabProps {
  projectId: string
  query: string
  refreshKey: number
  onOpenTicket?: (ticketId: string) => void
  onResumeInTerminal?: (request: ResumeConversationRequest) => Promise<boolean | void> | void
  onMemorySaved?: () => void
}

function renderHighlightedSnippet(snippet: string, highlights: readonly SnippetHighlight[]): ReactNode {
  if (!snippet) {
    return null
  }

  if (!highlights || highlights.length === 0) {
    return snippet
  }

  const sorted = [...highlights]
    .filter((h) => h.start >= 0 && h.length > 0 && h.start < snippet.length)
    .sort((a, b) => a.start - b.start)

  const parts: ReactNode[] = []
  let cursor = 0

  for (let i = 0; i < sorted.length; i += 1) {
    const h = sorted[i]!
    const start = Math.max(cursor, h.start)
    const end = Math.min(snippet.length, h.start + h.length)

    if (end <= start) {
      continue
    }

    if (start > cursor) {
      parts.push(snippet.slice(cursor, start))
    }

    parts.push(
      <mark key={`${start}-${end}`} className="rounded bg-primary/20 px-0.5 text-foreground">
        {snippet.slice(start, end)}
      </mark>,
    )
    cursor = end
  }

  if (cursor < snippet.length) {
    parts.push(snippet.slice(cursor))
  }

  return parts
}

function formatTimestamp(ms: number): string {
  return new Date(ms).toLocaleString(undefined, {
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  })
}

export function ConversationsTab({
  projectId,
  query,
  refreshKey,
  onOpenTicket,
  onResumeInTerminal,
  onMemorySaved,
}: ConversationsTabProps) {
  const [provider, setProvider] = useState('')
  const [step, setStep] = useState('')
  const [days, setDays] = useState<number>(0)
  const [offsetState, setOffsetState] = useState<{ filterKey: string; offset: number }>({ filterKey: '', offset: 0 })
  const [searchState, setSearchState] = useState<{
    key: string | null
    result: ConversationSearchResponse | null
    error: string | null
  }>({ key: null, result: null, error: null })
  const [reloadNonce, setReloadNonce] = useState(0)

  const [selectedMatch, setSelectedMatch] = useState<ConversationMatch | null>(null)
  const [detailState, setDetailState] = useState<{
    conversationId: string | null
    detail: ConversationDetail | null
    error: string | null
  }>({ conversationId: null, detail: null, error: null })
  const [actionError, setActionError] = useState<string | null>(null)
  const [readerStatus, setReaderStatus] = useState<string | null>(null)
  const [readerBusy, setReaderBusy] = useState(false)
  const [selectedText, setSelectedText] = useState('')

  const turnsContainerRef = useRef<HTMLDivElement | null>(null)

  const filterKey = `${projectId}|${query}|${provider}|${step}|${days}`
  const offset = offsetState.filterKey === filterKey ? offsetState.offset : 0
  const requestKey = `${filterKey}|${offset}|${reloadNonce}|${refreshKey}`
  const setOffset = useCallback(
    (updater: number | ((prev: number) => number)) => {
      setOffsetState((prev) => {
        const current = prev.filterKey === filterKey ? prev.offset : 0
        const next = typeof updater === 'function' ? updater(current) : updater
        return { filterKey, offset: next }
      })
    },
    [filterKey],
  )

  useEffect(() => {
    const controller = new AbortController()

    searchConversations(
      projectId,
      {
        q: query,
        provider: provider || undefined,
        step: step || undefined,
        days: days > 0 ? days : undefined,
        limit: PAGE_SIZE,
        offset,
      },
      controller.signal,
    )
      .then((next) => {
        setSearchState({ key: requestKey, result: next, error: null })
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setSearchState((prev) => ({
            key: requestKey,
            result: prev.result,
            error: apiErrorMessage(err, 'Could not load conversation history.'),
          }))
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId, query, provider, step, days, offset, reloadNonce, refreshKey, requestKey])

  const selectedConversationId = selectedMatch?.conversationId ?? null

  useEffect(() => {
    if (!selectedConversationId) {
      return
    }

    const controller = new AbortController()

    getConversationDetail(projectId, selectedConversationId, controller.signal)
      .then((loaded) => {
        setDetailState({ conversationId: selectedConversationId, detail: loaded, error: null })
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setDetailState({
            conversationId: selectedConversationId,
            detail: null,
            error: apiErrorMessage(err, 'Could not open conversation.'),
          })
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId, selectedConversationId])

  const loading = searchState.key !== requestKey
  const result = searchState.result
  const error = searchState.error
  const detailLoading = Boolean(selectedConversationId) && detailState.conversationId !== selectedConversationId
  const detail = selectedConversationId && detailState.conversationId === selectedConversationId ? detailState.detail : null
  const detailError = actionError ?? (selectedConversationId && detailState.conversationId === selectedConversationId ? detailState.error : null)

  const selectConversation = (conv: ConversationMatch) => {
    setSelectedMatch(conv)
    setActionError(null)
    setReaderStatus(null)
    setSelectedText('')
  }

  const jumpToTurn = useCallback((seq: number) => {
    const container = turnsContainerRef.current
    if (!container) {
      return
    }

    const el = container.querySelector<HTMLElement>(`[data-turn-seq="${seq}"]`)
    if (el && typeof el.scrollIntoView === 'function') {
      el.scrollIntoView({ behavior: 'smooth', block: 'center' })
    }
  }, [])

  const captureSelection = useCallback(() => {
    const container = turnsContainerRef.current
    const selection = window.getSelection?.()

    if (!container || !selection || selection.isCollapsed) {
      setSelectedText('')
      return
    }

    const text = selection.toString().trim()
    if (!text) {
      setSelectedText('')
      return
    }

    const anchorNode = selection.anchorNode
    const focusNode = selection.focusNode
    if ((anchorNode && container.contains(anchorNode)) || (focusNode && container.contains(focusNode))) {
      setSelectedText(text.slice(0, 2000))
    } else {
      setSelectedText('')
    }
  }, [])

  const handleCopyMarkdown = async () => {
    if (!detail) {
      return
    }

    setActionError(null)
    setReaderStatus(null)

    try {
      const md = formatConversationMarkdown(detail)
      await navigator.clipboard.writeText(md)
      setReaderStatus('Copied conversation as Markdown.')
    } catch {
      setActionError('Could not copy to clipboard.')
    }
  }

  const handleResume = async () => {
    if (!detail || !detail.canResume || !detail.ticketId || !detail.cliSessionId) {
      return
    }

    setReaderBusy(true)
    setActionError(null)
    setReaderStatus(null)

    try {
      const normalizedProvider = normalizeProviderKind(detail.provider)
      if (onResumeInTerminal) {
        const opened = await onResumeInTerminal({
          ticketId: detail.ticketId,
          provider: normalizedProvider,
          cliSessionId: detail.cliSessionId,
          conversationId: detail.id,
        })
        if (opened === false) {
          return
        }
      } else {
        await startTerminal(detail.ticketId, {
          provider: normalizedProvider,
          cliSessionId: detail.cliSessionId,
        })
      }

      setReaderStatus('Resumed conversation in terminal.')
    } catch (err) {
      setActionError(apiErrorMessage(err, 'Could not resume conversation in terminal.'))
    } finally {
      setReaderBusy(false)
    }
  }

  const handleSaveSelectionToMemory = async () => {
    const trimmed = selectedText.trim()
    if (!detail || !trimmed) {
      return
    }

    setReaderBusy(true)
    setActionError(null)
    setReaderStatus(null)

    try {
      await mutateMemory(projectId, {
        action: 'add',
        revision: 0,
        body: trimmed,
        ticketId: detail.ticketId,
        workflowStep: detail.workflowStep,
        evidence: `Saved from conversation ${detail.id}`,
      })
      setSelectedText('')
      window.getSelection?.()?.removeAllRanges()
      setReaderStatus('Saved selection to Knowledge (To review).')
      onMemorySaved?.()
    } catch (err) {
      setActionError(apiErrorMessage(err, 'Could not save selection to memory.'))
    } finally {
      setReaderBusy(false)
    }
  }

  const groups = result?.groups ?? []
  const totalConversations = result?.totalConversations ?? 0
  const hasFilters = query.trim().length > 0 || provider.length > 0 || step.length > 0 || days > 0
  const canPrev = offset > 0
  const canNext = offset + PAGE_SIZE < totalConversations

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center gap-2.5">
        <select
          aria-label="Filter conversations by provider"
          className={FILTER_SELECT_CLASS}
          value={provider}
          onChange={(e) => setProvider(e.target.value)}
        >
          <option value="">All providers</option>
          {PROVIDER_OPTIONS.map((opt) => (
            <option key={opt.value} value={opt.value}>
              {opt.label}
            </option>
          ))}
        </select>

        <select
          aria-label="Filter conversations by step"
          className={FILTER_SELECT_CLASS}
          value={step}
          onChange={(e) => setStep(e.target.value)}
        >
          <option value="">All steps</option>
          <option value="terminal">Terminal</option>
          {AGENT_WORKFLOW_STEP_OPTIONS.map((opt) => (
            <option key={opt.value} value={opt.value}>
              {opt.label}
            </option>
          ))}
        </select>

        <select
          aria-label="Filter conversations by time range"
          className={FILTER_SELECT_CLASS}
          value={String(days)}
          onChange={(e) => setDays(Number(e.target.value))}
        >
          <option value="0">Any time</option>
          <option value="1">Last 24 hours</option>
          <option value="7">Last 7 days</option>
          <option value="30">Last 30 days</option>
          <option value="90">Last 90 days</option>
        </select>
      </div>

      {result && !result.indexingEnabled && (
        <div role="status" className="flex items-start gap-2 rounded-card border border-border bg-surface p-3 text-[13px] text-warning">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
          <span>Conversation indexing is turned off for this project in Settings → AI agent → Memory.</span>
        </div>
      )}

      {error && <CalmError message={error} actionLabel="Retry" onAction={() => setReloadNonce((n) => n + 1)} />}

      <div className={`grid grid-cols-1 gap-5 ${selectedMatch ? 'xl:grid-cols-[minmax(0,1fr)_minmax(380px,1.1fr)]' : ''}`}>
        <div className="flex min-w-0 flex-col gap-4">
          {loading && !result ? (
            <p className="text-[14px] text-muted-foreground">Searching conversations…</p>
          ) : groups.length === 0 ? (
            <div className="flex flex-col items-start gap-2.5 rounded-card border border-border bg-surface p-6">
              <h3 className="font-serif text-[18px] font-medium text-foreground">
                {hasFilters ? 'No matching conversations' : 'No indexed conversations yet'}
              </h3>
              <p className="text-[14px] text-muted-foreground">
                {hasFilters
                  ? 'No conversations match your current search or filters.'
                  : 'Redacted conversations appear here after an agent finishes a workflow step or terminal turn.'}
              </p>
              {hasFilters && (
                <Button
                  variant="secondary"
                  onClick={() => {
                    setProvider('')
                    setStep('')
                    setDays(0)
                    setOffset(0)
                  }}
                >
                  Reset filters
                </Button>
              )}
            </div>
          ) : (
            <>
              {groups.map((group) => (
                <section
                  key={group.ticketId ?? group.ticketKey ?? 'general'}
                  className="flex flex-col gap-2.5 rounded-card border border-border bg-surface p-4"
                >
                  <header className="flex flex-wrap items-center justify-between gap-2">
                    <div className="flex flex-wrap items-center gap-2">
                      {group.ticketKey ? (
                        group.ticketId && onOpenTicket ? (
                          <button
                            type="button"
                            className="font-mono text-[13px] font-semibold text-link hover:underline"
                            onClick={() => onOpenTicket(group.ticketId!)}
                          >
                            {group.ticketKey}
                          </button>
                        ) : (
                          <span className="font-mono text-[13px] font-semibold text-foreground">{group.ticketKey}</span>
                        )
                      ) : (
                        <span className="text-[13px] font-semibold text-muted-foreground">Project sessions</span>
                      )}
                      {group.ticketTitle && <span className="text-[13px] text-foreground">{group.ticketTitle}</span>}
                    </div>
                    <span className="text-[12px] text-muted-foreground">
                      {group.matchCount === 1 ? '1 conversation' : `${group.matchCount} conversations`}
                    </span>
                  </header>

                  <div className="flex flex-col gap-2">
                    {group.conversations.map((conv) => {
                      const isSelected = selectedMatch?.conversationId === conv.conversationId
                      const stepLabel = conv.workflowStep
                        ? formatStepScope(conv.workflowStep)
                        : conv.source === 'terminal'
                          ? 'Terminal'
                          : 'Workflow'

                      return (
                        <button
                          key={conv.conversationId}
                          type="button"
                          onClick={() => selectConversation(conv)}
                          className={`flex flex-col gap-1.5 rounded-card border bg-card p-3 text-left transition-colors hover:border-primary ${
                            isSelected ? 'border-primary shadow-card' : 'border-border'
                          }`}
                        >
                          <div className="flex flex-wrap items-center justify-between gap-2 text-[12px] text-muted-foreground">
                            <span className="inline-flex items-center gap-1.5">
                              {conv.source === 'terminal' ? (
                                <Terminal aria-hidden="true" className="size-3.5" />
                              ) : (
                                <MessageSquare aria-hidden="true" className="size-3.5" />
                              )}
                              <span>{formatProviderScope(conv.provider)}</span>
                              <span aria-hidden="true">·</span>
                              <span>{stepLabel}</span>
                              <span aria-hidden="true">·</span>
                              <span>{conv.turnCount === 1 ? '1 turn' : `${conv.turnCount} turns`}</span>
                              {conv.transcriptMissing && (
                                <>
                                  <span aria-hidden="true">·</span>
                                  <span className="text-warning">Original transcript deleted</span>
                                </>
                              )}
                            </span>
                            <span>{formatTimestamp(conv.updatedAt)}</span>
                          </div>
                          {conv.snippet && (
                            <p className="line-clamp-3 break-words text-[13.5px] text-foreground">
                              {renderHighlightedSnippet(conv.snippet, conv.highlights)}
                            </p>
                          )}
                        </button>
                      )
                    })}
                  </div>
                </section>
              ))}

              <nav aria-label="Conversations pagination" className="flex flex-wrap items-center justify-between gap-2 border-t border-border pt-3 text-[13px] text-muted-foreground">
                <span>
                  {totalConversations === 1 ? '1 conversation' : `${totalConversations} conversations`}
                </span>
                <div className="flex items-center gap-2">
                  <Button
                    variant="secondary"
                    disabled={!canPrev || loading}
                    onClick={() => setOffset((prev) => Math.max(0, prev - PAGE_SIZE))}
                  >
                    <ChevronLeft aria-hidden="true" className="size-4" />
                    Previous
                  </Button>
                  <Button
                    variant="secondary"
                    disabled={!canNext || loading}
                    onClick={() => setOffset((prev) => prev + PAGE_SIZE)}
                  >
                    Next
                    <ChevronRight aria-hidden="true" className="size-4" />
                  </Button>
                </div>
              </nav>
            </>
          )}
        </div>

        {selectedMatch && (
          <aside
            aria-label="Conversation reader"
            className="flex min-w-0 flex-col gap-3 rounded-card border border-border bg-surface p-4 self-start"
          >
            <div className="flex items-start justify-between gap-2 border-b border-border pb-3">
              <div className="flex flex-col gap-0.5">
                <div className="flex flex-wrap items-center gap-2">
                  <h3 className="font-serif text-[18px] font-medium text-foreground">
                    {detail?.ticketKey ?? selectedMatch.ticketKey ?? 'Conversation'}
                  </h3>
                  <span className="text-[12.5px] text-muted-foreground">
                    {formatProviderScope(detail?.provider ?? selectedMatch.provider)} ·{' '}
                    {(detail?.workflowStep ?? selectedMatch.workflowStep)
                      ? formatStepScope(detail?.workflowStep ?? selectedMatch.workflowStep)
                      : (detail?.source ?? selectedMatch.source) === 'terminal'
                        ? 'Terminal'
                        : 'Workflow'}
                  </span>
                </div>
                {(detail?.ticketTitle ?? selectedMatch.ticketTitle) && (
                  <p className="text-[13px] text-muted-foreground">{detail?.ticketTitle ?? selectedMatch.ticketTitle}</p>
                )}
              </div>
              <Button
                variant="icon"
                aria-label="Close conversation reader"
                title="Close"
                onClick={() => {
                  setSelectedMatch(null)
                  setActionError(null)
                  setReaderStatus(null)
                  setSelectedText('')
                }}
              >
                <X aria-hidden="true" className="size-4" />
              </Button>
            </div>

            <div className="flex flex-wrap items-center gap-2">
              {selectedMatch.matchedTurnSeq !== null && detail && (
                <Button variant="secondary" onClick={() => jumpToTurn(selectedMatch.matchedTurnSeq!)}>
                  <CornerDownRight aria-hidden="true" className="size-4" />
                  Jump to match
                </Button>
              )}
              <Button variant="secondary" disabled={!detail || readerBusy} onClick={() => void handleCopyMarkdown()}>
                <Copy aria-hidden="true" className="size-4" />
                Copy Markdown
              </Button>
              <Button
                variant="primary"
                disabled={!detail?.canResume || readerBusy}
                title={
                  detail?.transcriptMissing
                    ? 'The CLI no longer has this conversation transcript on disk.'
                    : !detail?.cliSessionId
                      ? 'This conversation has no resumable CLI session ID.'
                      : 'Resume this session in an interactive terminal'
                }
                onClick={() => void handleResume()}
              >
                <Terminal aria-hidden="true" className="size-4" />
                Resume in terminal
              </Button>
            </div>

            {detail?.transcriptMissing && (
              <div role="status" className="flex items-start gap-2 rounded-card border border-border bg-card p-3 text-[13px] text-warning">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                <span>
                  The CLI no longer has the original transcript file on disk. This redacted copy remains readable here, but cannot be resumed in a terminal.
                </span>
              </div>
            )}

            {selectedText && (
              <div className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-primary bg-card p-3">
                <div className="min-w-0 flex-1">
                  <p className="text-[12px] font-semibold text-muted-foreground">Selected text</p>
                  <p className="truncate text-[13px] text-foreground">{selectedText}</p>
                </div>
                <Button variant="primary" disabled={readerBusy} onClick={() => void handleSaveSelectionToMemory()}>
                  <BookmarkPlus aria-hidden="true" className="size-4" />
                  Save to memory
                </Button>
              </div>
            )}

            {readerStatus && (
              <p role="status" className="flex items-center gap-1.5 text-[13px] text-success">
                <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
                <span>{readerStatus}</span>
              </p>
            )}

            {detailError && <CalmError message={detailError} />}

            {detailLoading ? (
              <p className="text-[14px] text-muted-foreground">Loading turns…</p>
            ) : detail ? (
              <div
                ref={turnsContainerRef}
                onMouseUp={captureSelection}
                onKeyUp={captureSelection}
                className="flex max-h-[60vh] flex-col gap-2.5 overflow-y-auto pr-1"
              >
                <p className="text-[12px] text-muted-foreground">
                  Highlight any passage below to save it as a pending Knowledge item.
                </p>
                {detail.turns.map((turn) => {
                  const isMatched = selectedMatch.matchedTurnSeq === turn.seq
                  const roleLabel = turn.role === 'user' ? 'User' : turn.role === 'assistant' ? 'Assistant' : 'Tool'

                  return (
                    <div
                      key={turn.id}
                      data-turn-seq={turn.seq}
                      data-matched={isMatched ? 'true' : 'false'}
                      className={`flex flex-col gap-1 rounded-card border p-3 text-[13.5px] ${
                        isMatched
                          ? 'border-primary bg-card shadow-card'
                          : turn.role === 'user'
                            ? 'border-border bg-muted'
                            : 'border-border bg-card'
                      }`}
                    >
                      <div className="flex items-center justify-between gap-2 text-[12px] text-muted-foreground">
                        <span className="inline-flex items-center gap-1 font-semibold">
                          {turn.role === 'tool' && <Wrench aria-hidden="true" className="size-3.5" />}
                          <span>{roleLabel}</span>
                        </span>
                        <span>{formatTimestamp(turn.at)}</span>
                      </div>
                      <p className="whitespace-pre-wrap break-words text-foreground">{turn.text}</p>
                    </div>
                  )
                })}
              </div>
            ) : null}
          </aside>
        )}
      </div>
    </div>
  )
}
