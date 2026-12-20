import {
  useCallback,
  useEffect,
  useRef,
  useState,
  useSyncExternalStore,
  type KeyboardEvent,
  type MouseEvent,
  type MutableRefObject,
} from 'react'
import {
  ArrowDownToLine,
  ChevronDown,
  ChevronUp,
  Eye,
  Hourglass,
  Search,
  X,
  XCircle,
} from 'lucide-react'
import { Button } from '../../components/Button'
import type { Realtime } from '../../lib/realtime'
import {
  isTerminalActive,
  normalizeTerminalDescriptor,
  type TerminalDescriptor,
} from '../../lib/terminals'
import { defaultTerminalPool, type TerminalPool } from './terminalPool'
import type { TerminalSession, TerminalSessionState } from './terminalSession'

export interface TerminalSurfaceActions {
  focus: () => void
  clear: () => void
  scrollToBottom: () => void
  openSearch: () => void
  closeSearch: () => void
}

export interface TerminalSurfaceProps {
  terminal: TerminalDescriptor
  realtime: Realtime | null
  active: boolean
  focusRequest?: number
  pool?: TerminalPool
  actionsRef?: MutableRefObject<TerminalSurfaceActions | null>
  onDiagnostic?: (note: string) => void
  onInput: (terminalId: string, data: string) => void
  onResize: (terminalId: string, cols: number, rows: number) => void
  onTerminalSync?: (terminal: TerminalDescriptor) => void
  onSessionStateChange?: (state: TerminalSessionState) => void
}

/**
 * Thin lazy-loaded xterm.js canvas + inline `Ctrl+Shift+F` SearchAddon bar taking all available vertical height.
 * Keeps `@xterm/*` strictly out of the initial entry bundle while attaching pooled sessions only while active.
 */
