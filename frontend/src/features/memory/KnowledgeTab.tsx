import { useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState } from 'react'
import {
  Archive,
  BookOpen,
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  GitMerge,
  PencilLine,
  Plus,
  Search,
  Sparkles,
} from 'lucide-react'
import { Button, CalmError, FIELD_INPUT_CLASS } from '../../components'
import { AGENT_WORKFLOW_STEP_OPTIONS, formatStepScope } from '../../lib/agentLabels'
import { apiErrorMessage } from '../../lib/api'
import {
  findRelatedMemory,
  listMemoryPage,
  mutateMemory,
  parseMemorySources,
  type MemoryEntry,
  type MemoryPage,
  type MemoryState,
} from './memoryApi'

const PAGE_SIZE = 25

const DEFAULT_KINDS = ['manual', 'guide', 'convention', 'decision', 'test']

export interface KnowledgeTabProps {
  projectId: string
  query: string
  refreshKey: number
  onOpenTicket?: (ticketId: string) => void
  onCountsChange?: (counts: { pending: number; verified: number; archived: number }) => void
}

function isInteractiveInput(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) {
    return false
  }

  const tag = target.tagName
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') {
    return true
  }

  return target.isContentEditable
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
  const [showCandidate, setShowCandidate] = useState(true)
  const [showVerified, setShowVerified] = useState(true)
  const [showArchived, setShowArchived] = useState(false)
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
  const [focusedId, setFocusedId] = useState<string | null>(null)
  const [editingId, setEditingId] = useState<string | null>(null)
  const [editDraft, setEditDraft] = useState('')
  const [addOpen, setAddOpen] = useState(false)
  const [newDraft, setNewDraft] = useState('')
  const [related, setRelated] = useState<{ key: string; matches: MemoryEntry[] } | null>(null)

  const editAreaRef = useRef<HTMLTextAreaElement | null>(null)

  const activeStates = useMemo<MemoryState[]>(() => {
    const list: MemoryState[] = []

    if (showCandidate) {
      list.push('candidate')
    }

    if (showVerified) {
      list.push('verified')
    }

    if (showArchived) {
      list.push('archived')
    }

    return list
  }, [showCandidate, showVerified, showArchived])

  const stateKey = activeStates.join(',')
  const filterKey = `${projectId}|${query}|${stateKey}|${kindFilter}|${stepFilter}`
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
    if (activeStates.length === 0) {
      return
    }

    const controller = new AbortController()

    listMemoryPage(
      projectId,
      {
        q: query,
        states: activeStates,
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
  }, [projectId, query, stateKey, kindFilter, stepFilter, offset, reloadNonce, refreshKey, requestKey, activeStates, onCountsChange])

  const loading = activeStates.length > 0 && loadState.key !== requestKey
  const page = useMemo<MemoryPage | null>(
    () =>
      activeStates.length === 0
        ? {
            items: [],
            totalCount: 0,
            pendingCount: loadState.page?.pendingCount ?? 0,
            verifiedCount: loadState.page?.verifiedCount ?? 0,
            archivedCount: loadState.page?.archivedCount ?? 0,
            limit: PAGE_SIZE,
            offset: 0,
          }
        : loadState.page,
    [activeStates.length, loadState.page],
  )
  const error = mutationError ?? (activeStates.length > 0 ? loadState.error : null)

  const items = useMemo(() => page?.items ?? [], [page])

  const pendingItems = useMemo(() => items.filter((item) => item.state === 'candidate'), [items])
  const verifiedItems = useMemo(() => items.filter((item) => item.state === 'verified'), [items])
  const archivedItems = useMemo(() => items.filter((item) => item.state === 'archived'), [items])

  const orderedItems = useMemo(
    () => [...pendingItems, ...verifiedItems, ...archivedItems],
    [pendingItems, verifiedItems, archivedItems],
  )

  const effectiveFocusedId = useMemo(() => {
    if (focusedId && orderedItems.some((item) => item.id === focusedId)) {
      return focusedId
    }

    return orderedItems[0]?.id ?? null
  }, [focusedId, orderedItems])

  const availableKinds = useMemo(() => {
    const kinds = new Set<string>(DEFAULT_KINDS)
    for (const item of items) {
      if (item.kind) {
        kinds.add(item.kind)
      }
    }

    return [...kinds].sort((a, b) => a.localeCompare(b))
  }, [items])

  const runAction = useCallback(
    async (action: 'verify' | 'archive' | 'edit' | 'merge', entry: MemoryEntry, body?: string, target?: MemoryEntry) => {
      setBusy(true)
      setMutationError(null)
      setStatusMessage(null)

      try {
        setRelated(null)
        await mutateMemory(projectId, {
          action,
          id: entry.id,
          revision: entry.revision,
          body,
          targetId: target?.id,
          targetRevision: target?.revision,
        })

        if (action === 'edit') {
          setEditingId(null)
          setEditDraft('')
          setStatusMessage('Saved edits as candidate (verify before agent recall).')
        } else if (action === 'verify') {
          setStatusMessage('Memory verified and ready for agent recall.')
        } else if (action === 'archive') {
          setStatusMessage('Memory archived.')
        } else if (action === 'merge') {
          setStatusMessage('Memory merged and archived.')
        }

        setReloadNonce((n) => n + 1)
      } catch (err) {
        setMutationError(apiErrorMessage(err, 'Could not update memory entry.'))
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
      setStatusMessage('Added to review queue.')
      setReloadNonce((n) => n + 1)
    } catch (err) {
      setMutationError(apiErrorMessage(err, 'Could not add memory entry.'))
    } finally {
      setBusy(false)
    }
  }

  const handleFindRelated = async (entry: MemoryEntry) => {
    setBusy(true)
    setMutationError(null)
    setRelated(null)

    try {
      const matches = await findRelatedMemory(projectId, entry.id, entry.revision)
      setRelated({ key: `${entry.id}/${entry.revision}`, matches })
    } catch (err) {
      setMutationError(apiErrorMessage(err, 'Could not find similar entries.'))
    } finally {
      setBusy(false)
    }
  }

  const startEditing = useCallback((entry: MemoryEntry) => {
    setFocusedId(entry.id)
    setEditingId(entry.id)
    setEditDraft(entry.body)
    setStatusMessage(null)
    setMutationError(null)
  }, [])

  useEffect(() => {
    if (editingId && editAreaRef.current) {
      editAreaRef.current.focus()
    }
  }, [editingId])

  useLayoutEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.ctrlKey || event.metaKey || event.altKey) {
        return
      }

      if (event.key === 'Escape' && editingId) {
        event.preventDefault()
        setEditingId(null)
        setEditDraft('')
        return
      }

      if (isInteractiveInput(event.target) || busy) {
        return
      }

      const active = orderedItems.find((item) => item.id === effectiveFocusedId)
      if (!active) {
        return
      }

      const lower = event.key.toLowerCase()

      if (lower === 'j' || event.key === 'ArrowDown') {
        const index = orderedItems.findIndex((item) => item.id === active.id)
        if (index >= 0 && index + 1 < orderedItems.length) {
          event.preventDefault()
          setFocusedId(orderedItems[index + 1]!.id)
        }
        return
      }

      if (lower === 'k' || event.key === 'ArrowUp') {
        const index = orderedItems.findIndex((item) => item.id === active.id)
        if (index > 0) {
          event.preventDefault()
          setFocusedId(orderedItems[index - 1]!.id)
        }
        return
      }

      if (lower === 'v' && active.state !== 'verified') {
        event.preventDefault()
        void runAction('verify', active)
        return
      }

      if (lower === 'e') {
        event.preventDefault()
        startEditing(active)
        return
      }

      if (lower === 'a' && active.state !== 'archived') {
        event.preventDefault()
        void runAction('archive', active)
      }
    }

    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('keydown', onKeyDown)
    }
  }, [orderedItems, effectiveFocusedId, editingId, busy, runAction, startEditing])

  const totalProjectEntries = (page?.pendingCount ?? 0) + (page?.verifiedCount ?? 0) + (page?.archivedCount ?? 0)
  const hasFilters = query.trim().length > 0 || kindFilter.length > 0 || stepFilter.length > 0 || !showCandidate || !showVerified || showArchived
  const totalCount = page?.totalCount ?? 0
  const rangeStart = totalCount === 0 ? 0 : offset + 1
  const rangeEnd = Math.min(offset + items.length, totalCount)
  const canPrev = offset > 0
  const canNext = offset + PAGE_SIZE < totalCount

  const resetFilters = () => {
    setShowCandidate(true)
    setShowVerified(true)
    setShowArchived(false)
    setKindFilter('')
    setStepFilter('')
    setOffset(0)
  }

  const renderCard = (entry: MemoryEntry) => {
    const isFocused = effectiveFocusedId === entry.id
    const isEditing = editingId === entry.id
    const sources = parseMemorySources(entry.sources)
    const fileCount = entry.fileCount ?? sources.reduce((acc, s) => acc + (s.files?.length ?? 0), 0)
    const recallText = formatRecallUsage(entry)
    const sourceStep = entry.workflowStep ? formatStepScope(entry.workflowStep) : null

    return (
      <article
        key={entry.id}
        data-focused={isFocused ? 'true' : 'false'}
        onClick={() => setFocusedId(entry.id)}
        className={`flex flex-col gap-2.5 rounded-card border bg-card p-3.5 text-[13px] transition-colors ${
          isFocused ? 'border-primary shadow-card' : 'border-border'
        }`}
      >
        {isEditing ? (
          <div className="flex flex-col gap-2">
            <textarea
              ref={editAreaRef}
              aria-label="Edit memory text"
              className="min-h-[84px] w-full rounded-input border border-input bg-surface p-2.5 text-[14px] text-foreground"
              rows={3}
              maxLength={2000}
              value={editDraft}
              onChange={(e) => setEditDraft(e.target.value)}
            />
            <div className="flex flex-wrap items-center gap-2">
              <Button
                variant="primary"
                disabled={busy || !editDraft.trim()}
                onClick={() => void runAction('edit', entry, editDraft.trim())}
              >
                Save as candidate
              </Button>
              <Button
                variant="secondary"
                onClick={() => {
                  setEditingId(null)
                  setEditDraft('')
                }}
              >
                Cancel
              </Button>
            </div>
          </div>
        ) : (
          <p className="whitespace-pre-wrap break-words text-[14px] text-foreground">{entry.body}</p>
        )}

        <div className="flex flex-wrap items-center justify-between gap-2 text-[12.5px] text-muted-foreground">
          <div className="flex flex-wrap items-center gap-x-2 gap-y-1">
            <span className="inline-flex items-center gap-1">
              {entry.state === 'verified' ? (
                <CheckCircle2 aria-hidden="true" className="size-3.5 text-success" />
              ) : entry.state === 'archived' ? (
                <Archive aria-hidden="true" className="size-3.5" />
              ) : (
                <BookOpen aria-hidden="true" className="size-3.5 text-warning" />
              )}
              <span>{entry.state === 'candidate' ? 'To review' : entry.state === 'verified' ? 'Verified' : 'Archived'}</span>
            </span>

            {entry.ticketKey && (
              <>
                <span aria-hidden="true">·</span>
                <span>
                  From{' '}
                  {entry.ticketId && onOpenTicket ? (
                    <button
                      type="button"
                      className="font-mono text-link underline-offset-2 hover:underline"
                      title={entry.ticketTitle ?? entry.ticketKey}
                      onClick={(e) => {
                        e.stopPropagation()
                        onOpenTicket(entry.ticketId!)
                      }}
                    >
                      {entry.ticketKey}
                    </button>
                  ) : (
                    <span className="font-mono text-foreground" title={entry.ticketTitle ?? undefined}>
                      {entry.ticketKey}
                    </span>
                  )}
                </span>
              </>
            )}

            {sourceStep && (
              <>
                <span aria-hidden="true">·</span>
                <span>{sourceStep}</span>
              </>
            )}

            {fileCount > 0 && (
              <>
                <span aria-hidden="true">·</span>
                <span>{fileCount === 1 ? '1 file' : `${fileCount} files`}</span>
              </>
            )}

            <span aria-hidden="true">·</span>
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

          {!isEditing && (
            <fieldset disabled={busy} className="flex flex-wrap items-center gap-1.5">
              {entry.state !== 'verified' && (
                <Button variant="secondary" onClick={() => void runAction('verify', entry)} title="Verify (V)">
                  <CheckCircle2 aria-hidden="true" className="size-3.5 text-success" />
                  <span>Verify</span>
                  <kbd className="rounded bg-muted px-1 font-mono text-[11px] text-muted-foreground">V</kbd>
                </Button>
              )}
              <Button variant="secondary" onClick={() => startEditing(entry)} title="Edit (E)">
                <PencilLine aria-hidden="true" className="size-3.5" />
                <span>Edit</span>
                <kbd className="rounded bg-muted px-1 font-mono text-[11px] text-muted-foreground">E</kbd>
              </Button>
              {entry.state !== 'archived' && (
                <Button variant="secondary" onClick={() => void runAction('archive', entry)} title="Archive (A)">
                  <Archive aria-hidden="true" className="size-3.5" />
                  <span>Archive</span>
                  <kbd className="rounded bg-muted px-1 font-mono text-[11px] text-muted-foreground">A</kbd>
                </Button>
              )}
              {entry.state === 'verified' && (
                <Button variant="ghost" onClick={() => void handleFindRelated(entry)}>
                  <Search aria-hidden="true" className="size-3.5" />
                  <span>Similar</span>
                </Button>
              )}
            </fieldset>
          )}
        </div>

        {sources.length > 0 && (
          <details className="text-[12px] text-muted-foreground">
            <summary className="cursor-pointer text-link">Evidence ({sources.length})</summary>
            <div className="mt-1 flex flex-col gap-1">
              {sources.map((src) => (
                <p key={src.runId} className="break-words">
                  {src.evidence || 'Recorded from workflow run'}
                  {src.files && src.files.length > 0 ? ` · ${src.files.join(', ')}` : ''}
                </p>
              ))}
            </div>
          </details>
        )}

        {related?.key === `${entry.id}/${entry.revision}` && (
          <div className="rounded-card border border-border bg-muted p-3">
            <p role="status" className="text-[13px] text-foreground">
              {related.matches.length > 0
                ? 'Similar verified entries'
                : 'No suggestions. Check embedding settings or verify more entries.'}
            </p>
            {related.matches.map((target) => (
              <div key={target.id} className="mt-2 flex items-center justify-between gap-2">
                <p className="break-words text-[13px] text-foreground">{target.body}</p>
                <Button
                  variant="secondary"
                  disabled={busy}
                  onClick={() => {
                    if (window.confirm(`Archive this entry and transfer its sources to "${target.body}"?`)) {
                      void runAction('merge', entry, undefined, target)
                    }
                  }}
                >
                  <GitMerge aria-hidden="true" className="size-3.5" />
                  Merge into this
                </Button>
              </div>
            ))}
          </div>
        )}
      </article>
    )
  }

  return (
    <div className="grid grid-cols-1 gap-5 lg:grid-cols-[220px_minmax(0,1fr)]">
      <aside aria-label="Knowledge filters" className="flex flex-col gap-4 rounded-card border border-border bg-surface p-4 self-start">
        <div className="flex flex-col gap-2">
          <h2 className="text-[13px] font-semibold text-muted-foreground">State</h2>
          <label className="flex cursor-pointer items-center justify-between gap-2 text-[13px] text-foreground">
            <span className="flex items-center gap-2">
              <input
                type="checkbox"
                checked={showCandidate}
                onChange={(e) => setShowCandidate(e.target.checked)}
              />
              <span>To review</span>
            </span>
            <span className="font-mono text-[12px] text-muted-foreground">{page?.pendingCount ?? 0}</span>
          </label>
          <label className="flex cursor-pointer items-center justify-between gap-2 text-[13px] text-foreground">
            <span className="flex items-center gap-2">
              <input
                type="checkbox"
                checked={showVerified}
                onChange={(e) => setShowVerified(e.target.checked)}
              />
              <span>Verified</span>
            </span>
            <span className="font-mono text-[12px] text-muted-foreground">{page?.verifiedCount ?? 0}</span>
          </label>
          <label className="flex cursor-pointer items-center justify-between gap-2 text-[13px] text-foreground">
            <span className="flex items-center gap-2">
              <input
                type="checkbox"
                checked={showArchived}
                onChange={(e) => setShowArchived(e.target.checked)}
              />
              <span>Archived</span>
            </span>
            <span className="font-mono text-[12px] text-muted-foreground">{page?.archivedCount ?? 0}</span>
          </label>
        </div>

        <div className="flex flex-col gap-1.5">
          <label htmlFor="memory-kind-filter" className="text-[13px] font-semibold text-muted-foreground">
            Kind
          </label>
          <select
            id="memory-kind-filter"
            aria-label="Filter by kind"
            className={FIELD_INPUT_CLASS}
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
        </div>

        <div className="flex flex-col gap-1.5">
          <label htmlFor="memory-step-filter" className="text-[13px] font-semibold text-muted-foreground">
            Step
          </label>
          <select
            id="memory-step-filter"
            aria-label="Filter by step"
            className={FIELD_INPUT_CLASS}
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

        <p className="border-t border-border pt-3 text-[12px] text-muted-foreground">
          Shortcuts: <kbd className="font-mono">V</kbd> verify · <kbd className="font-mono">E</kbd> edit · <kbd className="font-mono">A</kbd> archive ·{' '}
          <kbd className="font-mono">J</kbd>/<kbd className="font-mono">K</kbd> move
        </p>
      </aside>

      <div className="flex min-w-0 flex-col gap-4">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <p className="text-[13px] text-muted-foreground">
            Only verified entries are recalled into agent briefs and MCP memory searches.
          </p>
          <Button variant="secondary" onClick={() => setAddOpen((prev) => !prev)}>
            <Plus aria-hidden="true" className="size-4" />
            Add memory
          </Button>
        </div>

        {addOpen && (
          <div className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3.5">
            <label htmlFor="new-memory-body" className="text-[13px] font-semibold text-muted-foreground">
              New project fact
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
                Save to review queue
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
        ) : orderedItems.length === 0 ? (
          <div className="flex flex-col items-start gap-3 rounded-card border border-border bg-surface p-6">
            <h3 className="font-serif text-[18px] font-medium text-foreground">
              {totalProjectEntries === 0 ? 'No memories yet' : 'No matching memories'}
            </h3>
            <p className="text-[14px] text-muted-foreground">
              {totalProjectEntries === 0
                ? 'Memories appear here after an agent finishes a step.'
                : 'No memories match your current search or filters.'}
            </p>
            <div className="flex flex-wrap gap-2">
              {totalProjectEntries === 0 ? (
                <Button variant="primary" onClick={() => setAddOpen(true)}>
                  <Plus aria-hidden="true" className="size-4" />
                  Add memory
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
          <div className="flex flex-col gap-5">
            {pendingItems.length > 0 && (
              <section aria-label="To review queue" className="flex flex-col gap-2.5">
                <div className="flex items-center justify-between gap-2">
                  <h3 className="text-[13px] font-semibold text-warning">To review · {page?.pendingCount ?? pendingItems.length}</h3>
                </div>
                <div className="flex flex-col gap-2.5">{pendingItems.map(renderCard)}</div>
              </section>
            )}

            {verifiedItems.length > 0 && (
              <section aria-label="Verified memories" className="flex flex-col gap-2.5">
                <h3 className="text-[13px] font-semibold text-muted-foreground">Verified</h3>
                <div className="flex flex-col gap-2.5">{verifiedItems.map(renderCard)}</div>
              </section>
            )}

            {archivedItems.length > 0 && (
              <section aria-label="Archived memories" className="flex flex-col gap-2.5">
                <h3 className="text-[13px] font-semibold text-muted-foreground">Archived</h3>
                <div className="flex flex-col gap-2.5">{archivedItems.map(renderCard)}</div>
              </section>
            )}

            <nav aria-label="Memory pagination" className="flex flex-wrap items-center justify-between gap-2 border-t border-border pt-3 text-[13px] text-muted-foreground">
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
          </div>
        )}
      </div>
    </div>
  )
}
