import { useEffect, useRef, useState } from 'react'
import { Terminal } from '@xterm/xterm'
import { FitAddon } from '@xterm/addon-fit'
import '@xterm/xterm/css/xterm.css'
import { AlertTriangle, CheckCircle2, Eye, Hourglass, RotateCcw, Square, XCircle } from 'lucide-react'
import { Button } from '../../components/Button'
import type { Realtime } from '../../lib/realtime'
import {
  getTerminalSnapshot,
  isTerminalActive,
  type TerminalDescriptor,
  type TerminalOutputChunk,
} from '../../lib/terminals'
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
  onInput: (terminalId: string, data: string) => void
  onResize: (terminalId: string, cols: number, rows: number) => void
  onHandBack?: (terminalId: string) => void
  onStop?: (terminalId: string) => void
}

/**
 * Interactive xterm.js view backed by a KanbanShift ConPTY terminal session (D33).
 * Syncs colors with Warm Paper / Warm Charcoal CSS tokens live, replays backend scrollback on attach
 * and SignalR reconnect, fits on container/window/dock resize, and forwards keystrokes directly.
 */
export function TerminalView({
  terminal,
  realtime,
  active,
  focusRequest = 0,
  onInput,
  onResize,
  onHandBack,
  onStop,
}: TerminalViewProps) {
  const hostRef = useRef<HTMLDivElement>(null)
  const termRef = useRef<Terminal | null>(null)
  const fitRef = useRef<FitAddon | null>(null)
  const lastOffsetRef = useRef<number>(0)
  const lastSizeRef = useRef<{ cols: number; rows: number }>({ cols: terminal.cols, rows: terminal.rows })
  const onInputRef = useRef(onInput)
  const onResizeRef = useRef(onResize)
  const [snapshotError, setSnapshotError] = useState<string | null>(null)

  useEffect(() => {
    onInputRef.current = onInput
    onResizeRef.current = onResize
  }, [onInput, onResize])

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
      fontSize: 12.5,
      lineHeight: 1.5,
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

    const writeChunk = (chunk: TerminalOutputChunk) => {
      if (disposed || chunk.endOffset <= lastOffsetRef.current) {
        return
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
      onInputRef.current(terminal.terminalId, data)
    })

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

  const isActiveProcess = isTerminalActive(terminal.status)
  const showReadOnlyBar = terminal.isReadOnly
  const showLeaseBar = !terminal.isReadOnly && terminal.holdsWorkspaceLease && isActiveProcess
  const showQueuedBar = terminal.status === 'queued' && !!terminal.waitingDetail
  const showEndedBar = !isActiveProcess

  return (
    <div
      className="flex min-h-0 flex-1 flex-col bg-card"
      data-terminal-view={terminal.terminalId}
      onClick={() => termRef.current?.focus()}
    >
      {(showReadOnlyBar || showLeaseBar || showQueuedBar || showEndedBar || snapshotError) && (
        <div className="flex shrink-0 flex-wrap items-center gap-2 border-b border-border bg-surface px-3 py-1.5 text-[12px]">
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

          {showEndedBar && (
            <span className="inline-flex items-center gap-1.5 text-muted-foreground">
              {terminal.status === 'failed' || (terminal.status === 'exited' && terminal.exitCode !== 0) ? (
                <XCircle aria-hidden="true" className="size-3.5 shrink-0 text-danger" />
              ) : (
                <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0 text-success" />
              )}
              <span>
                {terminal.status === 'failed'
                  ? terminal.errorDetail || 'Terminal failed'
                  : terminal.status === 'stopped'
                    ? 'Terminal stopped'
                    : terminal.exitCode === 0
                      ? 'Terminal exited'
                      : `Terminal exited (code ${terminal.exitCode ?? 'unknown'})`}
              </span>
            </span>
          )}

          {snapshotError && (
            <span role="alert" className="inline-flex items-center gap-1.5 text-danger">
              <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{snapshotError}</span>
            </span>
          )}

          <div className="ml-auto flex items-center gap-1.5">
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
                Hand back to workflow
              </Button>
            )}
            {isActiveProcess && !showLeaseBar && onStop && (
              <Button
                variant="ghost"
                onClick={(e) => {
                  e.stopPropagation()
                  onStop(terminal.terminalId)
                }}
                className="h-7 px-2.5 text-[12px]"
              >
                <Square aria-hidden="true" className="size-3" />
                Stop
              </Button>
            )}
          </div>
        </div>
      )}

      <div
        ref={hostRef}
        role="region"
        aria-label={`Terminal for ${terminal.ticketKey}`}
        className="min-h-0 flex-1 overflow-hidden bg-card px-2 py-1.5"
      />
    </div>
  )
}
