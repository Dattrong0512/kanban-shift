import { memo, useCallback, useMemo, useState } from 'react'
import { Terminal } from 'lucide-react'
import { AgentDock, DOCK } from '../features/agents/AgentDock'
import { loadPersistedDockState, savePersistedDockState } from '../features/agents/dockPersistence'
import {
  dismissProjectTerminal,
  focusProjectTab,
  hideProjectTerminal,
  resizeProjectTerminal,
  restartProjectTerminal,
  sendProjectTerminalInput,
  startFreshProjectTerminal,
  useActiveTerminalTab,
  useProjectActivities,
  useTerminalFocusRequest,
  useVisibleTerminals,
} from '../features/agents/useProjectTerminals'
import { useTicket } from '../features/tickets/useTickets'
import { openProviderLogin, type ProviderKind } from '../features/providers/providerApi'
import type { Realtime } from '../lib/realtime'
import { isTerminalActive, type StartTerminalRequest, type TerminalDescriptor } from '../features/agents/terminalApi'

export interface DockContainerProps {
  projectId: string | null
  realtime: Realtime | null
  selectedTicketId: string | null
  /** Incremented by AppShell whenever an action (card click, setup start, terminal launch) should auto-expand the dock. */
  expandRequest: number
  /** When true (inside the ticket workspace overlay), fill the available pane height without changing saved dock height. */
  fillHeight?: boolean
  /**
   * When true (Board view with workspace overlay closed), hides the full bottom AgentDock so the Board stays unobstructed,
   * showing only a compact floating pill when background PTYs are active while keeping them alive.
   */
  boardHidden?: boolean
  /** Suppresses duplicate LiveStepStream inside Logs when ChatStream is already rendering it. */
  suppressLiveStream?: boolean
  onSelectTicket: (ticketId: string) => void
  onOpenTerminal: (ticketId: string, previous?: TerminalDescriptor) => void
  onResumeSessionInTerminal: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onRestartTerminal: (terminal: TerminalDescriptor) => void
  onHandBackTerminal: (terminalId: string) => Promise<void>
  onStopTerminal: (terminalId: string) => void
}

interface DockLayoutState {
  projectId: string | null
  height: number
  collapsed: boolean
}

function readLayoutForProject(projectId: string | null): DockLayoutState {
  const persisted = loadPersistedDockState(projectId)
  return {
    projectId,
    height: persisted.height ?? DOCK.initial,
    collapsed: persisted.collapsed ?? false,
  }
}

/**
 * Isolated terminal dock container.
 * Owns per-project persisted dock height and collapsed state locally (B26) so resizing or toggling
 * the dock never re-renders BoardWorkspace or Board. When `boardHidden` is true on the Board view,
 * collapses visually into a slim floating pill (`N terminals running`) while keeping active PTYs alive.
 */
