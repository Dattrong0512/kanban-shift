import {
  lazy,
  memo,
  Suspense,
  useCallback,
  useEffect,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type MouseEvent,
  type ReactNode,
} from 'react'
import { AlertTriangle } from 'lucide-react'
import { Button } from '../../components/Button'
import { ResizeHandle } from '../../components/ResizeHandle'
import type { AgentSummary } from '../../lib/agents'
import { openProviderLogin, type ProviderKind, type ProviderStatus } from '../../lib/providers'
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
import { ACTIVITY_TAB_ID, DOCK, LOGS_TAB_ID } from './dockPersistence'
import { DockTabBar } from './DockTabBar'
import { SessionEndedBar } from './SessionEndedBar'
import { TerminalInfoStrip } from './TerminalInfoStrip'
import { disposePooledTerminal } from './terminalPoolRegistry'
import type { TerminalSessionState } from './terminalSession'
import type { TerminalSurfaceActions } from './TerminalSurface'
import { useDockProviderStatus, useSyncDockProviders } from './useDockProviders'

export { ACTIVITY_TAB_ID, DOCK, LOGS_TAB_ID }

const LazyTicketLogs = lazy(() => import('../tickets/TicketLogs').then((m) => ({ default: m.TicketLogs })))
const LazyTerminalView = lazy(() => import('./TerminalView').then((m) => ({ default: m.TerminalView })))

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
  providers?: ReadonlyMap<ProviderKind, ProviderStatus>
  focusRequest?: number
  onSelectTicket?: (ticketId: string) => void
  onOpenTerminalForSelected?: () => void
  onOpenTerminalForTicket?: (ticketId: string) => void
  onResumeSessionInTerminal?: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onRestartTerminal?: (terminal: TerminalDescriptor) => void
  onSwitchModelEffort?: (terminal: TerminalDescriptor, next: { model: string; effort: string }) => Promise<void> | void
  onNewSession?: (terminal: TerminalDescriptor) => void
  onSignInProvider?: (provider: ProviderKind) => Promise<void>
  onTerminalInput: (terminalId: string, data: string) => void
  onTerminalResize: (terminalId: string, cols: number, rows: number) => void
  onHandBack?: (terminalId: string) => void
  onStopTerminal?: (terminalId: string) => void
  onDismissTerminal?: (terminalId: string) => void
  onHideTerminal?: (terminalId: string) => void
  /** Grouped terminal tab IDs shown underlined in `--primary`. */
  groupedTerminalIds?: ReadonlySet<string>
  /** Invoked on Ctrl+click / Meta+click of a terminal tab (never Activity or Logs). */
  onToggleTerminalGroup?: (terminalId: string) => void
  /** Optional extra controls placed in the dock tab bar. */
  tabBarActions?: ReactNode
}

