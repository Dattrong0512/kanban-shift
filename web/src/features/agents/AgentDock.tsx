import { lazy, memo, Suspense, useCallback, useEffect, useLayoutEffect, useMemo, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import {
  Activity,
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  Hourglass,
  Loader2,
  Plus,
  Radio,
  ScrollText,
  X,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { ResizeHandle } from '../../components/ResizeHandle'
import type { AgentSummary } from '../../lib/agents'
import type { Realtime } from '../../lib/realtime'
import {
  isTerminalActive,
  normalizeTerminalDescriptor,
  terminalRoleLabel,
  type StartTerminalRequest,
  type TerminalDescriptor,
} from '../../lib/terminals'
import type { WorkflowCard } from '../../lib/workflow'
import { useAgentSummary } from '../board/useAgentSummaries'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { formatActivityTime, type ActivityEntry } from './activityFeed'
import { useBroadcastGroup } from './broadcastGroup'
import { BroadcastToggleButton } from './BroadcastToggleButton'
import { disposePooledTerminal } from './terminalPoolRegistry'

const LazyTicketLogs = lazy(() => import('../tickets/TicketLogs').then((m) => ({ default: m.TicketLogs })))
const LazyTerminalView = lazy(() => import('./TerminalView').then((m) => ({ default: m.TerminalView })))

export const DOCK = { min: 120, max: 760, initial: 300, collapsedHeight: 40 } as const
export const ACTIVITY_TAB_ID = 'activity'
export const LOGS_TAB_ID = 'logs'

export interface AgentDockProps {
  terminals: readonly TerminalDescriptor[]
  activeTab: string
  onSelectTab: (tabId: string) => void
  collapsed: boolean
  onCollapsedChange: (collapsed: boolean) => void
  height: number
  onHeightChange: (height: number) => void
  activities: readonly ActivityEntry[]
  realtime: Realtime | null
  projectId?: string | null
  selectedTicketId?: string | null
  selectedTicketKey?: string | null
  workflows?: ReadonlyMap<string, WorkflowCard>
  agentSummaries?: ReadonlyMap<string, AgentSummary>
  focusRequest?: number
  onSelectTicket?: (ticketId: string) => void
  onOpenTerminalForSelected?: () => void
  onResumeSessionInTerminal?: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onRestartTerminal?: (terminal: TerminalDescriptor) => void
  onTerminalInput: (terminalId: string, data: string) => void
  onTerminalResize: (terminalId: string, cols: number, rows: number) => void
  onHandBack?: (terminalId: string) => void
  onStopTerminal?: (terminalId: string) => void
  onDismissTerminal?: (terminalId: string) => void
  onHideTerminal?: (terminalId: string) => void
  /** Phase 3 (@limits-broadcast): grouped terminal tab IDs shown underlined in `--primary`. */
  groupedTerminalIds?: ReadonlySet<string>
  /** Phase 3 (@limits-broadcast): invoked on Ctrl+click / Meta+click of a terminal tab (never Activity or Logs). */
  onToggleTerminalGroup?: (terminalId: string) => void
  /** Phase 3 (@limits-broadcast): optional controls placed next to the collapse button in the dock tab bar. */
  tabBarActions?: ReactNode
}

function terminalTabStatus(t: TerminalDescriptor): { icon: LucideIcon; tone: string; spin?: boolean; label: string } {
  if (t.status === 'running' || t.status === 'starting') {
    return { icon: Loader2, tone: 'text-running', spin: true, label: 'Running' }
  }

  if (t.status === 'queued') {
    return { icon: Hourglass, tone: 'text-warning', label: 'Waiting' }
  }

  if (t.status === 'interrupted') {
    return { icon: AlertTriangle, tone: 'text-warning', label: 'Interrupted' }
  }

  if (t.status === 'failed' || (t.status === 'exited' && t.exitCode !== 0)) {
    return { icon: AlertTriangle, tone: 'text-warning', label: 'Attention' }
  }

  if (t.status === 'exited') {
    return { icon: CheckCircle2, tone: 'text-success', label: 'Exited' }
  }

  return { icon: XCircle, tone: 'text-muted-foreground', label: 'Stopped' }
}

/**
 * Bottom terminal dock sitting beneath the Board/Changes canvas (D33).
 * Contains the project-wide Activity feed, selected-ticket Logs, plus one interactive xterm.js tab per ticket terminal.
 */
export function AgentDock({
  terminals: rawTerminals,
  activeTab,
  onSelectTab,
  collapsed,
  onCollapsedChange,
  height,
  onHeightChange,
  activities,
  realtime,
  projectId = null,
  selectedTicketId = null,
  selectedTicketKey = null,
  workflows,
  agentSummaries,
  focusRequest = 0,
  onSelectTicket,
  onOpenTerminalForSelected,
  onResumeSessionInTerminal,
  onRestartTerminal,
  onTerminalInput,
  onTerminalResize,
  onHandBack,
  onStopTerminal,
  onDismissTerminal,
  onHideTerminal,
  groupedTerminalIds,
  onToggleTerminalGroup,
  tabBarActions,
}: AgentDockProps) {
  const [hiddenTerminalIds, setHiddenTerminalIds] = useState<Set<string>>(() => new Set())
  const [seenFocusRequest, setSeenFocusRequest] = useState(focusRequest)
  const [confirmCloseId, setConfirmCloseId] = useState<string | null>(null)
  const [syncedById, setSyncedById] = useState<Map<string, { source: TerminalDescriptor; synced: TerminalDescriptor }>>(() => new Map())

  // If the user focuses a previously hidden running terminal (e.g. clicking its ticket card or "Go to open terminal"), restore the tab.
  if (focusRequest !== seenFocusRequest) {
    setSeenFocusRequest(focusRequest)

    if (hiddenTerminalIds.has(activeTab)) {
      const restored = new Set(hiddenTerminalIds)
      restored.delete(activeTab)
      setHiddenTerminalIds(restored)
    }
  }

  const allTerminals = useMemo(
    () =>
      rawTerminals.map((raw) => {
        const syncedEntry = syncedById.get(raw.terminalId)

        if (syncedEntry && syncedEntry.source === raw) {
          return syncedEntry.synced
        }

        return normalizeTerminalDescriptor(raw)
      }),
    [rawTerminals, syncedById],
  )
  const terminals = useMemo(
    () => allTerminals.filter((t) => !hiddenTerminalIds.has(t.terminalId)),
    [allTerminals, hiddenTerminalIds],
  )
  const openTerminalIds = useMemo(() => terminals.map((t) => t.terminalId), [terminals])
  const broadcast = useBroadcastGroup(openTerminalIds)
  const externallyControlledBroadcast = groupedTerminalIds !== undefined || onToggleTerminalGroup !== undefined
  const effectiveGroupedIds = groupedTerminalIds ?? broadcast.groupedIds
  const effectiveToggleGroup = onToggleTerminalGroup ?? broadcast.toggleTab
  const isBroadcastActive = externallyControlledBroadcast ? effectiveGroupedIds.size > 1 : broadcast.broadcastEnabled && effectiveGroupedIds.size > 0

  const [maximized, setMaximized] = useState(false)
  const restoreHeightRef = useRef<number>(height)
  const dockRef = useRef<HTMLElement | null>(null)
  const prevTerminalIdsRef = useRef<Set<string>>(new Set())

  useLayoutEffect(() => {
    if (dockRef.current) {
      dockRef.current.style.height = `${collapsed ? DOCK.collapsedHeight : height}px`
    }
  }, [collapsed, height])

  useEffect(() => {
    const currentSet = new Set(openTerminalIds)

    for (const id of prevTerminalIdsRef.current) {
      if (!currentSet.has(id)) {
        disposePooledTerminal(id)
      }
    }

    prevTerminalIdsRef.current = currentSet
  }, [openTerminalIds])

  const handleHeightDrag = useCallback((nextHeight: number) => {
    // Mutate dock height directly on the DOM during pointer drag so React does not re-render per pointermove.
    if (dockRef.current) {
      dockRef.current.style.height = `${nextHeight}px`
    }
  }, [])

  const handleManualHeightChange = useCallback(
    (nextHeight: number) => {
      setMaximized(false)
      onHeightChange(nextHeight)
    },
    [onHeightChange],
  )

  const handleToggleMaximize = useCallback(() => {
    if (maximized) {
      setMaximized(false)
      onHeightChange(restoreHeightRef.current)
      return
    }

    restoreHeightRef.current = height
    const viewportHeight = typeof window !== 'undefined' && window.innerHeight > 0 ? window.innerHeight : 900
    const targetHeight = Math.max(DOCK.initial, Math.min(DOCK.max, Math.round(viewportHeight * 0.75)))

    if (collapsed) {
      onCollapsedChange(false)
    }

    setMaximized(true)
    onHeightChange(targetHeight)
  }, [maximized, height, collapsed, onCollapsedChange, onHeightChange])

  const handleTerminalInput = useCallback(
    (terminalId: string, data: string) => {
      if (externallyControlledBroadcast) {
        onTerminalInput(terminalId, data)
        return
      }

      void broadcast.dispatchInput(terminalId, data, onTerminalInput)
    },
    [externallyControlledBroadcast, broadcast, onTerminalInput],
  )

  const performCloseTerminal = useCallback(
    (terminalId: string) => {
      setHiddenTerminalIds((prev) => {
        if (!prev.has(terminalId)) {
          return prev
        }

        const next = new Set(prev)
        next.delete(terminalId)
        return next
      })
      disposePooledTerminal(terminalId)

      if (onDismissTerminal) {
        onDismissTerminal(terminalId)
        return
      }

      onStopTerminal?.(terminalId)
    },
    [onDismissTerminal, onStopTerminal],
  )

  const handleCloseTerminal = useCallback(
    (terminalId: string) => {
      const target = allTerminals.find((t) => t.terminalId === terminalId)

      if (target && isTerminalActive(target.status)) {
        setConfirmCloseId(terminalId)
        return
      }

      performCloseTerminal(terminalId)
    },
    [allTerminals, performCloseTerminal],
  )

  const handleKeepRunning = useCallback(
    (terminalId: string) => {
      setConfirmCloseId(null)
      setHiddenTerminalIds((prev) => {
        const next = new Set(prev)
        next.add(terminalId)
        return next
      })
      onHideTerminal?.(terminalId)

      if (activeTab === terminalId) {
        const remaining = terminals.filter((t) => t.terminalId !== terminalId)
        const removedIndex = terminals.findIndex((t) => t.terminalId === terminalId)
        const nextTab =
          remaining.length === 0
            ? ACTIVITY_TAB_ID
            : (remaining[Math.min(Math.max(removedIndex, 0), remaining.length - 1)]?.terminalId ?? ACTIVITY_TAB_ID)
        onSelectTab(nextTab)
      }
    },
    [activeTab, terminals, onHideTerminal, onSelectTab],
  )

  const handleStopAndClose = useCallback(
    (terminalId: string) => {
      setConfirmCloseId(null)
      performCloseTerminal(terminalId)
    },
    [performCloseTerminal],
  )

  const handleFocusTerminalFromLogs = useCallback(
    (terminalId: string) => {
      setHiddenTerminalIds((prev) => {
        if (!prev.has(terminalId)) {
          return prev
        }

        const next = new Set(prev)
        next.delete(terminalId)
        return next
      })
      onSelectTab(terminalId)

      if (collapsed) {
        onCollapsedChange(false)
      }
    },
    [onSelectTab, collapsed, onCollapsedChange],
  )

  const handleTerminalSync = useCallback(
    (updated: TerminalDescriptor) => {
      const source = rawTerminals.find((t) => t.terminalId === updated.terminalId)

      if (!source) {
        return
      }

      setSyncedById((prev) => {
        const next = new Map(prev)
        next.set(updated.terminalId, { source, synced: updated })
        return next
      })
    },
    [rawTerminals],
  )

  const confirmCloseTerminal = confirmCloseId ? (allTerminals.find((t) => t.terminalId === confirmCloseId) ?? null) : null

  const effectiveTab =
    activeTab === ACTIVITY_TAB_ID || activeTab === LOGS_TAB_ID || terminals.some((t) => t.terminalId === activeTab)
      ? activeTab
      : ACTIVITY_TAB_ID

  const activeTerminal = terminals.find((t) => t.terminalId === effectiveTab) ?? null

  const handleTabClick = (event: MouseEvent<HTMLButtonElement>, tabId: string, isTerminalTab: boolean) => {
    if (isTerminalTab && (event.ctrlKey || event.metaKey)) {
      event.preventDefault()
      effectiveToggleGroup(tabId)
      return
    }

    onSelectTab(tabId)

    if (collapsed) {
      onCollapsedChange(false)
    }
  }

  const handleActivityTicketClick = (ticketId: string) => {
    onSelectTicket?.(ticketId)

    const ticketTerm = terminals.find((t) => t.ticketId === ticketId)

    if (ticketTerm) {
      onSelectTab(ticketTerm.terminalId)

      if (collapsed) {
        onCollapsedChange(false)
      }
    }
  }

  return (
    <section
      aria-label="Agent terminals"
      ref={(el) => {
        dockRef.current = el

        // Height via CSSOM (CSP style-src 'self' compatible; no inline style attribute).
        if (el) {
          el.style.height = `${collapsed ? DOCK.collapsedHeight : height}px`
        }
      }}
      className="flex shrink-0 flex-col border-t border-border bg-card"
    >
      {!collapsed && (
        <ResizeHandle
          orientation="horizontal"
          label="Resize terminal dock"
          value={height}
          min={DOCK.min}
          max={DOCK.max}
          onDrag={handleHeightDrag}
          onChange={handleManualHeightChange}
          onDoubleClick={handleToggleMaximize}
        />
      )}

      <div className="flex h-[38px] shrink-0 items-stretch gap-1 border-b border-border bg-surface px-2">
        <div role="tablist" aria-label="Terminal tabs" className="flex min-w-0 flex-1 items-stretch gap-0.5 overflow-x-auto">
          <button
            type="button"
            role="tab"
            id="dock-tab-activity"
            aria-selected={effectiveTab === ACTIVITY_TAB_ID}
            aria-controls="dock-panel-activity"
            onClick={(e) => handleTabClick(e, ACTIVITY_TAB_ID, false)}
            className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 whitespace-nowrap border-b-2 px-2.5 text-[12.5px] transition-colors duration-150 ease-out ${
              effectiveTab === ACTIVITY_TAB_ID
                ? 'border-primary font-semibold text-foreground'
                : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            <Activity aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Activity</span>
          </button>

          <button
            type="button"
            role="tab"
            id="dock-tab-logs"
            aria-selected={effectiveTab === LOGS_TAB_ID}
            aria-controls="dock-panel-logs"
            title={selectedTicketKey ? `Logs for ${selectedTicketKey}` : 'Selected ticket logs'}
            onClick={(e) => handleTabClick(e, LOGS_TAB_ID, false)}
            className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 whitespace-nowrap border-b-2 px-2.5 text-[12.5px] transition-colors duration-150 ease-out ${
              effectiveTab === LOGS_TAB_ID
                ? 'border-primary font-semibold text-foreground'
                : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            <ScrollText aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Logs</span>
          </button>

          {terminals.map((t) => {
            const selected = effectiveTab === t.terminalId
            const status = terminalTabStatus(t)
            const StatusIcon = status.icon
            const roleLabel = terminalRoleLabel(t)
            const isGrouped = effectiveGroupedIds.has(t.terminalId)

            return (
              <div
                key={t.terminalId}
                className={`inline-flex shrink-0 items-center border-b-2 transition-colors duration-150 ease-out ${
                  selected ? 'border-primary text-foreground' : 'border-transparent text-muted-foreground hover:text-foreground'
                }`}
              >
                <button
                  type="button"
                  role="tab"
                  id={`dock-tab-${t.terminalId}`}
                  aria-selected={selected}
                  aria-controls={`dock-panel-${t.terminalId}`}
                  data-terminal-tab={t.terminalId}
                  data-grouped={isGrouped ? 'true' : undefined}
                  title={`${t.ticketKey} · ${roleLabel} (${status.label}) — Ctrl+click to toggle broadcast group`}
                  onClick={(e) => handleTabClick(e, t.terminalId, true)}
                  className={`inline-flex h-full cursor-pointer items-center gap-1.5 whitespace-nowrap pl-2.5 pr-1 text-[12.5px] ${
                    selected ? 'font-semibold text-foreground' : 'font-medium text-muted-foreground hover:text-foreground'
                  }`}
                >
                  <StatusIcon
                    aria-hidden="true"
                    className={`size-3.5 shrink-0 ${status.tone} ${status.spin ? 'animate-spin motion-reduce:animate-none' : ''}`}
                  />
                  <span className={`font-mono ${isGrouped ? 'underline decoration-primary decoration-2 underline-offset-[3px]' : ''}`}>
                    {t.ticketKey}
                  </span>
                  {' · '}
                  <span className="text-[12px] font-normal text-muted-foreground">{roleLabel}</span>
                </button>
                <button
                  type="button"
                  aria-label={`Close ${t.ticketKey} · ${roleLabel} terminal`}
                  title="Close terminal"
                  onClick={(e) => {
                    e.stopPropagation()
                    handleCloseTerminal(t.terminalId)
                  }}
                  className="mr-1 inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
                >
                  <X aria-hidden="true" className="size-3" />
                </button>
              </div>
            )
          })}

          {onOpenTerminalForSelected && (
            <button
              type="button"
              disabled={!selectedTicketId}
              aria-label={selectedTicketKey ? `Open terminal for ${selectedTicketKey}` : 'Open terminal'}
              title={selectedTicketKey ? `Open terminal for ${selectedTicketKey}` : 'Select a ticket to open a terminal'}
              onClick={onOpenTerminalForSelected}
              className="ml-1 inline-flex size-7 shrink-0 self-center cursor-pointer items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
            >
              <Plus aria-hidden="true" className="size-3.5" />
            </button>
          )}
        </div>

        <div className="flex shrink-0 items-center gap-1 pl-1">
          {isBroadcastActive && (
            <span
              data-testid="broadcast-active-indicator"
              className="inline-flex h-6 shrink-0 items-center gap-1 rounded-pill bg-primary/15 px-2 text-[12px] font-medium text-primary"
            >
              <Radio aria-hidden="true" className="size-3 shrink-0" />
              <span>
                Broadcast · {effectiveGroupedIds.size} {effectiveGroupedIds.size === 1 ? 'tab' : 'tabs'}
              </span>
            </span>
          )}
          {activeTerminal && (onDismissTerminal || onStopTerminal) && (
            <Button
              variant="icon"
              aria-label={`Close ${activeTerminal.ticketKey} terminal tab`}
              title="Close active terminal tab"
              onClick={() => handleCloseTerminal(activeTerminal.terminalId)}
              className="size-7"
            >
              <X aria-hidden="true" className="size-3.5" />
            </Button>
          )}
          {!externallyControlledBroadcast && !tabBarActions && (
            <BroadcastToggleButton
              enabled={broadcast.broadcastEnabled}
              groupedCount={effectiveGroupedIds.size}
              onToggle={broadcast.toggleBroadcast}
            />
          )}
          {tabBarActions}
          <Button
            variant="icon"
            aria-label={collapsed ? 'Expand terminal dock' : 'Collapse terminal dock'}
            aria-expanded={!collapsed}
            onClick={() => onCollapsedChange(!collapsed)}
            className="size-7"
          >
            {collapsed ? <ChevronUp aria-hidden="true" className="size-4" /> : <ChevronDown aria-hidden="true" className="size-4" />}
          </Button>
        </div>
      </div>

      <div className={collapsed ? 'hidden' : 'flex min-h-0 flex-1 flex-col'}>
        <div
          id="dock-panel-activity"
          role="tabpanel"
          aria-labelledby="dock-tab-activity"
          className={effectiveTab === ACTIVITY_TAB_ID ? 'flex min-h-0 flex-1 flex-col overflow-y-auto px-4 py-2.5 text-[13px]' : 'hidden'}
        >
          {activities.length === 0 ? (
            <p className="text-[13px] text-muted-foreground">No recent activity yet.</p>
          ) : (
            <ol aria-label="Project activity" className="flex flex-col gap-0.5">
              {activities.map((entry) => {
                const interactive = Boolean(entry.ticketId && onSelectTicket)
                return (
                  <li
                    key={entry.id}
                    onClick={interactive ? () => handleActivityTicketClick(entry.ticketId!) : undefined}
                    className={`flex items-baseline gap-2.5 rounded-input px-1.5 py-0.5 ${
                      interactive ? 'cursor-pointer transition-colors duration-150 hover:bg-muted/60' : ''
                    }`}
                  >
                    <span className="w-[62px] shrink-0 font-mono text-[12px] text-subtle-foreground">
                      {formatActivityTime(entry.at)}
                    </span>
                    {interactive ? (
                      <button
                        type="button"
                        onClick={(e) => {
                          e.stopPropagation()
                          handleActivityTicketClick(entry.ticketId!)
                        }}
                        className="w-[92px] shrink-0 cursor-pointer truncate text-left font-mono text-[12.5px] font-medium text-foreground hover:text-primary"
                      >
                        {entry.ticketKey}
                      </button>
                    ) : (
                      <span className="w-[92px] shrink-0 truncate font-mono text-[12.5px] text-foreground">{entry.ticketKey}</span>
                    )}
                    <span className="min-w-0 flex-1 text-foreground">{entry.message}</span>
                  </li>
                )
              })}
            </ol>
          )}
        </div>

        <div
          id="dock-panel-logs"
          role="tabpanel"
          aria-labelledby="dock-tab-logs"
          className={effectiveTab === LOGS_TAB_ID ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}
        >
          {effectiveTab === LOGS_TAB_ID &&
            (selectedTicketId ? (
              <Suspense fallback={<p className="px-4 py-3 text-[13px] text-muted-foreground">Loading logs…</p>}>
                <LazyTicketLogs
                  key={selectedTicketId}
                  ticketId={selectedTicketId}
                  ticketKey={selectedTicketKey}
                  projectId={projectId}
                  realtime={realtime}
                  onOpenInTerminal={
                    onResumeSessionInTerminal ? (req) => onResumeSessionInTerminal(selectedTicketId, req) : undefined
                  }
                  onFocusTerminal={handleFocusTerminalFromLogs}
                />
              </Suspense>
            ) : (
              <p className="px-4 py-3 text-[13px] text-muted-foreground">Select a ticket on the board to view its logs.</p>
            ))}
        </div>

        {terminals.map((t) => {
          const isSelected = effectiveTab === t.terminalId

          return (
            <TerminalTabPanel
              key={t.terminalId}
              projectId={projectId}
              terminal={t}
              realtime={realtime}
              isSelected={isSelected}
              collapsed={collapsed}
              focusRequest={isSelected ? focusRequest : 0}
              workflowProp={workflows !== undefined ? (workflows.get(t.ticketId) ?? null) : undefined}
              summaryProp={agentSummaries !== undefined ? (agentSummaries.get(t.ticketId) ?? null) : undefined}
              maximized={maximized}
              onToggleMaximize={handleToggleMaximize}
              onInput={handleTerminalInput}
              onResize={onTerminalResize}
              onRestart={onRestartTerminal}
              onHandBack={onHandBack}
              onStop={onStopTerminal}
              onClose={onDismissTerminal || onStopTerminal ? handleCloseTerminal : undefined}
              onTerminalSync={handleTerminalSync}
            />
          )
        })}
      </div>

      <ActiveTabCloseDialog
        terminal={confirmCloseTerminal}
        onKeepRunning={handleKeepRunning}
        onStopAgent={handleStopAndClose}
        onCancel={() => setConfirmCloseId(null)}
      />
    </section>
  )
}

function ActiveTabCloseDialog({
  terminal,
  onKeepRunning,
  onStopAgent,
  onCancel,
}: {
  terminal: TerminalDescriptor | null
  onKeepRunning: (terminalId: string) => void
  onStopAgent: (terminalId: string) => void
  onCancel: () => void
}) {
  const keepRef = useRef<HTMLButtonElement>(null)
  const onCancelRef = useRef(onCancel)

  useEffect(() => {
    onCancelRef.current = onCancel
  }, [onCancel])

  useEffect(() => {
    if (!terminal) {
      return undefined
    }

    const previous = document.activeElement instanceof HTMLElement ? document.activeElement : null
    keepRef.current?.focus()

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape') {
        e.preventDefault()
        onCancelRef.current()
      }
    }

    document.addEventListener('keydown', onKey)
    return () => {
      document.removeEventListener('keydown', onKey)

      if (previous && previous.isConnected) {
        previous.focus()
      }
    }
  }, [terminal])

  if (!terminal) {
    return null
  }

  const label = `${terminal.ticketKey} · ${terminalRoleLabel(terminal)}`

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="close-terminal-dialog-title"
        aria-describedby="close-terminal-dialog-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-warning" />
          <div className="flex flex-col gap-1">
            <h2 id="close-terminal-dialog-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Close {label}?
            </h2>
            <p id="close-terminal-dialog-body" className="text-[13px] leading-relaxed text-muted-foreground">
              This terminal is still running. Keep it running in the background or stop the agent now.
            </p>
          </div>
        </div>

        <div className="flex flex-wrap justify-end gap-2 pt-1">
          <Button variant="ghost" onClick={onCancel} className="h-8 px-3 text-[12.5px]">
            Cancel
          </Button>
          <Button
            ref={keepRef}
            variant="secondary"
            onClick={() => onKeepRunning(terminal.terminalId)}
            className="h-8 px-3 text-[12.5px]"
          >
            Keep running
          </Button>
          <Button
            variant="primary"
            onClick={() => onStopAgent(terminal.terminalId)}
            className="h-8 px-3 text-[12.5px]"
          >
            Stop agent
          </Button>
        </div>
      </section>
    </div>
  )
}

interface TerminalTabPanelProps {
  projectId: string | null
  terminal: TerminalDescriptor
  realtime: Realtime | null
  isSelected: boolean
  collapsed: boolean
  focusRequest: number
  workflowProp?: WorkflowCard | null
  summaryProp?: AgentSummary | null
  maximized: boolean
  onToggleMaximize: () => void
  onInput: (terminalId: string, data: string) => void
  onResize: (terminalId: string, cols: number, rows: number) => void
  onRestart?: (terminal: TerminalDescriptor) => void
  onHandBack?: (terminalId: string) => void
  onStop?: (terminalId: string) => void
  onClose?: (terminalId: string) => void
  onTerminalSync?: (terminal: TerminalDescriptor) => void
}

const TerminalTabPanel = memo(function TerminalTabPanel({
  projectId,
  terminal,
  realtime,
  isSelected,
  collapsed,
  focusRequest,
  workflowProp,
  summaryProp,
  maximized,
  onToggleMaximize,
  onInput,
  onResize,
  onRestart,
  onHandBack,
  onStop,
  onClose,
  onTerminalSync,
}: TerminalTabPanelProps) {
  const storeWorkflow = useWorkflowCard(workflowProp === undefined ? projectId : null, terminal.ticketId)
  const storeSummary = useAgentSummary(summaryProp === undefined ? projectId : null, terminal.ticketId)
  const ticketWorkflow = workflowProp !== undefined ? workflowProp : storeWorkflow
  const ticketSummary = summaryProp !== undefined ? summaryProp : storeSummary

  return (
    <div
      id={`dock-panel-${terminal.terminalId}`}
      role="tabpanel"
      aria-labelledby={`dock-tab-${terminal.terminalId}`}
      className={isSelected ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}
    >
      <Suspense fallback={<div className="flex flex-1 items-center justify-center text-[13px] text-muted-foreground">Loading terminal…</div>}>
        <LazyTerminalView
          terminal={terminal}
          realtime={realtime}
          active={isSelected && !collapsed}
          focusRequest={focusRequest}
          branch={ticketWorkflow?.branch ?? null}
          contextPercent={ticketSummary?.contextPercent ?? null}
          maximized={maximized}
          onToggleMaximize={onToggleMaximize}
          onInput={onInput}
          onResize={onResize}
          onRestart={onRestart}
          onHandBack={onHandBack}
          onStop={onStop}
          onClose={onClose}
          onTerminalSync={onTerminalSync}
        />
      </Suspense>
    </div>
  )
})