export const DockContainer = memo(function DockContainer({
  projectId,
  realtime,
  selectedTicketId,
  expandRequest,
  fillHeight = false,
  boardHidden = false,
  suppressLiveStream = false,
  onSelectTicket,
  onOpenTerminal,
  onResumeSessionInTerminal,
  onRestartTerminal,
  onHandBackTerminal,
  onStopTerminal,
}: DockContainerProps) {
  const [layout, setLayout] = useState<DockLayoutState>(() => readLayoutForProject(projectId))
  const [handledExpandRequest, setHandledExpandRequest] = useState<number>(expandRequest)

  if (layout.projectId !== projectId) {
    setLayout(readLayoutForProject(projectId))
  }

  if (expandRequest !== handledExpandRequest) {
    setHandledExpandRequest(expandRequest)

    if (layout.collapsed) {
      setLayout((prev) => ({ ...prev, collapsed: false }))
      savePersistedDockState(projectId, { collapsed: false })
    }
  }

  const handleHeightChange = useCallback(
    (nextHeight: number) => {
      setLayout((prev) => ({ ...prev, height: nextHeight }))
      savePersistedDockState(projectId, { height: nextHeight })
    },
    [projectId],
  )

  const handleCollapsedChange = useCallback(
    (nextCollapsed: boolean) => {
      setLayout((prev) => ({ ...prev, collapsed: nextCollapsed }))
      savePersistedDockState(projectId, { collapsed: nextCollapsed })
    },
    [projectId],
  )

  const terminals = useVisibleTerminals(projectId)
  const activities = useProjectActivities(projectId)
  const activeTab = useActiveTerminalTab(projectId)
  const focusRequest = useTerminalFocusRequest(projectId)
  const selectedTicket = useTicket(projectId, selectedTicketId)

  const activeTerminals = useMemo(
    () => terminals.filter((t) => isTerminalActive(t.status)),
    [terminals],
  )

  const handleSelectTab = useCallback(
    (tabId: string) => {
      focusProjectTab(projectId, tabId)
    },
    [projectId],
  )

  const handleOpenTerminalForSelected = useCallback(() => {
    if (selectedTicketId) {
      onOpenTerminal(selectedTicketId)
    }
  }, [selectedTicketId, onOpenTerminal])

  const handleTerminalInput = useCallback(
    (terminalId: string, data: string) => {
      sendProjectTerminalInput(realtime, terminalId, data)
    },
    [realtime],
  )

  const handleTerminalResize = useCallback(
    (terminalId: string, cols: number, rows: number) => {
      resizeProjectTerminal(realtime, terminalId, cols, rows)
    },
    [realtime],
  )

  const handleHandBack = useCallback(
    (terminalId: string) => {
      void onHandBackTerminal(terminalId)
    },
    [onHandBackTerminal],
  )

  const handleDismissTerminal = useCallback(
    (terminalId: string) => {
      dismissProjectTerminal(projectId, terminalId)
    },
    [projectId],
  )

  const handleHideTerminal = useCallback(
    (terminalId: string) => {
      hideProjectTerminal(projectId, terminalId)
    },
    [projectId],
  )

  const handleSwitchModelEffort = useCallback(
    async (terminal: TerminalDescriptor, next: { model: string; effort: string }) => {
      await restartProjectTerminal(projectId, terminal, next)
    },
    [projectId],
  )

  const handleNewSession = useCallback(
    (terminal: TerminalDescriptor) => {
      if (!isTerminalActive(terminal.status)) {
        onOpenTerminal(terminal.ticketId, terminal)
        return
      }

      void startFreshProjectTerminal(projectId, terminal)
    },
    [projectId, onOpenTerminal],
  )

  const handleSignInProvider = useCallback(async (provider: ProviderKind) => {
    await openProviderLogin(provider)
  }, [])

  const handleJumpToRunning = useCallback(() => {
    const preferred =
      activeTerminals.find((t) => t.terminalId === activeTab) ??
      activeTerminals[0]

    if (preferred) {
      onSelectTicket(preferred.ticketId)
    }
  }, [activeTerminals, activeTab, onSelectTicket])

  const effectiveCollapsed = boardHidden ? true : fillHeight ? false : layout.collapsed

  return (
    <>
      <div
        className={
          boardHidden
            ? 'hidden'
            : fillHeight
              ? 'flex min-h-0 flex-1 flex-col [&>section]:h-full! [&>section]:min-h-0 [&>section]:flex-1 [&>section>[role=separator]]:hidden'
              : 'contents'
        }
      >
        <AgentDock
          terminals={terminals}
          activeTab={activeTab}
          onSelectTab={handleSelectTab}
          collapsed={effectiveCollapsed}
          onCollapsedChange={handleCollapsedChange}
          height={layout.height}
          onHeightChange={handleHeightChange}
          activities={activities}
          realtime={realtime}
          projectId={projectId}
          selectedTicketId={selectedTicketId}
          selectedTicketKey={selectedTicket?.issueKey ?? null}
          focusRequest={focusRequest}
          suppressLiveStream={suppressLiveStream}
          onSelectTicket={onSelectTicket}
          onOpenTerminalForSelected={handleOpenTerminalForSelected}
          onOpenTerminalForTicket={onOpenTerminal}
          onResumeSessionInTerminal={onResumeSessionInTerminal}
          onRestartTerminal={onRestartTerminal}
          onSwitchModelEffort={handleSwitchModelEffort}
          onNewSession={handleNewSession}
          onSignInProvider={handleSignInProvider}
          onTerminalInput={handleTerminalInput}
          onTerminalResize={handleTerminalResize}
          onHandBack={handleHandBack}
          onStopTerminal={onStopTerminal}
          onDismissTerminal={handleDismissTerminal}
          onHideTerminal={handleHideTerminal}
        />
      </div>

      {boardHidden && activeTerminals.length > 0 && (
        <div className="pointer-events-none fixed right-5 bottom-4 z-20 flex justify-end">
          <button
            type="button"
            data-testid="running-terminals-pill"
            onClick={handleJumpToRunning}
            aria-label={`${activeTerminals.length} ${activeTerminals.length === 1 ? 'terminal' : 'terminals'} running — jump back into workspace`}
            className="pointer-events-auto inline-flex h-9 cursor-pointer items-center gap-2 rounded-pill border border-border bg-card px-3.5 text-[12.5px] font-medium text-foreground shadow-card-drag transition-colors duration-150 hover:bg-muted"
          >
            <span aria-hidden="true" className="size-2 shrink-0 rounded-full bg-success" />
            <Terminal aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
            <span>
              {activeTerminals.length} {activeTerminals.length === 1 ? 'terminal' : 'terminals'} running
            </span>
          </button>
        </div>
      )}
    </>
  )
})