export function TerminalSurface({
  terminal: rawTerminal,
  realtime,
  active,
  focusRequest = 0,
  pool = defaultTerminalPool,
  actionsRef,
  onDiagnostic,
  onInput,
  onResize,
  onTerminalSync,
  onSessionStateChange,
}: TerminalSurfaceProps) {
  const propTerminal = normalizeTerminalDescriptor(rawTerminal)
  const [snapshotSync, setSnapshotSync] = useState<{
    terminalId: string
    sourceProp: TerminalDescriptor
    synced: TerminalDescriptor
  } | null>(null)
  const terminal =
    snapshotSync && snapshotSync.terminalId === propTerminal.terminalId && snapshotSync.sourceProp === rawTerminal
      ? snapshotSync.synced
      : propTerminal

  const [searchOpen, setSearchOpen] = useState(false)
  const [searchQuery, setSearchQuery] = useState('')
  const [caseSensitive, setCaseSensitive] = useState(false)
  const [searchMatched, setSearchMatched] = useState<boolean | null>(null)

  const hostRef = useRef<HTMLDivElement>(null)
  const searchInputRef = useRef<HTMLInputElement>(null)
  const sessionRef = useRef<TerminalSession | null>(null)
  const initialSizeRef = useRef({ cols: terminal.cols, rows: terminal.rows })
  const onInputRef = useRef(onInput)
  const onResizeRef = useRef(onResize)
  const onDiagnosticRef = useRef(onDiagnostic)
  const onTerminalSyncRef = useRef(onTerminalSync)
  const onSessionStateChangeRef = useRef(onSessionStateChange)
  const rawTerminalRef = useRef(rawTerminal)
  const statusRef = useRef(terminal.status)

  const isActiveProcess = isTerminalActive(terminal.status)
  const isActiveProcessRef = useRef(isActiveProcess)

  useEffect(() => {
    onInputRef.current = onInput
    onResizeRef.current = onResize
    onDiagnosticRef.current = onDiagnostic
    onTerminalSyncRef.current = onTerminalSync
    onSessionStateChangeRef.current = onSessionStateChange
    rawTerminalRef.current = rawTerminal
    statusRef.current = terminal.status
    isActiveProcessRef.current = isActiveProcess
  }, [
    onInput,
    onResize,
    onDiagnostic,
    onTerminalSync,
    onSessionStateChange,
    rawTerminal,
    terminal.status,
    isActiveProcess,
  ])

  const subscribeSessionState = useCallback(
    (listener: () => void) => pool.subscribeSessionState(terminal.terminalId, listener),
    [pool, terminal.terminalId],
  )

  const getSessionState = useCallback(
    () => pool.getSessionState(terminal.terminalId),
    [pool, terminal.terminalId],
  )

  const sessionState = useSyncExternalStore(subscribeSessionState, getSessionState)

  useEffect(() => {
    onSessionStateChangeRef.current?.(sessionState)
  }, [sessionState])

  const applySnapshotDescriptor = useCallback((snapshotTerminal: TerminalDescriptor) => {
    const normalized = normalizeTerminalDescriptor(snapshotTerminal)

    if (
      normalized.status !== statusRef.current ||
      normalized.holdsWorkspaceLease !== rawTerminalRef.current.holdsWorkspaceLease
    ) {
      statusRef.current = normalized.status
      isActiveProcessRef.current = isTerminalActive(normalized.status)
      setSnapshotSync({
        terminalId: normalized.terminalId,
        sourceProp: rawTerminalRef.current,
        synced: normalized,
      })
      onTerminalSyncRef.current?.(normalized)
    }
  }, [])

  useEffect(() => {
    if (!active) {
      sessionRef.current = null
      return undefined
    }

    const container = hostRef.current

    if (!container) {
      return undefined
    }

    const session = pool.acquire({
      terminalId: terminal.terminalId,
      cols: initialSizeRef.current.cols,
      rows: initialSizeRef.current.rows,
      realtime,
      onInput: (id, data) => onInputRef.current(id, data),
      onResize: (id, cols, rows) => onResizeRef.current(id, cols, rows),
      onDiagnostic: (note) => onDiagnosticRef.current?.(note),
      isProcessActive: () => isActiveProcessRef.current,
      onSnapshotTerminal: applySnapshotDescriptor,
    })

    sessionRef.current = session
    session.attach(container)
    session.setActive(true)

    return () => {
      session.setActive(false)
      session.detach()

      if (sessionRef.current === session) {
        sessionRef.current = null
      }
    }
  }, [active, terminal.terminalId, realtime, pool, applySnapshotDescriptor])

  useEffect(() => {
    if (!active || focusRequest <= 0) {
      return
    }

    sessionRef.current?.focus()
  }, [active, focusRequest, terminal.terminalId])

  const openSearch = useCallback(() => {
    setSearchOpen(true)
    queueMicrotask(() => {
      searchInputRef.current?.focus()
      searchInputRef.current?.select()
    })
  }, [])

  const closeSearch = useCallback(() => {
    setSearchOpen(false)
    setSearchMatched(null)
    sessionRef.current?.clearSearch()
    sessionRef.current?.focus()
  }, [])

  useEffect(() => {
    if (!actionsRef) {
      return undefined
    }

    const handle: TerminalSurfaceActions = {
      focus: () => sessionRef.current?.focus(),
      clear: () => sessionRef.current?.clear(),
      scrollToBottom: () => sessionRef.current?.scrollToBottom(),
      openSearch,
      closeSearch,
    }

    actionsRef.current = handle
    return () => {
      if (actionsRef.current === handle) {
        actionsRef.current = null
      }
    }
  }, [actionsRef, openSearch, closeSearch])

  useEffect(() => {
    if (!active) {
      return undefined
    }

    const onKeyDown = (e: globalThis.KeyboardEvent) => {
      if (e.ctrlKey && e.shiftKey && !e.altKey && !e.metaKey && e.key.toLowerCase() === 'f') {
        e.preventDefault()
        openSearch()
      }
    }

    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('keydown', onKeyDown)
    }
  }, [active, openSearch])

  const runFind = useCallback(
    (direction: 'next' | 'prev', query: string, nextCaseSensitive: boolean, incremental = false) => {
      const trimmed = query

      if (!trimmed) {
        sessionRef.current?.clearSearch()
        setSearchMatched(null)
        return
      }

      const opts = { caseSensitive: nextCaseSensitive, incremental }
      const found =
        direction === 'next'
          ? (sessionRef.current?.findNext(trimmed, opts) ?? false)
          : (sessionRef.current?.findPrevious(trimmed, opts) ?? false)
      setSearchMatched(found)
    },
    [],
  )

  const handleSearchInputChange = (nextValue: string) => {
    setSearchQuery(nextValue)
    runFind('next', nextValue, caseSensitive, true)
  }

  const handleSearchKeyDown = (e: KeyboardEvent<HTMLInputElement>) => {
    if (e.key === 'Escape') {
      e.preventDefault()
      e.stopPropagation()
      closeSearch()
      return
    }

    if (e.key === 'Enter') {
      e.preventDefault()
      runFind(e.shiftKey ? 'prev' : 'next', searchQuery, caseSensitive, false)
    }
  }

  const handleToggleCaseSensitive = () => {
    const next = !caseSensitive
    setCaseSensitive(next)

    if (searchQuery) {
      runFind('next', searchQuery, next, false)
    }
  }

  const handleContextMenu = (e: MouseEvent<HTMLDivElement>) => {
    sessionRef.current?.handleContextMenu(e)
  }

  const handleJumpToBottom = (e: MouseEvent<HTMLButtonElement>) => {
    e.stopPropagation()
    sessionRef.current?.scrollToBottom()
  }

  const showReadOnlyNotice = terminal.isReadOnly
  const showQueuedNotice = terminal.status === 'queued' && !!terminal.waitingDetail
  const showFailedNotice = terminal.status === 'failed' && !!terminal.errorDetail
  const showNotice = showReadOnlyNotice || showQueuedNotice || showFailedNotice || !!sessionState.snapshotError

  return (
    <div
      className="relative flex min-h-0 flex-1 flex-col bg-card"
      data-terminal-view={terminal.terminalId}
      onClick={() => {
        if (!searchOpen && !sessionState.transcript) {
          sessionRef.current?.focus()
        }
      }}
    >
      {showNotice && (
        <div
          onClick={(e) => e.stopPropagation()}
          className="flex shrink-0 flex-wrap items-center gap-3 border-b border-border bg-surface/70 px-3 py-1 text-[12px]"
        >
          {showReadOnlyNotice && (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
              <Eye aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
              <span>Read-only review session · does not change the review verdict</span>
            </span>
          )}

          {showQueuedNotice && (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
              <Hourglass aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>{terminal.waitingDetail}</span>
            </span>
          )}

          {showFailedNotice && (
            <span className="inline-flex items-center gap-1.5 text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{terminal.errorDetail}</span>
            </span>
          )}

          {sessionState.snapshotError && (
            <span role="alert" className="inline-flex items-center gap-1.5 text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{sessionState.snapshotError}</span>
            </span>
          )}
        </div>
      )}

      {searchOpen && (
        <div
          role="search"
          aria-label="Search terminal"
          onClick={(e) => e.stopPropagation()}
          className="absolute top-2 right-3 z-20 flex items-center gap-1 rounded-card border border-border bg-surface px-2 py-1 text-[12px] shadow-card-drag"
        >
          <Search aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
          <input
            ref={searchInputRef}
            type="text"
            value={searchQuery}
            onChange={(e) => handleSearchInputChange(e.target.value)}
            onKeyDown={handleSearchKeyDown}
            aria-label="Find in terminal"
            placeholder="Find in terminal…"
            className="h-6 w-[190px] rounded-input border border-input bg-card px-2 text-[12px] text-foreground placeholder:text-muted-foreground"
          />
          {searchQuery.length > 0 && searchMatched === false && (
            <span role="status" className="px-1 text-[12px] text-warning">
              No matches
            </span>
          )}
          <button
            type="button"
            aria-label="Match case"
            aria-pressed={caseSensitive}
            title="Match case"
            onClick={handleToggleCaseSensitive}
            className={`inline-flex h-6 cursor-pointer items-center justify-center rounded-pill px-1.5 font-mono text-[12px] transition-colors duration-150 ${
              caseSensitive
                ? 'bg-primary/15 font-semibold text-primary'
                : 'text-muted-foreground hover:bg-muted hover:text-foreground'
            }`}
          >
            Aa
          </button>
          <button
            type="button"
            aria-label="Previous match"
            title="Previous match (Shift+Enter)"
            disabled={!searchQuery}
            onClick={() => runFind('prev', searchQuery, caseSensitive, false)}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-pill text-muted-foreground hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
          >
            <ChevronUp aria-hidden="true" className="size-3.5" />
          </button>
          <button
            type="button"
            aria-label="Next match"
            title="Next match (Enter)"
            disabled={!searchQuery}
            onClick={() => runFind('next', searchQuery, caseSensitive, false)}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-pill text-muted-foreground hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
          >
            <ChevronDown aria-hidden="true" className="size-3.5" />
          </button>
          <button
            type="button"
            aria-label="Close terminal search"
            title="Close search (Esc)"
            onClick={closeSearch}
            className="inline-flex size-6 cursor-pointer items-center justify-center rounded-pill text-muted-foreground hover:bg-muted hover:text-foreground"
          >
            <X aria-hidden="true" className="size-3.5" />
          </button>
        </div>
      )}

      {sessionState.transcript && (
        <section
          aria-label="Read-only transcript"
          tabIndex={0}
          className="min-h-0 flex-1 overflow-y-auto px-4 py-2.5 text-[13px]"
        >
          <h3 className="font-semibold text-muted-foreground">Recent conversation · Read only</h3>
          {sessionState.transcript.length === 0 && <p>No transcript is available for this session.</p>}
          {sessionState.transcript.map((turn, index) => (
            <div key={index} className="mt-2 border-t border-border pt-2">
              <span className="font-medium capitalize text-muted-foreground">{turn.role}</span>
              <p className="whitespace-pre-wrap break-words">{turn.text}</p>
            </div>
          ))}
        </section>
      )}
      <div
        hidden={!!sessionState.transcript}
        ref={hostRef}
        role="region"
        aria-label={`Terminal for ${terminal.ticketKey}`}
        onContextMenu={handleContextMenu}
        className="min-h-0 flex-1 overflow-hidden bg-card px-3 py-1.5"
      />

      {sessionState.isScrolledUp && (
        <div className="pointer-events-none absolute right-3 bottom-2 z-10">
          <Button
            variant="secondary"
            onClick={handleJumpToBottom}
            className="pointer-events-auto h-7 px-2.5 text-[12px] shadow-card"
          >
            <ArrowDownToLine aria-hidden="true" className="size-3.5" />
            <span>Jump to bottom</span>
          </Button>
        </div>
      )}
    </div>
  )
}
