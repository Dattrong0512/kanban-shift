import { memo, useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { apiErrorMessage } from '../../lib/api'
import type { Realtime } from '../../lib/realtime'
import { FullAccessConfirmDialog } from '../../shared/ui/FullAccessConfirmDialog'
import { isTerminalActive, type StartTerminalRequest, type TerminalDescriptor } from '../agents/terminalApi'
import { isActive } from '../agents/sessionApi'
import { focusProjectTab, useTicketTerminals } from '../agents/useProjectTerminals'
import { useAgentSummary } from '../board/useAgentSummaries'
import type { TicketDiffStats } from '../git/gitApi'
import type { ChangedFile } from './ChangedFilesCard'
import { SessionStatsTrigger } from '../usage/SessionStatsPopover'
import type { Column } from '../workflow/workflowApi'
import { WriterBar } from '../workspace/WriterBar'
import type { SlashCommand, SlashCommandAppAction } from './chatApi'
import { ChatComposer, type SessionStatsSlotProps } from './ChatComposer'
import { ChatDock } from './ChatDock'
import { ChatStream } from './ChatStream'
import { withWorkflowMilestones } from './chatStreamModel'
import { useTicketChat } from './useTicketChat'

const DRAFT_STORAGE_PREFIX = 'kanbanshift.chatDraft.'
const DRAFT_DEBOUNCE_MS = 300

function loadDraft(ticketId: string): string {
  try {
    return localStorage.getItem(`${DRAFT_STORAGE_PREFIX}${ticketId}`) ?? ''
  } catch {
    return ''
  }
}

function saveDraft(ticketId: string, text: string): void {
  try {
    const key = `${DRAFT_STORAGE_PREFIX}${ticketId}`

    if (text.length === 0) {
      localStorage.removeItem(key)
    } else {
      localStorage.setItem(key, text)
    }
  } catch {
    // Storage unavailable.
  }
}

export interface TicketChatPaneProps {
  projectId: string
  projectName?: string | null
  ticketId: string
  realtime: Realtime | null
  diffStats: TicketDiffStats
  changedFiles?: readonly ChangedFile[]
  /** Shows the file in the Changes tab. */
  onOpenFile?: (path: string) => void
  activeTerminal: TerminalDescriptor | null
  onFocusChanges: () => void
  onFocusTerminal: () => void
  /** Purely promotes/focuses the terminal pane without launching a new terminal (used after session resume succeeds). */
  onPromoteTerminal?: () => void
  /** Opens a tab of the workspace's main pane, optionally with its change request box. */
  onOpenTab?: (tab: 'plan' | 'changes' | 'test' | 'ticket', requestChanges?: boolean) => void
  onRequestStart?: (ticketId: string) => void
  onStepStarted?: (ticketId: string, column: Column) => void
  onResumeSessionInTerminal?: (ticketId: string, request: StartTerminalRequest) => Promise<boolean | void>
  renderStatsTrigger?: (props: SessionStatsSlotProps) => ReactNode
}

/**
 * Zone 2 Center-Left pane of the 4-zone workspace: composes the pure-white Claude-style stream,
 * workflow banners, queued follow-up banner, and 2-tier unified composer card with debounced draft persistence.
 */
export const TicketChatPane = memo(function TicketChatPane({
  projectId,
  projectName = null,
  ticketId,
  realtime,
  diffStats,
  changedFiles,
  onOpenFile,
  activeTerminal,
  onFocusChanges,
  onFocusTerminal,
  onPromoteTerminal,
  onOpenTab,
  onRequestStart,
  onStepStarted,
  onResumeSessionInTerminal,
  renderStatsTrigger,
}: TicketChatPaneProps) {
  const [draftState, setDraftState] = useState<{ ticketId: string; text: string }>(() => ({
    ticketId,
    text: loadDraft(ticketId),
  }))
  const [resumeErrorState, setResumeErrorState] = useState<{ ticketId: string; message: string | null }>({
    ticketId,
    message: null,
  })
  const composerRef = useRef<HTMLDivElement | null>(null)
  const resumingTerminalRef = useRef(false)
  const ticketIdRef = useRef(ticketId)
  const summary = useAgentSummary(projectId, ticketId)
  const resumeError = resumeErrorState.ticketId === ticketId ? resumeErrorState.message : null

  useEffect(() => {
    ticketIdRef.current = ticketId
  }, [ticketId])

  if (draftState.ticketId !== ticketId) {
    setDraftState({ ticketId, text: loadDraft(ticketId) })
  }

  const draft = draftState.text

  const setDraft = useCallback(
    (updater: string | ((prev: string) => string)) => {
      setDraftState((prev) => {
        const currentText = prev.ticketId === ticketId ? prev.text : loadDraft(ticketId)
        const nextText = typeof updater === 'function' ? updater(currentText) : updater
        return { ticketId, text: nextText }
      })
    },
    [ticketId],
  )

  useEffect(() => {
    if (draft.length === 0) {
      saveDraft(ticketId, '')
      return undefined
    }

    const timer = window.setTimeout(() => {
      saveDraft(ticketId, draft)
    }, DRAFT_DEBOUNCE_MS)

    return () => {
      window.clearTimeout(timer)
    }
  }, [ticketId, draft])

  const handleStepStarted = useCallback(
    (column: Column) => {
      onStepStarted?.(ticketId, column)
    },
    [onStepStarted, ticketId],
  )

  const chat = useTicketChat(projectId, ticketId, realtime, handleStepStarted)

  const { workflow, setIntent, intent, sendMessage } = chat
  const planning = workflow?.column === 'plan'
  const [pending, setPending] = useState<{ ticketId: string; revision: number; text: string } | null>(null)
  const sending = useRef(false)

  useEffect(() => {
    if (!planning) {
      return
    }

    const select = (event: Event) => {
      const { reviewId, question } = (event as CustomEvent).detail

      if (workflow?.reviews.some((r) => r.id === reviewId)) {
        setIntent('ask')
        setDraft((old) => [old, `About ${question.id}: ${question.text}\n`].filter(Boolean).join('\n'))
        composerRef.current?.querySelector('textarea')?.focus()
      }
    }

    window.addEventListener('kanbanshift:ask-plan', select)
    return () => window.removeEventListener('kanbanshift:ask-plan', select)
  }, [planning, workflow, setIntent, setDraft])

  useEffect(() => {
    const add = (event: Event) => {
      const { ticketId: target, text } = (event as CustomEvent<{ ticketId: string; text: string }>).detail

      if (target === ticketId) {
        setDraft((old) => [old.trimEnd(), text].filter(Boolean).join('\n\n'))
        composerRef.current?.querySelector('textarea')?.focus()
      }
    }

    window.addEventListener('kanbanshift:chat-draft', add)
    return () => window.removeEventListener('kanbanshift:chat-draft', add)
  }, [ticketId, setDraft])

  useEffect(() => {
    if (!pending || sending.current || pending.ticketId !== ticketId || !workflow || workflow.substate === 'running') {
      return
    }

    const restore = () => setDraft((old) => [pending.text, old].filter(Boolean).join('\n'))

    if (!planning || intent !== 'ask' || pending.revision !== workflow.revision) {
      restore()
      setPending(null)
      return
    }

    sending.current = true
    void sendMessage(pending.text).then((accepted) => {
      if (!accepted) {
        restore()
      }

      setPending(null)
      sending.current = false
    })
  }, [pending, ticketId, planning, intent, workflow, sendMessage, setDraft])

  const timeline = useMemo(
    () => withWorkflowMilestones(chat.timeline, chat.workflow, chat.stepMessages, chat.providers),
    [chat.timeline, chat.workflow, chat.stepMessages, chat.providers],
  )

  const hasActiveTerminal = Boolean(
    activeTerminal &&
      activeTerminal.kind !== 'shell' &&
      activeTerminal.kind !== 'chat' &&
      activeTerminal.role !== 'shell' &&
      isTerminalActive(activeTerminal.status),
  )
  const isUnconfiguredBacklog = chat.isUnconfiguredBacklog

  const handleInsertBrief = useCallback(() => {
    const brief = chat.formatTicketBrief()

    if (!brief) {
      return
    }

    setDraft((prev) => (prev.trim().length > 0 ? `${prev.trimEnd()}\n\n${brief}` : brief))
  }, [chat, setDraft])

  const chatSessionId = chat.session?.id
  const chatTerminal = useTicketTerminals(projectId, ticketId).find(
    (terminal) => terminal.kind === 'chat' && terminal.chatSessionId === chatSessionId && isTerminalActive(terminal.status),
  )

  const handleOpenChatInTerminal = useCallback(() => {
    setResumeErrorState({ ticketId, message: null })

    // The CLI of this chat already has a terminal: another view of the same program.
    if (chatTerminal) {
      focusProjectTab(projectId, chatTerminal.terminalId)
      ;(onPromoteTerminal ?? onFocusTerminal)()
      return
    }

    if (chat.session && chat.session.cliSessionId && onResumeSessionInTerminal) {
      if (resumingTerminalRef.current) {
        return
      }

      resumingTerminalRef.current = true
      const targetTicketId = ticketId
      void onResumeSessionInTerminal(targetTicketId, {
        kind: 'agent',
        provider: chat.session.provider,
        model: chat.session.model ?? undefined,
        effort: chat.session.effort ?? undefined,
        role: chat.session.mode === 'review' ? 'review' : 'code',
        permissionMode: chat.session.mode === 'ask' || chat.session.mode === 'review' ? 'readOnly' : undefined,
        resumeSessionId: chat.session.id,
        cliSessionId: chat.session.cliSessionId,
      })
        .then((resumed) => {
          if (resumed === false) {
            return
          }

          if (onPromoteTerminal) {
            onPromoteTerminal()
          } else {
            onFocusTerminal()
          }
        })
        .catch((error: unknown) => {
          setResumeErrorState({
            ticketId: targetTicketId,
            message: apiErrorMessage(error, 'Could not open this session in terminal.'),
          })
        })
        .finally(() => {
          resumingTerminalRef.current = false
        })
      return
    }

    onFocusTerminal()
  }, [chatTerminal, projectId, chat.session, onResumeSessionInTerminal, ticketId, onPromoteTerminal, onFocusTerminal])

  const handleSlashAppAction = useCallback(
    (action: SlashCommandAppAction) => {
      if (action === 'plan') {
        onOpenTab?.('plan')
        return
      }

      if (action === 'compact') {
        chat.requestCompact()
        return
      }

      if (action === 'clear') {
        void chat.startNewConversation()
      }
    },
    [onOpenTab, chat],
  )

  const handleSlashTerminalCommand = useCallback(
    (command: SlashCommand) => {
      const hint = command.argumentHint ? ` ${command.argumentHint}` : ''
      chat.showNotice(`Run /${command.name}${hint} in the terminal.`)
      handleOpenChatInTerminal()
    },
    [chat, handleOpenChatInTerminal],
  )

  const handlePromoteAskToCode = useCallback(
    (assistantText: string) => {
      chat.setIntent('changeCode')
      const excerpt = assistantText.length > 600 ? `${assistantText.slice(0, 600)}…` : assistantText
      setDraft(`Apply the recommended changes:\n\n${excerpt}`)
      composerRef.current?.querySelector('textarea')?.focus()
    },
    [chat, setDraft],
  )

  const handleCancelQueuedMessage = useCallback(
    (messageId: string) => {
      const targetTicketId = ticketId
      void chat.cancelQueuedFollowUp(messageId).then((restoredText) => {
        if (ticketIdRef.current !== targetTicketId) {
          return
        }

        if (restoredText && restoredText.trim().length > 0) {
          setDraft((prev) => (prev.trim().length > 0 ? `${prev.trimEnd()}\n${restoredText}` : restoredText))
        }
      })
    },
    [chat, setDraft, ticketId],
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
        align="left"
        compactNext={chat.compactNext}
        onCompact={chat.session?.status === 'idle' && !chat.session.workflowStep && !chat.busy ? chat.toggleCompact : undefined}
      />
    ),
    [chat.model, chat.provider, chat.session, chat.busy, chat.compactNext, chat.toggleCompact],
  )

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-background">
      <ChatStream
        ticketId={ticketId}
        ticket={chat.ticket}
        workflow={chat.workflow}
        realtime={realtime}
        session={chat.session}
        timeline={timeline}
        workflowBusy={chat.workflowBusy}
        isBacklogUnconfigured={isUnconfiguredBacklog}
        composerRef={composerRef}
        onStartTicket={onRequestStart ? () => onRequestStart(ticketId) : undefined}
        onOpenTab={onOpenTab}
        changedFiles={changedFiles}
        onOpenFile={onOpenFile}
        onRetryPrompt={(prompt) => void chat.sendMessage(prompt)}
        onOpenInTerminal={handleOpenChatInTerminal}
        onPromoteAskToCode={chat.workflow?.column === 'plan' ? undefined : handlePromoteAskToCode}
        onQuickPrompt={(prompt) => {
          setDraft(prompt)
          composerRef.current?.querySelector('textarea')?.focus()
        }}
      />

      <ChatDock
        workflow={isUnconfiguredBacklog ? null : chat.workflow}
        workflowBusy={chat.workflowBusy}
        pendingApprovals={chat.pendingApprovals}
        approvalBusyId={chat.approvalBusyId}
        approvalError={chat.approvalError}
        failure={chat.failure}
        answerInTerminal={chat.answerInTerminal}
        asleep={chat.session?.statusCode === 'idle_timeout' && !isActive(chat.session.status)}
        onOpenTerminal={handleOpenChatInTerminal}
        busy={chat.busy}
        error={chat.streamError ?? resumeError}
        notice={chat.notice}
        onResolveApproval={chat.resolvePendingApproval}
        onStopStep={() => void chat.stopStep()}
        onRunAction={(action) => void chat.runAction(action)}
        onOpenTab={(tab, requestChanges) => onOpenTab?.(tab, requestChanges)}
        onDismissNotice={chat.dismissNotice}
        onRetryFailed={() => void chat.retryFailed()}
        onSwitchAfterFailure={() => void chat.switchAfterFailure()}
      />

      <WriterBar
        projectId={projectId}
        ticketId={ticketId}
        onSendToStep={chat.tellRunningStep ?? undefined}
        revision={chat.writerRevision}
        className="mx-auto w-full max-w-[768px] shrink-0 px-5 pb-2"
      />

      {pending?.ticketId === ticketId && (
        <div className="flex items-center justify-between gap-2 px-3 text-meta" role="status">
          <span>Question queued until planning pauses</span>
          <button
            type="button"
            className="text-link"
            onClick={() => {
              setDraft((old) => [pending.text, old].filter(Boolean).join('\n'))
              setPending(null)
            }}
          >
            Cancel
          </button>
        </div>
      )}

      <ChatComposer
        planning={planning}
        messageStep={chat.messageStep}
        workflowWrites={chat.workflowWrites}
        ticketId={ticketId}
        sessionId={chat.session?.id ?? summary?.sessionId ?? null}
        provider={chat.provider}
        providers={chat.providers}
        approvalDefaults={chat.approvalDefaults}
        model={chat.model}
        effort={chat.effort}
        pendingNext={chat.pendingNext}
        slashCommandProvider={chat.slashCommandProvider}
        slashCommands={chat.slashCommands}
        onOpenSlashCommands={chat.refreshSlashCommands}
        approvalMode={chat.approvalMode}
        intent={chat.intent}
        diffStats={diffStats}
        tokenUsage={summary?.tokenUsage ?? null}
        contextPercent={summary?.contextPercent ?? null}
        streaming={chat.streaming}
        busy={chat.busy}
        disabled={isUnconfiguredBacklog}
        disabledHint={isUnconfiguredBacklog ? 'Start this ticket first to chat with its workspace...' : null}
        canInsertBrief={Boolean(chat.ticket)}
        hasActiveTerminal={hasActiveTerminal}
        queuedMessages={chat.queuedMessages}
        draftValue={draft}
        containerRef={composerRef}
        onDraftChange={setDraft}
        onSend={async (text) => {
          const submittedTicketId = ticketId

          // The step is between two agents, so nothing can take the question yet.
          if (planning && chat.intent === 'ask' && chat.workflow?.substate === 'running' && !chat.messageStep) {
            setPending((old) => ({
              ticketId,
              revision: chat.workflow?.revision ?? 0,
              text: [old?.ticketId === ticketId ? old.text : '', text].filter(Boolean).join('\n'),
            }))
            return true
          }

          const accepted = await chat.sendMessage(text)

          if (accepted) {
            saveDraft(submittedTicketId, '')
          }

          return accepted
        }}
        onStop={() => void chat.stopStreaming()}
        onCancelQueuedMessage={handleCancelQueuedMessage}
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
        onSlashAppAction={handleSlashAppAction}
        onSlashTerminalCommand={handleSlashTerminalCommand}
        renderStatsTrigger={renderStatsTrigger ?? defaultRenderStatsTrigger}
      />

      <FullAccessConfirmDialog
        open={chat.fullAccessDialogOpen}
        projectName={projectName}
        busy={chat.busy}
        onCancel={chat.cancelFullAccess}
        onConfirm={() => {
          const submittedTicketId = ticketId
          void chat.confirmFullAccess().then((sentPending) => {
            if (sentPending) {
              saveDraft(submittedTicketId, '')
              setDraft('')
            }
          })
        }}
      />
    </div>
  )
})
