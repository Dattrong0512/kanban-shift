import { memo, useCallback, useState } from 'react'
import { AgentDock, DOCK } from '../features/agents/AgentDock'
import {
  dismissProjectTerminal,
  focusProjectTab,
  hideProjectTerminal,
  resizeProjectTerminal,
  sendProjectTerminalInput,
  useActiveTerminalTab,
  useProjectActivities,
  useTerminalFocusRequest,
  useVisibleTerminals,
} from '../features/agents/useProjectTerminals'
import { useTicket } from '../features/tickets/useTickets'
import type { Realtime } from '../lib/realtime'
import type { StartTerminalRequest, TerminalDescriptor } from '../lib/terminals'

export interface DockContainerProps {
  projectId: string | null
  realtime: Realtime | null
  selectedTicketId: string | null
  /** Incremented by AppShell whenever an action (card click, setup start, terminal launch) should auto-expand the dock. */
  expandRequest: number
  onSelectTicket: (ticketId: string) => void
  onOpenTerminal: (ticketId: string) => void
  onResumeSessionInTerminal: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onRestartTerminal: (terminal: TerminalDescriptor) => void
  onHandBackTerminal: (terminalId: string) => Promise<void>
  onStopTerminal: (terminalId: string) => void
}

/**
 * Isolated bottom terminal dock container.
 * Owns dock height and collapsed state locally so resizing or toggling the dock never re-renders BoardWorkspace or Board.
 */
export const DockContainer = memo(function DockContainer({
  projectId,
  realtime,
  selectedTicketId,
  expandRequest,
  onSelectTicket,
  onOpenTerminal,
  onResumeSessionInTerminal,
  onRestartTerminal,
  onHandBackTerminal,
  onStopTerminal,
}: DockContainerProps) {
  const [dockHeight, setDockHeight] = useState<number>(DOCK.initial)
  const [dockCollapsed, setDockCollapsed] = useState<boolean>(false)
  const [handledExpandRequest, setHandledExpandRequest] = useState<number>(expandRequest)

  if (expandRequest !== handledExpandRequest) {
    setHandledExpandRequest(expandRequest)

    if (dockCollapsed) {
      setDockCollapsed(false)
    }
  }

  const terminals = useVisibleTerminals(projectId)
  const activities = useProjectActivities(projectId)
  const activeTab = useActiveTerminalTab(projectId)
  const focusRequest = useTerminalFocusRequest(projectId)
  const selectedTicket = useTicket(projectId, selectedTicketId)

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

  return (
    <AgentDock
      terminals={terminals}
      activeTab={activeTab}
      onSelectTab={handleSelectTab}
      collapsed={dockCollapsed}
      onCollapsedChange={setDockCollapsed}
      height={dockHeight}
      onHeightChange={setDockHeight}
      activities={activities}
      realtime={realtime}
      projectId={projectId}
      selectedTicketId={selectedTicketId}
      selectedTicketKey={selectedTicket?.issueKey ?? null}
      focusRequest={focusRequest}
      onSelectTicket={onSelectTicket}
      onOpenTerminalForSelected={handleOpenTerminalForSelected}
      onResumeSessionInTerminal={onResumeSessionInTerminal}
      onRestartTerminal={onRestartTerminal}
      onTerminalInput={handleTerminalInput}
      onTerminalResize={handleTerminalResize}
      onHandBack={handleHandBack}
      onStopTerminal={onStopTerminal}
      onDismissTerminal={handleDismissTerminal}
      onHideTerminal={handleHideTerminal}
    />
  )
})
