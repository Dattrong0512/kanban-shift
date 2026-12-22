import { useCallback, useEffect, useMemo, useState } from 'react'
import {
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  Plus,
  Sparkles,
  Trash2,
} from 'lucide-react'
import { Button, CalmError, FIELD_INPUT_CLASS } from '../../shared/ui'
import { AGENT_WORKFLOW_STEP_OPTIONS, formatStepScope } from '../../lib/agentLabels'
import { apiErrorMessage } from '../../lib/api'
import {
  listMemoryPage,
  mutateMemory,
  parseMemorySources,
  type MemoryEntry,
  type MemoryPage,
  type MemoryState,
} from './memoryApi'

const PAGE_SIZE = 25

const ACTIVE_STATES: MemoryState[] = ['verified', 'candidate']

const DEFAULT_KINDS = ['reply', 'step', 'manual', 'guide', 'convention', 'decision', 'test']

const FILTER_SELECT_CLASS = `${FIELD_INPUT_CLASS.replace(/\bw-full\b/, 'w-auto')} min-w-[144px]`

export interface KnowledgeTabProps {
  projectId: string
  query: string
  refreshKey: number
  onOpenTicket?: (ticketId: string) => void
  onCountsChange?: (counts: { pending: number; verified: number; archived: number }) => void
}

function formatRecallUsage(entry: MemoryEntry): string | null {
  const count = entry.recallCount ?? 0

  if (count <= 0) {
    return null
  }

  const times = count === 1 ? '1 time' : `${count} times`

  if (entry.lastRecalledTicketKey) {
    return `Used by agents ${times}, last in ${entry.lastRecalledTicketKey}`
  }

  return `Used by agents ${times}`
}

