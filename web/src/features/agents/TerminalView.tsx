import { useEffect, useRef, useState, type MouseEvent } from 'react'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import '@xterm/xterm/css/xterm.css'
import {
  AlertTriangle,
  ArrowDownToLine,
  Check,
  CheckCircle2,
  Clock,
  Copy,
  Eraser,
  Eye,
  FolderGit2,
  GitBranch,
  Hourglass,
  Loader2,
  Maximize2,
  Minimize2,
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
  getTerminalSnapshot,
  isTerminalActive,
  normalizeTerminalDescriptor,
  terminalPermissionLabel,
  terminalProviderLabel,
  type TerminalDescriptor,
  type TerminalOutputChunk,
} from '../../lib/terminals'
import { effortLabel } from '../providers/ModelEffortPicker'
import {
  createCspDocumentOverride,
  ensureGlobalStyleNonce,
  observeDocumentTheme,
  readTerminalFontFamily,
  readTerminalTheme,
} from './terminalTheme'

export interface TerminalViewProps {
  terminal: TerminalDescriptor
  realtime: Realtime | null
  active: boolean
  focusRequest?: number
  branch?: string | null
  contextPercent?: number | null
  maximized?: boolean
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

function formatDuration(elapsedMs: number): string {
  const totalSeconds = Math.max(0, Math.floor(elapsedMs / 1000))
  const hours = Math.floor(totalSeconds / 3600)
  const minutes = Math.floor((totalSeconds % 3600) / 60)
  const seconds = totalSeconds % 60
  const mm = String(minutes).padStart(2, '0')
  const ss = String(seconds).padStart(2, '0')

  if (hours > 0) {
    return `${hours}:${mm}:${ss}`
  }

  return `${mm}:${ss}`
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
 * Interactive xterm.js view backed by a KanbanShift ConPTY terminal session (D33).
 * Renders a rich context header bar, syncs Warm Charcoal / Warm Paper ANSI tokens live,
 * replays backend scrollback on attach and reconnect, fits on resize, and provides Windows Terminal clipboard ergonomics.
 */
export function TerminalView({
  terminal: rawTerminal,
  realtime,
  active,
  focusRequest = 0,
  branch = null,
  contextPercent = null,
  maximized = false,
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
  const termRef = useRef<Terminal | null>(null)
  const fitRef = useRef<FitAddon | null>(null)
  const lastOffsetRef = useRef<number>(0)
  const lastSizeRef = useRef<{ cols: number; rows: number }>({ cols: terminal.cols, rows: terminal.rows })
  const onInputRef = useRef(onInput)
  const onResizeRef = useRef(onResize)
  const onTerminalSyncRef = useRef(onTerminalSync)
  const rawTerminalRef = useRef(rawTerminal)
  const statusRef = useRef(terminal.status)
  const [snapshotError, setSnapshotError] = useState<string | null>(null)
  const [isScrolledUp, setIsScrolledUp] = useState(false)
  const [copiedWorkspace, setCopiedWorkspace] = useState(false)
  const [nowMs, setNowMs] = useState<number>(() => Date.now())

  const isActiveProcess = isTerminalActive(terminal.status)
  const isActiveProcessRef = useRef(isActiveProcess)

  useEffect(() => {
    onInputRef.current = onInput
    onResizeRef.current = onResize
    onTerminalSyncRef.current = onTerminalSync
    rawTerminalRef.current = rawTerminal
    statusRef.current = terminal.status
    isActiveProcessRef.current = isActiveProcess
  }, [onInput, onResize, onTerminalSync, rawTerminal, terminal.status, isActiveProcess])

  useEffect(() => {
    if (!isActiveProcess) {
      return undefined
    }

    const timer = window.setInterval(() => {
      setNowMs(Date.now())
    }, 1000)

    return () => {
      window.clearInterval(timer)
    }
  }, [isActiveProcess])

  useEffect(() => {
    const container = hostRef.current

    if (!container) {
      return undefined
    }

    let disposed = false
    let hydrated = false
    const pendingChunks: TerminalOutputChunk[] = []
    lastOffsetRef.current = 0

    ensureGlobalStyleNonce()
    const documentOverride = createCspDocumentOverride()

    const term = new Terminal({
      theme: readTerminalTheme(),
      fontFamily: readTerminalFontFamily(),
      fontSize: 13,
      lineHeight: 1.35,
      cursorBlink: true,
      scrollback: 10000,
      convertEol: false,
      ...(documentOverride ? { documentOverride } : {}),
    })
    const fitAddon = new FitAddon()
    term.loadAddon(fitAddon)
    term.open(container)

    termRef.current = term
    fitRef.current = fitAddon

    const updateScrollState = () => {
      if (disposed) {
        return
      }

      const activeBuf = term.buffer?.active

      if (!activeBuf) {
        return
      }

      setIsScrolledUp(activeBuf.viewportY < activeBuf.baseY)
    }

    const copySelection = (): boolean => {
      if (typeof term.hasSelection !== 'function' || !term.hasSelection()) {
        return false
      }

      const selectedText = typeof term.getSelection === 'function' ? term.getSelection() : ''

      if (!selectedText) {
        return false
      }

      if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
        void navigator.clipboard.writeText(selectedText).catch(() => undefined)
      }

      if (typeof term.clearSelection === 'function') {
        term.clearSelection()
      }

      return true
    }

    const pasteText = (text: string) => {
      if (disposed || !text || !isActiveProcessRef.current) {
        return
      }

      if (typeof term.paste === 'function') {
        term.paste(text)
      } else {
        onInputRef.current(terminal.terminalId, text)
      }
    }

    const pasteClipboard = (fallbackCtrlVOnImage: boolean) => {
      if (typeof navigator === 'undefined' || !navigator.clipboard?.readText) {
        if (fallbackCtrlVOnImage && !disposed && isActiveProcessRef.current) {
          onInputRef.current(terminal.terminalId, '\x16')
        }

        return
      }

      void navigator.clipboard
        .readText()
        .then((text) => {
          if (disposed) {
            return
          }

          if (text && text.length > 0) {
            pasteText(text)
            return
          }

          if (fallbackCtrlVOnImage && isActiveProcessRef.current) {
            // Empty text (e.g. image on clipboard): pass Ctrl+V (\x16) to the PTY so the CLI handles image paste.
            onInputRef.current(terminal.terminalId, '\x16')
          }
        })
        .catch(() => {
          if (fallbackCtrlVOnImage && !disposed && isActiveProcessRef.current) {
            onInputRef.current(terminal.terminalId, '\x16')
          }
        })
    }

    if (typeof term.attachCustomKeyEventHandler === 'function') {
      term.attachCustomKeyEventHandler((event: KeyboardEvent) => {
        const key = event.key.toLowerCase()

        if (event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && key === 'c') {
          event.preventDefault()

          if (event.type === 'keydown') {
            copySelection()
          }

          return false
        }

        if (event.ctrlKey && event.shiftKey && !event.altKey && !event.metaKey && key === 'v') {
          event.preventDefault()

          if (event.type === 'keydown') {
            pasteClipboard(false)
          }

          return false
        }

        if (event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey && key === 'v') {
          event.preventDefault()

          if (event.type === 'keydown') {
            pasteClipboard(true)
          }

          return false
        }

        if (event.ctrlKey && !event.shiftKey && !event.altKey && !event.metaKey && key === 'c') {
          if (typeof term.hasSelection === 'function' && term.hasSelection()) {
            event.preventDefault()

            if (event.type === 'keydown') {
              copySelection()
            }

            return false
          }

          // No text selected: let xterm forward SIGINT (\x03) directly to the PTY.
          return true
        }

        return true
      })
    }

    let resyncInFlight = false

    const applySnapshotDescriptor = (snapshotTerminal: TerminalDescriptor | undefined) => {
      if (!snapshotTerminal || disposed) {
        return
      }

      const normalized = normalizeTerminalDescriptor(snapshotTerminal)

      if (normalized.status !== statusRef.current || normalized.holdsWorkspaceLease !== rawTerminalRef.current.holdsWorkspaceLease) {
        statusRef.current = normalized.status
        isActiveProcessRef.current = isTerminalActive(normalized.status)
        setSnapshotSync({
          terminalId: terminal.terminalId,
          sourceProp: rawTerminalRef.current,
          synced: normalized,
        })
        onTerminalSyncRef.current?.(normalized)
      }
    }

    const writeChunk = (chunk: TerminalOutputChunk) => {
      if (disposed || chunk.endOffset <= lastOffsetRef.current) {
        return
      }

      if (statusRef.current !== 'running' && !resyncInFlight) {
        resyncInFlight = true
        void getTerminalSnapshot(terminal.terminalId, chunk.endOffset)
          .then((snap) => {
            applySnapshotDescriptor(snap.terminal)
          })
          .catch(() => undefined)
          .finally(() => {
            resyncInFlight = false
          })
      }

      let payload = chunk.data

      if (chunk.startOffset < lastOffsetRef.current) {
        const overlap = lastOffsetRef.current - chunk.startOffset

        if (overlap >= payload.length) {
          lastOffsetRef.current = chunk.endOffset
          return
        }

        payload = payload.slice(overlap)
      }

      if (payload.length > 0) {
        term.write(payload)
      }

      lastOffsetRef.current = chunk.endOffset
      updateScrollState()
    }

    const fitAndNotify = () => {
      if (disposed || container.clientWidth <= 0 || container.clientHeight <= 0) {
        return
      }

      try {
        fitAddon.fit()
      } catch {
        return
      }

      const cols = term.cols
      const rows = term.rows

      if (cols > 0 && rows > 0 && (cols !== lastSizeRef.current.cols || rows !== lastSizeRef.current.rows)) {
        lastSizeRef.current = { cols, rows }
        onResizeRef.current(terminal.terminalId, cols, rows)
      }
    }

    const dataDisposable = term.onData((data) => {
      if (!isActiveProcessRef.current) {
        return
      }

      onInputRef.current(terminal.terminalId, data)
    })

    const scrollDisposable = typeof term.onScroll === 'function' ? term.onScroll(updateScrollState) : null

    const stopThemeObserver = observeDocumentTheme(() => {
      if (!disposed) {
        term.options.theme = readTerminalTheme()
      }
    })

    const hydrate = async (afterOffset?: number) => {
      try {
        const snapshot = await getTerminalSnapshot(terminal.terminalId, afterOffset)

        if (disposed) {
          return
        }

        setSnapshotError(null)
        applySnapshotDescriptor(snapshot.terminal)

        if (afterOffset !== undefined && snapshot.truncated) {
          term.reset()
        }

        if (snapshot.scrollback.length > 0) {
          term.write(snapshot.scrollback)
        }

        lastOffsetRef.current = Math.max(lastOffsetRef.current, snapshot.endOffset)
        hydrated = true

        while (pendingChunks.length > 0) {
          const next = pendingChunks.shift()

          if (next) {
            writeChunk(next)
          }
        }

        updateScrollState()
      } catch {
        if (!disposed) {
          setSnapshotError('Could not load terminal scrollback.')
          hydrated = true
        }
      }
    }

    const unsubscribeOutput = realtime?.subscribeTerminal(terminal.terminalId, (chunk) => {
      if (!hydrated) {
        pendingChunks.push(chunk)
        return
      }

      writeChunk(chunk)
    })

    const offReconnected = realtime?.onReconnected(() => {
      void hydrate(lastOffsetRef.current)
    })

    void hydrate()

    const resizeObserver =
      typeof ResizeObserver !== 'undefined'
        ? new ResizeObserver(() => {
            fitAndNotify()
          })
        : null
    resizeObserver?.observe(container)

    const onWindowResize = () => {
      fitAndNotify()
    }

    window.addEventListener('resize', onWindowResize)
    fitAndNotify()

    return () => {
      disposed = true
      window.removeEventListener('resize', onWindowResize)
      resizeObserver?.disconnect()
      stopThemeObserver()
      unsubscribeOutput?.()
      offReconnected?.()
      scrollDisposable?.dispose()
      dataDisposable.dispose()
      term.dispose()
      termRef.current = null
      fitRef.current = null
    }
  }, [terminal.terminalId, realtime])

  // Fit and focus whenever this terminal tab becomes active or is explicitly focused.
  useEffect(() => {
    if (!active) {
      return
    }

    const container = hostRef.current
    const term = termRef.current
    const fitAddon = fitRef.current

    if (!container || !term || !fitAddon) {
      return
    }

    if (container.clientWidth > 0 && container.clientHeight > 0) {
      try {
        fitAddon.fit()
        const cols = term.cols
        const rows = term.rows

        if (cols > 0 && rows > 0 && (cols !== lastSizeRef.current.cols || rows !== lastSizeRef.current.rows)) {
          lastSizeRef.current = { cols, rows }
          onResizeRef.current(terminal.terminalId, cols, rows)
        }
      } catch {
        // Ignore transient layout measurements while hidden.
      }
    }

    if (focusRequest > 0) {
      term.focus()
    }
  }, [active, focusRequest, terminal.terminalId])

  const handleContextMenu = (e: MouseEvent<HTMLDivElement>) => {
    const term = termRef.current

    if (!term) {
      return
    }

    e.preventDefault()

    if (typeof term.hasSelection === 'function' && term.hasSelection()) {
      const selected = typeof term.getSelection === 'function' ? term.getSelection() : ''

      if (selected && typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
        void navigator.clipboard.writeText(selected).catch(() => undefined)
      }

      if (typeof term.clearSelection === 'function') {
        term.clearSelection()
      }

      return
    }

    if (!isActiveProcessRef.current) {
      return
    }

    if (typeof navigator !== 'undefined' && navigator.clipboard?.readText) {
      void navigator.clipboard
        .readText()
        .then((text) => {
          const currentTerm = termRef.current

          if (text && text.length > 0 && currentTerm && isActiveProcessRef.current) {
            if (typeof currentTerm.paste === 'function') {
              currentTerm.paste(text)
            } else {
              onInputRef.current(terminal.terminalId, text)
            }
          }
        })
        .catch(() => undefined)
    }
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

    if (termRef.current && typeof termRef.current.clear === 'function') {
      termRef.current.clear()
      setIsScrolledUp(false)
    }
  }

  const handleJumpToBottom = (e: MouseEvent<HTMLButtonElement>) => {
    e.stopPropagation()

    if (termRef.current && typeof termRef.current.scrollToBottom === 'function') {
      termRef.current.scrollToBottom()
      setIsScrolledUp(false)
    }
  }

  const statusChip = terminalStatusChip(terminal)
  const providerMetaParts = [
    terminalProviderLabel(terminal.provider),
    terminal.model?.trim() || null,
    terminal.effort?.trim() ? effortLabel(terminal.effort.trim()) : null,
  ].filter((part): part is string => Boolean(part))
  const permissionText = terminalPermissionLabel(terminal.permissionMode, terminal.isReadOnly)
  const workspaceBadgeLabel = branch || compactWorkspaceName(terminal.workspacePath)
  const startReference = terminal.startedAt ?? terminal.createdAt
  const endReference = isActiveProcess ? nowMs : (terminal.endedAt ?? nowMs)
  const elapsedText = formatDuration(Math.max(0, endReference - startReference))
  const roundedContext =
    contextPercent !== null && contextPercent !== undefined ? Math.max(0, Math.min(100, Math.round(contextPercent))) : null

  const showReadOnlyBar = terminal.isReadOnly
  const showLeaseBar = !terminal.isReadOnly && terminal.holdsWorkspaceLease && isActiveProcess
  const showQueuedBar = terminal.status === 'queued' && !!terminal.waitingDetail
  const showFailedDetail = terminal.status === 'failed' && !!terminal.errorDetail
  const showNoticeStrip = showReadOnlyBar || showLeaseBar || showQueuedBar || showFailedDetail || !!snapshotError

  return (
    <div
      className="flex min-h-0 flex-1 flex-col bg-card"
      data-terminal-view={terminal.terminalId}
      onClick={() => termRef.current?.focus()}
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

        <div className="ml-auto flex flex-wrap items-center gap-1">
          <span
            aria-label={`Elapsed ${elapsedText}`}
            title="Session duration"
            className="inline-flex items-center gap-1 px-1.5 font-mono text-[12px] text-muted-foreground"
          >
            <Clock aria-hidden="true" className="size-3 shrink-0" />
            <span>{elapsedText}</span>
          </span>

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

          {isScrolledUp && (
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

          {snapshotError && (
            <span role="alert" className="inline-flex items-center gap-1.5 text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{snapshotError}</span>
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