/**
 * Redesigned bottom terminal dock sitting beneath the Board/Changes canvas (Section 3.1, D33).
 * Composes DockTabBar (with SessionsMenu), Activity/Logs tabs, lazy-loaded TerminalSurface,
 * 28px TerminalInfoStrip, and SessionEndedBar, plus keyboard shortcuts (Alt+1..9, Alt+`, Ctrl+Shift+F).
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
  providers,
  focusRequest = 0,
  onSelectTicket,
  onOpenTerminalForSelected,
  onOpenTerminalForTicket,
  onResumeSessionInTerminal,
  onRestartTerminal,
  onSwitchModelEffort,
  onNewSession,
  onSignInProvider,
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
  const [syncedById, setSyncedById] = useState<Map<string, { source: TerminalDescriptor; synced: TerminalDescriptor }>>(
    () => new Map(),
  )

  // Restore a previously hidden running terminal when the user refocuses it (e.g., clicking its board card).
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

  useSyncDockProviders(providers === undefined && terminals.length > 0, realtime)

  const openTerminalIds = useMemo(() => terminals.map((t) => t.terminalId), [terminals])
  const broadcast = useBroadcastGroup(openTerminalIds)
  const externallyControlledBroadcast = groupedTerminalIds !== undefined || onToggleTerminalGroup !== undefined
  const effectiveGroupedIds = groupedTerminalIds ?? broadcast.groupedIds
  const effectiveToggleGroup = onToggleTerminalGroup ?? broadcast.toggleTab
  const isBroadcastActive = externallyControlledBroadcast
    ? effectiveGroupedIds.size > 1
    : broadcast.broadcastEnabled && effectiveGroupedIds.size > 0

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

  const handleHeightDragStart = useCallback(() => {
    if (dockRef.current) {
      dockRef.current.dataset.dockResizing = 'true'
    }
  }, [])

  const handleHeightDrag = useCallback((nextHeight: number) => {
    // Mutate dock height directly on the DOM during pointer drag so React does not re-render per pointermove.
    if (dockRef.current) {
      dockRef.current.style.height = `${nextHeight}px`
    }
  }, [])

  const handleHeightDragEnd = useCallback(() => {
    if (dockRef.current) {
      delete dockRef.current.dataset.dockResizing
    }

    if (typeof window !== 'undefined') {
      window.dispatchEvent(new Event('kanbanshift:dock-resize-end'))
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

  const handleToggleCollapsed = useCallback(() => {
    onCollapsedChange(!collapsed)
  }, [collapsed, onCollapsedChange])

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

  const handleFocusTerminal = useCallback(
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

  const handleSignIn = useCallback(
    async (provider: ProviderKind) => {
      if (onSignInProvider) {
        await onSignInProvider(provider)
        return
      }

      await openProviderLogin(provider)
    },
    [onSignInProvider],
  )

  const handleNewSession = useCallback(
    (terminal: TerminalDescriptor) => {
      if (onNewSession) {
        onNewSession(terminal)
        return
      }

      if (onOpenTerminalForTicket) {
        onOpenTerminalForTicket(terminal.ticketId)
        return
      }

      onOpenTerminalForSelected?.()
    },
    [onNewSession, onOpenTerminalForTicket, onOpenTerminalForSelected],
  )

  const handleNewSessionForTicket = useCallback(
    (ticketId: string) => {
      if (onOpenTerminalForTicket) {
        onOpenTerminalForTicket(ticketId)
        return
      }

      onOpenTerminalForSelected?.()
    },
    [onOpenTerminalForTicket, onOpenTerminalForSelected],
  )

  const handleDefaultSwitchModelEffort = useCallback(
    async (terminal: TerminalDescriptor, next: { model: string; effort: string }) => {
      if (onSwitchModelEffort) {
        await onSwitchModelEffort(terminal, next)
        return
      }

      if (onResumeSessionInTerminal) {
        await onResumeSessionInTerminal(terminal.ticketId, {
          provider: terminal.provider,
          profileId: terminal.profileId ?? undefined,
          model: next.model || undefined,
          effort: next.effort || undefined,
          permissionMode: terminal.permissionMode,
          role: terminal.role,
          cliSessionId: terminal.cliSessionId?.trim() || undefined,
          resumeSessionId: !terminal.cliSessionId?.trim() ? (terminal.resumedFromSessionId ?? undefined) : undefined,
          replaceTerminalId: isTerminalActive(terminal.status) ? terminal.terminalId : undefined,
        })
      }
    },
    [onSwitchModelEffort, onResumeSessionInTerminal],
  )

  const handleResumeEndedTerminal = useCallback(
    (terminal: TerminalDescriptor) => {
      if (onRestartTerminal) {
        onRestartTerminal(terminal)
        return
      }

      if (onResumeSessionInTerminal) {
        void onResumeSessionInTerminal(terminal.ticketId, {
          provider: terminal.provider,
          profileId: terminal.profileId ?? undefined,
          model: terminal.model ?? undefined,
          effort: terminal.effort ?? undefined,
          permissionMode: terminal.permissionMode,
          role: terminal.role,
          cliSessionId: terminal.cliSessionId?.trim() || undefined,
          resumeSessionId: !terminal.cliSessionId?.trim() ? (terminal.resumedFromSessionId ?? undefined) : undefined,
        })
      }
    },
    [onRestartTerminal, onResumeSessionInTerminal],
  )

  // Global dock keyboard shortcuts: Alt+` (collapse/expand) and Alt+1..9 (focus tab by index) (B26).
  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (!e.altKey || e.ctrlKey || e.metaKey || e.shiftKey) {
        return
      }

      if (e.key === '`' || e.code === 'Backquote') {
        e.preventDefault()
        onCollapsedChange(!collapsed)
        return
      }

      const digitMatch = /^[1-9]$/.exec(e.key) ?? /^Digit([1-9])$/.exec(e.code)

      if (!digitMatch) {
        return
      }

      const index = Number(digitMatch[1] ?? digitMatch[0])

      if (index === 1) {
        e.preventDefault()
        onSelectTab(ACTIVITY_TAB_ID)

        if (collapsed) {
          onCollapsedChange(false)
        }

        return
      }

      if (index === 2) {
        e.preventDefault()
        onSelectTab(LOGS_TAB_ID)

        if (collapsed) {
          onCollapsedChange(false)
        }

        return
      }

      const targetTerminal = terminals[index - 3]

      if (targetTerminal) {
        e.preventDefault()
        onSelectTab(targetTerminal.terminalId)

        if (collapsed) {
          onCollapsedChange(false)
        }
      }
    }

    window.addEventListener('keydown', onKeyDown)
    return () => {
      window.removeEventListener('keydown', onKeyDown)
    }
  }, [collapsed, onCollapsedChange, onSelectTab, terminals])

  const confirmCloseTerminal = confirmCloseId ? (allTerminals.find((t) => t.terminalId === confirmCloseId) ?? null) : null

  const effectiveTab =
    activeTab === ACTIVITY_TAB_ID || activeTab === LOGS_TAB_ID || terminals.some((t) => t.terminalId === activeTab)
      ? activeTab
      : ACTIVITY_TAB_ID

  const activeTerminal = terminals.find((t) => t.terminalId === effectiveTab) ?? null

  const handleTabClick = useCallback(
    (event: MouseEvent<HTMLButtonElement>, tabId: string, isTerminalTab: boolean) => {
      if (isTerminalTab && (event.ctrlKey || event.metaKey)) {
        event.preventDefault()
        effectiveToggleGroup(tabId)
        return
      }

      onSelectTab(tabId)

      if (collapsed) {
        onCollapsedChange(false)
      }
    },
    [effectiveToggleGroup, onSelectTab, collapsed, onCollapsedChange],
  )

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
          onDragStart={handleHeightDragStart}
          onDrag={handleHeightDrag}
          onDragEnd={handleHeightDragEnd}
          onChange={handleManualHeightChange}
          onDoubleClick={handleToggleMaximize}
        />
      )}

      <DockTabBar
        projectId={projectId}
        realtime={realtime}
        terminals={terminals}
        effectiveTab={effectiveTab}
        collapsed={collapsed}
        maximized={maximized}
        selectedTicketId={selectedTicketId}
        selectedTicketKey={selectedTicketKey}
        activeTerminal={activeTerminal}
        agentSummaries={agentSummaries}
        groupedTerminalIds={effectiveGroupedIds}
        isBroadcastActive={isBroadcastActive}
        onTabClick={handleTabClick}
        onCloseTerminal={handleCloseTerminal}
        onOpenTerminalForSelected={onOpenTerminalForSelected}
        onResumeSession={onResumeSessionInTerminal}
        onFocusTerminal={handleFocusTerminal}
        onSignIn={handleSignIn}
        onNewSessionForTicket={handleNewSessionForTicket}
        onToggleBroadcast={!externallyControlledBroadcast ? broadcast.toggleBroadcast : undefined}
        onToggleMaximize={handleToggleMaximize}
        onToggleCollapsed={handleToggleCollapsed}
        tabBarActions={tabBarActions}
      />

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
                    <span className="w-[62px] shrink-0 font-mono text-[12px] text-muted-foreground">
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
                  onFocusTerminal={handleFocusTerminal}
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
              providerProp={providers !== undefined ? (providers.get(t.provider) ?? null) : undefined}
              broadcastEnabled={!externallyControlledBroadcast && broadcast.broadcastEnabled}
              broadcastGroupedCount={effectiveGroupedIds.size}
              onToggleBroadcast={!externallyControlledBroadcast ? broadcast.toggleBroadcast : undefined}
              onInput={handleTerminalInput}
              onResize={onTerminalResize}
              onSwitchModelEffort={
                onSwitchModelEffort || onResumeSessionInTerminal ? handleDefaultSwitchModelEffort : undefined
              }
              onResumeTerminal={onRestartTerminal || onResumeSessionInTerminal ? handleResumeEndedTerminal : undefined}
              onNewSession={handleNewSession}
              onSignIn={handleSignIn}
              onHandBack={onHandBack}
              onStop={onStopTerminal}
              onClose={onDismissTerminal || onStopTerminal ? handleCloseTerminal : undefined}
              onFocusTerminal={handleFocusTerminal}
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
  providerProp?: ProviderStatus | null
  broadcastEnabled: boolean
  broadcastGroupedCount: number
  onToggleBroadcast?: () => void
  onInput: (terminalId: string, data: string) => void
  onResize: (terminalId: string, cols: number, rows: number) => void
  onSwitchModelEffort?: (terminal: TerminalDescriptor, next: { model: string; effort: string }) => Promise<void> | void
  onResumeTerminal?: (terminal: TerminalDescriptor) => void
  onNewSession: (terminal: TerminalDescriptor) => void
  onSignIn: (provider: ProviderKind) => Promise<void>
  onHandBack?: (terminalId: string) => void
  onStop?: (terminalId: string) => void
  onClose?: (terminalId: string) => void
  onFocusTerminal: (terminalId: string) => void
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
  providerProp,
  broadcastEnabled,
  broadcastGroupedCount,
  onToggleBroadcast,
  onInput,
  onResize,
  onSwitchModelEffort,
  onResumeTerminal,
  onNewSession,
  onSignIn,
  onHandBack,
  onStop,
  onClose,
  onFocusTerminal,
  onTerminalSync,
}: TerminalTabPanelProps) {
  const storeWorkflow = useWorkflowCard(workflowProp === undefined ? projectId : null, terminal.ticketId)
  const storeSummary = useAgentSummary(summaryProp === undefined ? projectId : null, terminal.ticketId)
  const storeProvider = useDockProviderStatus(terminal.provider)
  const ticketWorkflow = workflowProp !== undefined ? workflowProp : storeWorkflow
  const ticketSummary = summaryProp !== undefined ? summaryProp : storeSummary
  const providerStatus = providerProp !== undefined ? providerProp : storeProvider

  const surfaceActionsRef = useRef<TerminalSurfaceActions | null>(null)
  const [surfaceState, setSurfaceState] = useState<{ colorsLimited: boolean; diagnosticNote: string | null }>({
    colorsLimited: false,
    diagnosticNote: null,
  })

  const handleSessionStateChange = useCallback((state: TerminalSessionState) => {
    setSurfaceState((prev) => {
      if (prev.colorsLimited === state.colorsLimited && prev.diagnosticNote === state.diagnosticNote) {
        return prev
      }

      return {
        colorsLimited: state.colorsLimited,
        diagnosticNote: state.diagnosticNote,
      }
    })
  }, [])

  const handleOpenSearch = useCallback(() => {
    surfaceActionsRef.current?.openSearch()
  }, [])

  const handleClear = useCallback(() => {
    surfaceActionsRef.current?.clear()
  }, [])

  const isEnded = !isTerminalActive(terminal.status)
  const activeVisible = isSelected && !collapsed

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
          active={activeVisible}
          focusRequest={focusRequest}
          actionsRef={surfaceActionsRef}
          onInput={onInput}
          onResize={onResize}
          onTerminalSync={onTerminalSync}
          onSessionStateChange={handleSessionStateChange}
        />
      </Suspense>

      {isEnded && (
        <SessionEndedBar
          terminal={terminal}
          realtime={realtime}
          providerStatus={providerStatus}
          onResume={(t) => onResumeTerminal?.(t)}
          onSignIn={onSignIn}
          onNewSession={onNewSession}
          onClose={(id) => onClose?.(id)}
          onGoToOpenTerminal={onFocusTerminal}
        />
      )}

      <TerminalInfoStrip
        terminal={terminal}
        active={activeVisible}
        realtime={realtime}
        branch={ticketWorkflow?.branch ?? null}
        agentSummary={ticketSummary}
        providerStatus={providerStatus}
        colorsLimited={surfaceState.colorsLimited}
        diagnosticNote={surfaceState.diagnosticNote}
        broadcastEnabled={broadcastEnabled}
        broadcastGroupedCount={broadcastGroupedCount}
        hidePrimaryAction={isEnded}
        onSwitchModelEffort={onSwitchModelEffort}
        onHandBack={onHandBack}
        onResumeTerminal={onResumeTerminal}
        onSignIn={onSignIn}
        onOpenSearch={handleOpenSearch}
        onClear={handleClear}
        onToggleBroadcast={onToggleBroadcast}
        onNewSession={onNewSession}
        onStop={onStop}
      />
    </div>
  )
})
