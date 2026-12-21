import { memo, useCallback, useState, type ReactNode } from 'react'
import type { Realtime } from '../../lib/realtime'
import { FullAccessConfirmDialog } from '../../shared/ui/FullAccessConfirmDialog'
import { isTerminalActive, type StartTerminalRequest, type TerminalDescriptor } from '../agents/terminalApi'
import { useAgentSummary } from '../board/useAgentSummaries'
import type { TicketDiffStats } from '../git/gitApi'
import { SessionStatsTrigger } from '../usage/SessionStatsPopover'
import type { Column } from '../workflow/workflowApi'
import { ChatComposer, type SessionStatsSlotProps } from './ChatComposer'
import { ChatStream } from './ChatStream'
import { useTicketChat } from './useTicketChat'

export interface TicketChatPaneProps {
  projectId: string
  projectName?: string | null
  ticketId: string
  realtime: Realtime | null
  diffStats: TicketDiffStats
  activeTerminal: TerminalDescriptor | null
  onFocusChanges: () => void
  onFocusTerminal: () => void
  onRequestStart?: (ticketId: string) => void
  onStepStarted?: (ticketId: string, column: Column) => void
  onResumeSessionInTerminal?: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  renderStatsTrigger?: (props: SessionStatsSlotProps) => ReactNode
}

/**
 * Left primary pane of `TicketWorkspaceOverlay`: composes the Claude-style borderless stream,
 * workflow banners (Explain ready -> Move to Plan, single LiveStepStream, approvals), and rounded pill composer.
 */
export const TicketChatPane = memo(function TicketChatPane({
  projectId,
  projectName = null,
  ticketId,
  realtime,
  diffStats,
  activeTerminal,
  onFocusChanges,
  onFocusTerminal,
  onRequestStart,
  onStepStarted,
  onResumeSessionInTerminal,
  renderStatsTrigger,
}: TicketChatPaneProps) {
  const [draft, setDraft] = useState('')
  const summary = useAgentSummary(projectId, ticketId)

  const handleStepStarted = useCallback(
    (column: Column) => {
      onStepStarted?.(ticketId, column)
    },
    [onStepStarted, ticketId],
  )

  const chat = useTicketChat(projectId, ticketId, realtime, handleStepStarted)

  const hasActiveTerminal = Boolean(activeTerminal && isTerminalActive(activeTerminal.status))
  const isUnconfiguredBacklog = (!chat.workflow || chat.workflow.column === 'backlog') && !chat.workflow?.branch

  const handleInsertBrief = useCallback(() => {
    const brief = chat.formatTicketBrief()

    if (!brief) {
      return
    }

    setDraft((prev) => (prev.trim().length > 0 ? `${prev.trimEnd()}\n\n${brief}` : brief))
  }, [chat])

  const handleOpenChatInTerminal = useCallback(() => {
    if (chat.session && chat.session.cliSessionId && onResumeSessionInTerminal) {
      void onResumeSessionInTerminal(ticketId, {
        provider: chat.session.provider,
        model: chat.session.model ?? undefined,
        effort: chat.session.effort ?? undefined,
        role: chat.session.mode === 'review' ? 'review' : 'code',
        permissionMode: chat.session.mode === 'ask' || chat.session.mode === 'review' ? 'readOnly' : undefined,
        resumeSessionId: chat.session.id,
        cliSessionId: chat.session.cliSessionId,
      }).finally(() => {
        onFocusTerminal()
      })
      return
    }

    onFocusTerminal()
  }, [chat.session, onResumeSessionInTerminal, ticketId, onFocusTerminal])

  const handlePromoteAskToCode = useCallback(
    (assistantText: string) => {
      chat.setIntent('changeCode')
      const excerpt = assistantText.length > 600 ? `${assistantText.slice(0, 600)}…` : assistantText
      setDraft(`Apply the recommended changes:\n\n${excerpt}`)
    },
    [chat],
  )

  const defaultRenderStatsTrigger = useCallback(
    (slot: SessionStatsSlotProps) => (
      <SessionStatsTrigger
        ticketId={slot.ticketId}
        sessionId={slot.sessionId}
        fallbackTokenUsage={slot.fallbackTokenUsage}
        fallbackModel={chat.model}
        fallbackProvider={chat.provider}
        contextPercent={slot.contextPercent}
        compact={false}
      />
    ),
    [chat.model, chat.provider],
  )

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-background">
      <ChatStream
        ticketId={ticketId}
        ticket={chat.ticket}
        workflow={chat.workflow}
        realtime={realtime}
        session={chat.session}
        timeline={chat.timeline}
        pendingApprovals={chat.pendingApprovals}
        approvalBusyId={chat.approvalBusyId}
        approvalError={chat.approvalError}
        workflowBusy={chat.workflowBusy}
        streamError={chat.streamError}
        onMoveToPlan={() => void chat.moveToPlan()}
        onStartTicket={onRequestStart ? () => onRequestStart(ticketId) : undefined}
        onRunWorkflowAction={(action) => void chat.runAction(action)}
        onConfirmAc={chat.confirmWorkflowAc}
        onAnswerReview={chat.answerWorkflowReview}
        onResolveApproval={chat.resolvePendingApproval}
        onRetryPrompt={(prompt) => void chat.sendMessage(prompt)}
        onOpenInTerminal={handleOpenChatInTerminal}
        onPromoteAskToCode={handlePromoteAskToCode}
        onQuickPrompt={(prompt) => {
          setDraft(prompt)
        }}
      />

      <ChatComposer
        ticketId={ticketId}
        sessionId={chat.session?.id ?? summary?.sessionId ?? null}
        provider={chat.provider}
        providers={chat.providers}
        approvalDefaults={chat.approvalDefaults}
        model={chat.model}
        effort={chat.effort}
        approvalMode={chat.approvalMode}
        intent={chat.intent}
        diffStats={diffStats}
        tokenUsage={summary?.tokenUsage ?? null}
        contextPercent={summary?.contextPercent ?? null}
        streaming={chat.streaming}
        busy={chat.busy}
        disabled={isUnconfiguredBacklog}
        disabledHint={isUnconfiguredBacklog ? 'Start this ticket first to chat with its workspace…' : null}
        canInsertBrief={Boolean(chat.ticket)}
        hasActiveTerminal={hasActiveTerminal}
        draftValue={draft}
        onDraftChange={setDraft}
        onSend={(text) => void chat.sendMessage(text)}
        onStop={() => void chat.stopStreaming()}
        onIntentChange={chat.setIntent}
        onInsertTicketBrief={handleInsertBrief}
        onContinueFromTerminal={
          hasActiveTerminal && activeTerminal
            ? () => void chat.continueFromTerminal(activeTerminal.terminalId)
            : undefined
        }
        onModelEffortChange={(next) => void chat.updateModelEffort(next)}
        onApprovalModeChange={(next) => void chat.requestApprovalMode(next)}
        onFocusChanges={onFocusChanges}
        onFocusTerminal={onFocusTerminal}
        renderStatsTrigger={renderStatsTrigger ?? defaultRenderStatsTrigger}
      />

      <FullAccessConfirmDialog
        open={chat.fullAccessDialogOpen}
        projectName={projectName}
        busy={chat.busy}
        onCancel={chat.cancelFullAccess}
        onConfirm={() => void chat.confirmFullAccess()}
      />
    </div>
  )
})
