import { memo, useCallback, useRef, useState } from 'react'
import type { AgentSummary } from '../../lib/agents'
import type { ProviderKind, ProviderStatus } from '../../lib/providers'
import type { Realtime } from '../../lib/realtime'
import { isTerminalActive, type TerminalDescriptor } from '../../lib/terminals'
import type { WorkflowCard } from '../../lib/workflow'
import { useAgentSummary } from '../board/useAgentSummaries'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { SessionEndedBar } from './SessionEndedBar'
import { TerminalInfoStrip } from './TerminalInfoStrip'
import type { TerminalSessionState } from './terminalSession'
import type { TerminalSurfaceActions } from './TerminalSurface'
import { TerminalView } from './TerminalView'
import { useDockProviderStatus } from './useDockProviders'

interface TerminalTabPanelProps {
  projectId: string | null
  terminal: TerminalDescriptor
  realtime: Realtime | null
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

export const TerminalTabPanel = memo(function TerminalTabPanel({
  projectId,
  terminal,
  realtime,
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
  return (
    <>
      <TerminalView
        terminal={terminal}
        realtime={realtime}
        active
        focusRequest={focusRequest}
        actionsRef={surfaceActionsRef}
        onInput={onInput}
        onResize={onResize}
        onTerminalSync={onTerminalSync}
        onSessionStateChange={handleSessionStateChange}
      />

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
        active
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
    </>
  )
})
