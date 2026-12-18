import { useCallback, useEffect, useRef, useState, useSyncExternalStore, type MouseEvent } from 'react'
import {
  AlertTriangle,
  ArrowDownToLine,
  Check,
  CheckCircle2,
  Copy,
  Eraser,
  Eye,
  FolderGit2,
  GitBranch,
  Hourglass,
  Loader2,
  Maximize2,
  Minimize2,
  Palette,
  RotateCcw,
  RotateCw,
  Shield,
  Square,
  X,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { Chip, type ChipTone } from '../../components/Chip'
import type { Realtime } from '../../lib/realtime'
import {
  isTerminalActive,
  normalizeTerminalDescriptor,
  terminalPermissionLabel,
  terminalProviderLabel,
  type TerminalDescriptor,
} from '../../lib/terminals'
import { effortLabel } from '../providers/ModelEffortPicker'
import { TerminalElapsedClock } from './TerminalElapsedClock'
import { defaultTerminalPool, type TerminalPool } from './terminalPool'
import type { TerminalSession } from './terminalSession'

export interface TerminalViewProps {
  terminal: TerminalDescriptor
  realtime: Realtime | null
  active: boolean
  focusRequest?: number
  branch?: string | null
  contextPercent?: number | null
  maximized?: boolean
  pool?: TerminalPool
  onDiagnostic?: (note: string) => void
  onToggleMaximize?: () => void
  onInput: (terminalId: string, data: string) => void
  onResize: (terminalId: string, cols: number, rows: number) => void
  onRestart?: (terminal: TerminalDescriptor) => void
  onHandBack?: (terminalId: string) => void
  onStop?: (terminalId: string) => void
  onClose?: (terminalId: string) => void
  onTerminalSync?: (terminal: TerminalDescriptor) => void
}

function terminalStatusChip(terminal: TerminalDescriptor): { tone: ChipTone; icon: LucideIcon; spin?: boolean; label: string } {
  if (terminal.status === 'running') {
    return { tone: 'running', icon: Loader2, spin: true, label: 'Running' }
  }

  if (terminal.status === 'starting') {
    return { tone: 'running', icon: Loader2, spin: true, label: 'Starting' }
  }

  if (terminal.status === 'queued') {
    return { tone: 'warning', icon: Hourglass, label: 'Queued' }
  }

  if (terminal.status === 'failed') {
    return { tone: 'danger', icon: XCircle, label: 'Failed' }
  }

  if (terminal.status === 'interrupted') {
    return { tone: 'warning', icon: AlertTriangle, label: 'Interrupted' }
  }

  if (terminal.status === 'stopped') {
    return { tone: 'neutral', icon: Square, label: 'Stopped' }
  }

  if (terminal.exitCode === 0) {
    return { tone: 'success', icon: CheckCircle2, label: 'Exited (code 0)' }
  }

  return {
    tone: 'danger',
    icon: XCircle,
    label: `Exited (code ${terminal.exitCode ?? 'unknown'})`,
  }
}

function compactWorkspaceName(workspacePath: string | null): string | null {
  if (!workspacePath) {
    return null
  }

  const trimmed = workspacePath.replace(/[\\/]+$/, '')
  const parts = trimmed.split(/[\\/]/)
  return parts[parts.length - 1] || trimmed
}

/**
 * Thin React shell over an imperative `TerminalSession` managed in `TerminalPool` (D33).
 * Mounts and attaches the pooled xterm instance only while active, detaching and unsubscribing on tab switch or collapse.
 */
export function TerminalView({
  terminal: rawTerminal,
  realtime,
  active,
  focusRequest = 0,
  branch = null,
  contextPercent = null,
  maximized = false,
  pool = defaultTerminalPool,
  onDiagnostic,
  onToggleMaximize,
  onInput,
  onResize,
  onRestart,
  onHandBack,
  onStop,
  onClose,
  onTerminalSync,
}: TerminalViewProps) {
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

  const hostRef = useRef<HTMLDivElement>(null)
  const sessionRef = useRef<TerminalSession | null>(null)
  const initialSizeRef = useRef({ cols: terminal.cols, rows: terminal.rows })
  const onInputRef = useRef(onInput)
  const onResizeRef = useRef(onResize)
  const onDiagnosticRef = useRef(onDiagnostic)
  const onTerminalSyncRef = useRef(onTerminalSync)
  const rawTerminalRef = useRef(rawTerminal)
  const statusRef = useRef(terminal.status)
  const [copiedWorkspace, setCopiedWorkspace] = useState(false)

  const isActiveProcess = isTerminalActive(terminal.status)
  const isActiveProcessRef = useRef(isActiveProcess)

  useEffect(() => {
    onInputRef.current = onInput
    onResizeRef.current = onResize
    onDiagnosticRef.current = onDiagnostic
    onTerminalSyncRef.current = onTerminalSync
    rawTerminalRef.current = rawTerminal
    statusRef.current = terminal.status
    isActiveProcessRef.current = isActiveProcess
  }, [onInput, onResize, onDiagnostic, onTerminalSync, rawTerminal, terminal.status, isActiveProcess])

  const subscribeSessionState = useCallback(
    (listener: () => void) => pool.subscribeSessionState(terminal.terminalId, listener),
    [pool, terminal.terminalId],
  )

  const getSessionState = useCallback(
    () => pool.getSessionState(terminal.terminalId),
    [pool, terminal.terminalId],
  )

  const sessionState = useSyncExternalStore(subscribeSessionState, getSessionState)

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

  const handleContextMenu = (e: MouseEvent<HTMLDivElement>) => {
    sessionRef.current?.handleContextMenu(e)
  }

  const handleCopyWorkspace = (e: MouseEvent<HTMLButtonElement>) => {
    e.stopPropagation()
    const value = terminal.workspacePath || branch

    if (!value) {
      return
    }

    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(value).catch(() => undefined)
    }

    setCopiedWorkspace(true)
    window.setTimeout(() => {
      setCopiedWorkspace(false)
    }, 1500)
  }

  const handleClearViewport = (e: MouseEvent<HTMLButtonElement>) => {
    e.stopPropagation()
    sessionRef.current?.clear()
  }

  const handleJumpToBottom = (e: MouseEvent<HTMLButtonElement>) => {
    e.stopPropagation()
    sessionRef.current?.scrollToBottom()
  }

  const statusChip = terminalStatusChip(terminal)
  const providerMetaParts = [
    terminalProviderLabel(terminal.provider),
    terminal.model?.trim() || null,
    terminal.effort?.trim() ? effortLabel(terminal.effort.trim()) : null,
  ].filter((part): part is string => Boolean(part))
  const permissionText = terminalPermissionLabel(terminal.permissionMode, terminal.isReadOnly)
  const workspaceBadgeLabel = branch || compactWorkspaceName(terminal.workspacePath)
  const roundedContext =
    contextPercent !== null && contextPercent !== undefined ? Math.max(0, Math.min(100, Math.round(contextPercent))) : null

  const showReadOnlyBar = terminal.isReadOnly
  const showLeaseBar = !terminal.isReadOnly && terminal.holdsWorkspaceLease && isActiveProcess
  const showQueuedBar = terminal.status === 'queued' && !!terminal.waitingDetail
  const showFailedDetail = terminal.status === 'failed' && !!terminal.errorDetail
  const showNoticeStrip = showReadOnlyBar || showLeaseBar || showQueuedBar || showFailedDetail || !!sessionState.snapshotError

  return (
    <div
      className="flex min-h-0 flex-1 flex-col bg-card"
      data-terminal-view={terminal.terminalId}
      onClick={() => sessionRef.current?.focus()}
    >
      {/* Rich Terminal Context Header Bar */}
      <div
        role="toolbar"
        aria-label={`Terminal controls for ${terminal.ticketKey}`}
        onClick={(e) => e.stopPropagation()}
        className="flex shrink-0 flex-wrap items-center gap-1.5 border-b border-border bg-surface px-3 py-1.5 text-[12px]"
      >
        <Chip tone={statusChip.tone} icon={statusChip.icon} spin={statusChip.spin} className="py-0 text-[12px]">
          {statusChip.label}
        </Chip>

        <span
          className="inline-flex max-w-[320px] items-center truncate rounded-pill border border-border bg-card px-2 py-0.5 text-[12px] font-medium text-foreground"
          title={providerMetaParts.join(' · ')}
        >
          {providerMetaParts.join(' · ')}
        </span>

        <span className="inline-flex items-center gap-1 rounded-pill border border-border bg-card px-2 py-0.5 text-[12px] text-muted-foreground">
          {terminal.isReadOnly ? (
            <Eye aria-hidden="true" className="size-3 shrink-0 text-primary" />
          ) : (
            <Shield aria-hidden="true" className="size-3 shrink-0 text-muted-foreground" />
          )}
          <span>{permissionText}</span>
        </span>

        {workspaceBadgeLabel && (
          <button
            type="button"
            onClick={handleCopyWorkspace}
            title={terminal.workspacePath ? `Copy workspace path: ${terminal.workspacePath}` : `Copy ${workspaceBadgeLabel}`}
            aria-label={copiedWorkspace ? 'Workspace copied' : `Copy workspace path ${workspaceBadgeLabel}`}
            className="inline-flex max-w-[260px] cursor-pointer items-center gap-1 rounded-pill border border-border bg-card px-2 py-0.5 font-mono text-[12px] text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
          >
            {branch ? (
              <GitBranch aria-hidden="true" className="size-3 shrink-0" />
            ) : (
              <FolderGit2 aria-hidden="true" className="size-3 shrink-0" />
            )}
            <span className="truncate">{workspaceBadgeLabel}</span>
            {copiedWorkspace ? (
              <Check aria-hidden="true" className="size-3 shrink-0 text-success" />
            ) : (
              <Copy aria-hidden="true" className="size-3 shrink-0 opacity-70" />
            )}
          </button>
        )}

        {sessionState.colorsLimited && (
          <span
            data-testid="terminal-colors-limited"
            title={sessionState.diagnosticNote ?? 'WebGL renderer unavailable; using DOM fallback'}
            className="inline-flex items-center gap-1 rounded-pill border border-warning/40 bg-warning/10 px-2 py-0.5 text-[12px] text-warning"
          >
            <Palette aria-hidden="true" className="size-3 shrink-0" />
            <span>Colors are limited</span>
          </span>
        )}

        <div className="ml-auto flex flex-wrap items-center gap-1">
          <TerminalElapsedClock
            startedAt={terminal.startedAt}
            createdAt={terminal.createdAt}
            endedAt={terminal.endedAt}
            isRunning={isActiveProcess}
            active={active}
          />

          {roundedContext !== null && (
            <span
              aria-label={`Context ${roundedContext}%`}
              title="Context window usage"
              className={`rounded-pill border border-border bg-card px-2 py-0.5 font-mono text-[12px] ${
                roundedContext > 70 ? 'text-warning' : 'text-muted-foreground'
              }`}
            >
              {roundedContext}%
            </span>
          )}

          {sessionState.isScrolledUp && (
            <Button variant="secondary" onClick={handleJumpToBottom} className="h-7 px-2 text-[12px]">
              <ArrowDownToLine aria-hidden="true" className="size-3.5" />
              <span>Jump to bottom</span>
            </Button>
          )}

          <Button
            variant="ghost"
            onClick={handleClearViewport}
            title="Clear terminal viewport"
            aria-label="Clear terminal viewport"
            className="h-7 px-2 text-[12px]"
          >
            <Eraser aria-hidden="true" className="size-3.5" />
            <span className="hidden md:inline">Clear</span>
          </Button>

          {onRestart && (
            <Button
              variant="ghost"
              onClick={(e) => {
                e.stopPropagation()
                onRestart(terminal)
              }}
              title="Restart terminal session"
              aria-label="Restart terminal"
              className="h-7 px-2 text-[12px]"
            >
              <RotateCw aria-hidden="true" className="size-3.5" />
              <span className="hidden md:inline">Restart</span>
            </Button>
          )}

          {showLeaseBar && onHandBack && (
            <Button
              variant="secondary"
              onClick={(e) => {
                e.stopPropagation()
                onHandBack(terminal.terminalId)
              }}
              className="h-7 px-2.5 text-[12px]"
            >
              <RotateCcw aria-hidden="true" className="size-3.5" />
              <span>Hand back to workflow</span>
            </Button>
          )}

          {onToggleMaximize && (
            <Button
              variant="icon"
              aria-label={maximized ? 'Restore terminal dock height' : 'Maximize terminal dock height'}
              title={maximized ? 'Restore dock height' : 'Maximize dock height'}
              onClick={(e) => {
                e.stopPropagation()
                onToggleMaximize()
              }}
              className="size-7"
            >
              {maximized ? <Minimize2 aria-hidden="true" className="size-3.5" /> : <Maximize2 aria-hidden="true" className="size-3.5" />}
            </Button>
          )}

          {isActiveProcess && onStop && (
            <Button
              variant="ghost"
              onClick={(e) => {
                e.stopPropagation()
                onStop(terminal.terminalId)
              }}
              title="Stop terminal process"
              className="h-7 px-2 text-[12px]"
            >
              <Square aria-hidden="true" className="size-3" />
              <span>Stop</span>
            </Button>
          )}

          {onClose && (
            <Button
              variant="icon"
              aria-label={`Close ${terminal.ticketKey} terminal`}
              title="Stop and close terminal tab"
              onClick={(e) => {
                e.stopPropagation()
                onClose(terminal.terminalId)
              }}
              className="size-7"
            >
              <X aria-hidden="true" className="size-3.5" />
            </Button>
          )}
        </div>
      </div>

      {showNoticeStrip && (
        <div
          onClick={(e) => e.stopPropagation()}
          className="flex shrink-0 flex-wrap items-center gap-3 border-b border-border bg-surface/70 px-3 py-1 text-[12px]"
        >
          {showReadOnlyBar && (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
              <Eye aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
              <span>Read-only review session · does not change the review verdict</span>
            </span>
          )}

          {showLeaseBar && (
            <span className="inline-flex items-center gap-1.5 text-warning">
              <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="text-foreground">Terminal open · workflow paused</span>
            </span>
          )}

          {showQueuedBar && (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
              <Hourglass aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
              <span>{terminal.waitingDetail}</span>
            </span>
          )}

          {showFailedDetail && (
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

      <div
        ref={hostRef}
        role="region"
        aria-label={`Terminal for ${terminal.ticketKey}`}
        onContextMenu={handleContextMenu}
        className="min-h-0 flex-1 overflow-hidden bg-card px-3 py-2"
      />
    </div>
  )
}
