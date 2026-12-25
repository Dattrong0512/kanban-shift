import { memo, Suspense, useCallback, useRef, useState } from 'react'
import { ResizeHandle } from '../shared/ui/ResizeHandle'
import { useTicketTerminal } from '../features/agents/useProjectTerminals'
import type { Realtime } from '../lib/realtime'
import type { StartTerminalRequest } from '../features/agents/terminalApi'
import type { Column } from '../features/workflow/workflowApi'
import { TicketPanelScreen } from './ticketScreens'

export const PANEL = { min: 360, max: 760, initial: 480 } as const

export interface TicketPanelContainerProps {
  projectId: string | null
  selectedTicketId: string | null
  realtime: Realtime | null
  jiraConnected: boolean
  workflowRefreshKey: number
  /** When true (inside the ticket workspace overlay Info drawer), fill the host container without a resize handle or fixed width. */
  embedded?: boolean
  /** Suppresses duplicate LiveStepStream when ChatStream is already rendering it. */
  suppressLiveStream?: boolean
  onRemoved: () => void
  onTicketRefreshed: () => void
  onRequestStart: (ticketId: string) => void
  onStepStarted?: (ticketId: string, column: Column) => void
  onOpenTerminal: (ticketId: string) => void
  onCustomTerminalLaunch?: (ticketId: string) => void
  onOpenPermissionsSettings?: () => void
  onResumeSessionInTerminal: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onHandBackTerminal: (terminalId: string) => Promise<void>
  onOpenVerification?: () => void
  onOpenAgents?: () => void
}

/** Right overview panel container: owns panel width locally (direct DOM width during drag) and lazy-loads TicketPanel. */
export const TicketPanelContainer = memo(function TicketPanelContainer({
  projectId,
  selectedTicketId,
  realtime,
  jiraConnected,
  workflowRefreshKey,
  embedded = false,
  suppressLiveStream = false,
  onRemoved,
  onTicketRefreshed,
  onRequestStart,
  onStepStarted,
  onOpenTerminal,
  onCustomTerminalLaunch,
  onOpenPermissionsSettings,
  onResumeSessionInTerminal,
  onHandBackTerminal,
  onOpenVerification,
  onOpenAgents,
}: TicketPanelContainerProps) {
  const [panelWidth, setPanelWidth] = useState<number>(PANEL.initial)
  const asideRef = useRef<HTMLElement | null>(null)
  const selectedTicketTerminal = useTicketTerminal(projectId, selectedTicketId)

  const handleWidthDrag = useCallback((nextWidth: number) => {
    if (asideRef.current) {
      asideRef.current.style.width = `${nextWidth}px`
    }
  }, [])

  const handleRequestStart = useCallback(() => {
    if (selectedTicketId) {
      onRequestStart(selectedTicketId)
    }
  }, [selectedTicketId, onRequestStart])

  const handleStepStarted = useCallback((column: Column) => {
    if (selectedTicketId) {
      onStepStarted?.(selectedTicketId, column)
    }
  }, [selectedTicketId, onStepStarted])

  const handleOpenTerminal = useCallback(() => {
    if (selectedTicketId) {
      onOpenTerminal(selectedTicketId)
    }
  }, [selectedTicketId, onOpenTerminal])

  const handleCustomTerminalLaunch = useCallback(() => {
    if (selectedTicketId) {
      onCustomTerminalLaunch?.(selectedTicketId)
    }
  }, [selectedTicketId, onCustomTerminalLaunch])

  const handleResumeSession = useCallback(
    (req: StartTerminalRequest) => {
      if (!selectedTicketId) {
        return Promise.resolve()
      }

      return onResumeSessionInTerminal(selectedTicketId, req)
    },
    [selectedTicketId, onResumeSessionInTerminal],
  )

  const panelBody =
    projectId && selectedTicketId ? (
      <Suspense fallback={<div className="flex flex-1 items-center justify-center text-ui text-muted-foreground">Loading ticket…</div>}>
        <TicketPanelScreen
          key={selectedTicketId}
          ticketId={selectedTicketId}
          projectId={projectId}
          realtime={realtime}
          embedded={embedded}
          suppressLiveStream={suppressLiveStream}
          jiraConnected={jiraConnected}
          workflowRefreshKey={workflowRefreshKey}
          onRemoved={onRemoved}
          onTicketRefreshed={onTicketRefreshed}
          onRequestStart={handleRequestStart}
          onStepStarted={handleStepStarted}
          activeTerminal={selectedTicketTerminal}
          onOpenTerminal={handleOpenTerminal}
          onCustomTerminalLaunch={onCustomTerminalLaunch ? handleCustomTerminalLaunch : undefined}
          onOpenPermissionsSettings={onOpenPermissionsSettings}
          onResumeSessionInTerminal={handleResumeSession}
          onHandBackTerminal={onHandBackTerminal}
          onOpenVerification={onOpenVerification}
          onOpenAgents={onOpenAgents}
        />
      </Suspense>
    ) : (
      <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground">
        <p className="max-w-xs text-ui">Select a ticket to see its overview.</p>
      </div>
    )

  if (embedded) {
    return (
      <aside aria-label="Ticket panel" className="flex min-h-0 min-w-0 flex-1 flex-col bg-background">
        {panelBody}
      </aside>
    )
  }

  return (
    <>
      <ResizeHandle
        label="Resize right panel"
        value={panelWidth}
        min={PANEL.min}
        max={PANEL.max}
        onDrag={handleWidthDrag}
        onChange={setPanelWidth}
      />
      <aside
        aria-label="Ticket panel"
        ref={(el) => {
          asideRef.current = el

          // Width via CSSOM (allowed by CSP style-src 'self'; inline style attributes are not needed).
          if (el) {
            el.style.width = `${panelWidth}px`
          }
        }}
        className="flex min-h-0 shrink-0 flex-col border-l border-border bg-surface"
      >
        {panelBody}
      </aside>
    </>
  )
})