export function KnowledgeTab({ projectId, query, refreshKey, onOpenTicket, onCountsChange }: KnowledgeTabProps) {
  const [kindFilter, setKindFilter] = useState('')
  const [stepFilter, setStepFilter] = useState('')
  const [offsetState, setOffsetState] = useState<{ filterKey: string; offset: number }>({ filterKey: '', offset: 0 })
  const [loadState, setLoadState] = useState<{ key: string | null; page: MemoryPage | null; error: string | null }>({
    key: null,
    page: null,
    error: null,
  })
  const [mutationError, setMutationError] = useState<string | null>(null)
  const [statusMessage, setStatusMessage] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [reloadNonce, setReloadNonce] = useState(0)
  const [addOpen, setAddOpen] = useState(false)
  const [newDraft, setNewDraft] = useState('')

  const filterKey = `${projectId}|${query}|${kindFilter}|${stepFilter}`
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

    listMemoryPage(
      projectId,
      {
        q: query,
        states: ACTIVE_STATES,
        kind: kindFilter || undefined,
        step: stepFilter || undefined,
        limit: PAGE_SIZE,
        offset,
      },
      controller.signal,
    )
      .then((next) => {
        setLoadState({ key: requestKey, page: next, error: null })
        onCountsChange?.({
          pending: next.pendingCount,
          verified: next.verifiedCount,
          archived: next.archivedCount,
        })
      })
      .catch((err) => {
        if (!controller.signal.aborted) {
          setLoadState((prev) => ({
            key: requestKey,
            page: prev.page,
            error: apiErrorMessage(err, 'Could not load project memory.'),
          }))
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId, query, kindFilter, stepFilter, offset, reloadNonce, refreshKey, requestKey, onCountsChange])

  const loading = loadState.key !== requestKey
  const page = loadState.page
  const error = mutationError ?? loadState.error
  const items = useMemo(() => page?.items ?? [], [page])

  const availableKinds = useMemo(() => {
    const kinds = new Set<string>(DEFAULT_KINDS)

    for (const item of items) {
      if (item.kind) {
        kinds.add(item.kind)
      }
    }

    return [...kinds].sort((a, b) => a.localeCompare(b))
  }, [items])

  const deleteMemoryEntry = useCallback(
    async (entry: MemoryEntry) => {
      setBusy(true)
      setMutationError(null)
      setStatusMessage(null)

      try {
        await mutateMemory(projectId, {
          action: 'delete',
          id: entry.id,
          revision: entry.revision,
        })
        setStatusMessage('Memory deleted.')
        setReloadNonce((n) => n + 1)
      } catch (err) {
        setMutationError(apiErrorMessage(err, 'Could not delete memory entry.'))
      } finally {
        setBusy(false)
      }
    },
    [projectId],
  )

  const submitNewMemory = async () => {
    const trimmed = newDraft.trim()

    if (!trimmed) {
      return
    }

    setBusy(true)
    setMutationError(null)
    setStatusMessage(null)

    try {
      await mutateMemory(projectId, {
        action: 'add',
        revision: 0,
        body: trimmed,
      })
      setNewDraft('')
      setAddOpen(false)
      setStatusMessage('Memory saved.')
      setReloadNonce((n) => n + 1)
    } catch (err) {
      setMutationError(apiErrorMessage(err, 'Could not save memory entry.'))
    } finally {
      setBusy(false)
    }
  }

  const totalActiveEntries = (page?.pendingCount ?? 0) + (page?.verifiedCount ?? 0)
  const hasFilters = query.trim().length > 0 || kindFilter.length > 0 || stepFilter.length > 0
  const totalCount = page?.totalCount ?? 0
  const rangeStart = totalCount === 0 ? 0 : offset + 1
  const rangeEnd = Math.min(offset + items.length, totalCount)
  const canPrev = offset > 0
  const canNext = offset + PAGE_SIZE < totalCount

  const resetFilters = () => {
    setKindFilter('')
    setStepFilter('')
    setOffset(0)
  }

  const renderCard = (entry: MemoryEntry) => {
    const sources = parseMemorySources(entry.sources)
    const fileCount = entry.fileCount ?? sources.reduce((acc, s) => acc + (s.files?.length ?? 0), 0)
    const recallText = formatRecallUsage(entry)
    const sourceStep = entry.workflowStep ? formatStepScope(entry.workflowStep) : null

    return (
      <article
        key={entry.id}
        className="flex flex-col gap-2.5 rounded-card border border-border bg-card p-3.5 text-[13px] transition-colors"
      >
        <p className="whitespace-pre-wrap break-words text-[14px] text-foreground">{entry.body}</p>

        <div className="flex flex-wrap items-center justify-between gap-2 text-[12.5px] text-muted-foreground">
          <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
            {entry.ticketKey && (
              <span>
                From{' '}
                {entry.ticketId && onOpenTicket ? (
                  <button
                    type="button"
                    className="cursor-pointer font-mono text-link underline-offset-2 hover:underline"
                    title={entry.ticketTitle ?? entry.ticketKey}
                    onClick={() => onOpenTicket(entry.ticketId!)}
                  >
                    {entry.ticketKey}
                  </button>
                ) : (
                  <span className="font-mono text-foreground" title={entry.ticketTitle ?? undefined}>
                    {entry.ticketKey}
                  </span>
                )}
              </span>
            )}

            {sourceStep && (
              <>
                {entry.ticketKey && <span aria-hidden="true">·</span>}
                <span>{sourceStep}</span>
              </>
            )}

            {fileCount > 0 && (
              <>
                {(entry.ticketKey || sourceStep) && <span aria-hidden="true">·</span>}
                <span>{fileCount === 1 ? '1 file' : `${fileCount} files`}</span>
              </>
            )}

            {(entry.ticketKey || sourceStep || fileCount > 0) && <span aria-hidden="true">·</span>}
            <span>{entry.kind}</span>

            {recallText && (
              <>
                <span aria-hidden="true">·</span>
                <span className="inline-flex items-center gap-1 text-foreground">
                  <Sparkles aria-hidden="true" className="size-3.5 text-primary" />
                  <span>{recallText}</span>
                </span>
              </>
            )}
          </div>

          <Button
            variant="secondary"
            disabled={busy}
            onClick={() => void deleteMemoryEntry(entry)}
          >
            <Trash2 aria-hidden="true" className="size-3.5 text-danger" />
            <span>Delete</span>
          </Button>
        </div>

        {sources.length > 0 && (
          <details className="text-[12px] text-muted-foreground">
            <summary className="cursor-pointer text-link">Evidence ({sources.length})</summary>
            <div className="mt-1 flex flex-col gap-1">
              {sources.map((src) => (
                <p key={src.runId} className="break-words">
                  {src.evidence || 'Recorded from agent reply'}
                  {src.files && src.files.length > 0 ? ` · ${src.files.join(', ')}` : ''}
                </p>
              ))}
            </div>
          </details>
        )}
      </article>
    )
  }

  return (
    <div className="flex min-w-0 flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-2.5">
        <div className="flex flex-wrap items-center gap-2.5">
          <select
            id="memory-kind-filter"
            aria-label="Filter by kind"
            className={FILTER_SELECT_CLASS}
            value={kindFilter}
            onChange={(e) => setKindFilter(e.target.value)}
          >
            <option value="">All kinds</option>
            {availableKinds.map((kind) => (
              <option key={kind} value={kind}>
                {kind}
              </option>
            ))}
          </select>

          <select
            id="memory-step-filter"
            aria-label="Filter by step"
            className={FILTER_SELECT_CLASS}
            value={stepFilter}
            onChange={(e) => setStepFilter(e.target.value)}
          >
            <option value="">All steps</option>
            {AGENT_WORKFLOW_STEP_OPTIONS.map((opt) => (
              <option key={opt.value} value={opt.value}>
                {opt.label}
              </option>
            ))}
          </select>
        </div>

        <Button variant="primary" onClick={() => setAddOpen((prev) => !prev)}>
          <Plus aria-hidden="true" className="size-4" />
          <span>Add memory</span>
        </Button>
      </div>

      {addOpen && (
        <div className="flex flex-col gap-2.5 rounded-card border border-border bg-surface p-3.5">
          <label htmlFor="new-memory-body" className="text-[13px] font-semibold text-muted-foreground">
            New memory
          </label>
          <textarea
            id="new-memory-body"
            aria-label="New memory text"
            className="min-h-[84px] w-full rounded-input border border-input bg-card p-2.5 text-[14px] text-foreground placeholder:text-muted-foreground"
            rows={3}
            maxLength={2000}
            placeholder="Record a reusable project fact or convention…"
            value={newDraft}
            onChange={(e) => setNewDraft(e.target.value)}
          />
          <div className="flex flex-wrap gap-2">
            <Button variant="primary" disabled={busy || !newDraft.trim()} onClick={() => void submitNewMemory()}>
              Save memory
            </Button>
            <Button
              variant="secondary"
              onClick={() => {
                setAddOpen(false)
                setNewDraft('')
              }}
            >
              Cancel
            </Button>
          </div>
        </div>
      )}

      {error && <CalmError message={error} actionLabel="Retry" onAction={() => setReloadNonce((n) => n + 1)} />}

      {statusMessage && (
        <p role="status" className="flex items-center gap-1.5 text-[13px] text-success">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
          <span>{statusMessage}</span>
        </p>
      )}

      {loading && !page ? (
        <p className="text-[14px] text-muted-foreground">Loading project memory…</p>
      ) : items.length === 0 ? (
        <div className="flex flex-col items-start gap-3 rounded-card border border-border bg-surface p-6">
          <h3 className="font-serif text-[18px] font-medium text-foreground">
            {totalActiveEntries === 0 && !hasFilters ? 'No memories yet' : 'No matching memories'}
          </h3>
          <p className="text-[14px] text-muted-foreground">
            {totalActiveEntries === 0 && !hasFilters
              ? 'Memories are saved automatically after each assistant reply, or you can add one manually.'
              : 'No memories match your current search or filters.'}
          </p>
          <div className="flex flex-wrap gap-2">
            {totalActiveEntries === 0 && !hasFilters ? (
              <Button variant="primary" onClick={() => setAddOpen(true)}>
                <Plus aria-hidden="true" className="size-4" />
                <span>Add memory</span>
              </Button>
            ) : (
              hasFilters && (
                <Button variant="secondary" onClick={resetFilters}>
                  Reset filters
                </Button>
              )
            )}
          </div>
        </div>
      ) : (
        <div className="flex flex-col gap-4">
          <section aria-label="Project memories" className="flex flex-col gap-2.5">
            {items.map(renderCard)}
          </section>

          <nav
            aria-label="Memory pagination"
            className="flex flex-wrap items-center justify-between gap-2 border-t border-border pt-3 text-[13px] text-muted-foreground"
          >
            <span>
              Showing {rangeStart}–{rangeEnd} of {totalCount}
            </span>
            <div className="flex items-center gap-2">
              <Button
                variant="secondary"
                disabled={!canPrev || loading}
                onClick={() => setOffset((prev) => Math.max(0, prev - PAGE_SIZE))}
              >
                <ChevronLeft aria-hidden="true" className="size-4" />
                <span>Previous</span>
              </Button>
              <Button
                variant="secondary"
                disabled={!canNext || loading}
                onClick={() => setOffset((prev) => prev + PAGE_SIZE)}
              >
                <span>Next</span>
                <ChevronRight aria-hidden="true" className="size-4" />
              </Button>
            </div>
          </nav>
        </div>
      )}
    </div>
  )
}
