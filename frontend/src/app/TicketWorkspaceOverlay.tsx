import { memo, useEffect, useId, useRef, useState, type KeyboardEvent as ReactKeyboardEvent, type ReactNode } from 'react'
import {
  ArrowLeft,
  Columns2,
  Eye,
  GitCompare,
  Info,
  Loader2,
  MessageSquareText,
  Terminal,
  X,
} from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { Chip } from '../shared/ui/Chip'
import { useTicketTerminal } from '../features/agents/useProjectTerminals'
import { isTerminalActive, type TerminalDescriptor } from '../features/agents/terminalApi'
import { useWorkflowCard } from '../features/board/useWorkflowCards'
import { useTicket } from '../features/tickets/useTickets'
import { ticketStatusMeta } from '../features/workflow/WorkflowBadge'
import type { Column, Substate, WorkflowCard } from '../features/workflow/workflowApi'

type ActivityLayout = 'split' | 'workflow' | 'terminal'
type MobilePane = 'activity' | 'changes'

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

export interface TicketWorkspaceOverlayProps {
  open: boolean
  projectId: string | null
  ticketId: string | null
  autoLaunchNotice?: string | null
  autoLaunchPending?: boolean
  onDismissAutoLaunchNotice?: () => void
  onOpenReadOnlyTerminal?: (ticketId: string) => void
  onOpenTerminalDialog?: (ticketId: string) => void
  /** True when a nested modal/dialog (Setup, Launch, Conflict, Command Palette) owns Escape and Tab. */
  nestedOverlayOpen?: boolean
  onClose: () => void
  ticketPanel: ReactNode
  changesPanel: ReactNode
  /** Always mounted exactly once inside the same React tree position to preserve PTY/xterm state. */
  dock: ReactNode
}

function terminalStatusChip(terminal: TerminalDescriptor | null, waitingDetail?: string | null) {
  if (!terminal || !isTerminalActive(terminal.status)) {
    return null
  }

  if (terminal.isReadOnly || terminal.permissionMode === 'readOnly') {
    return {
      icon: Eye,
      label: 'Read-only terminal',
      tone: 'running' as const,
    }
  }

  if (terminal.holdsWorkspaceLease) {
    return {
      icon: Terminal,
      label: waitingDetail === 'Terminal open · workflow paused' ? 'Workflow paused' : 'Editing terminal',
      tone: waitingDetail === 'Terminal open · workflow paused' ? 'warning' as const : 'running' as const,
    }
  }

  return {
    icon: Terminal,
    label: 'Terminal active',
    tone: 'running' as const,
  }
}

function isSupportedTerminalProvider(workflow: WorkflowCard | null): boolean {
  return Boolean(
    workflow?.branch &&
      (workflow.codeProvider === 'claudeCode' || workflow.codeProvider === 'codex'),
  )
}

function findCardTrigger(ticketId: string): HTMLElement | null {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return document.querySelector<HTMLElement>(`[data-card="${CSS.escape(ticketId)}"]`)
  }

  const safeId = ticketId.replace(/"/g, '')
  return document.querySelector<HTMLElement>(`[data-card="${safeId}"]`)
}

interface WorkspaceHeaderProps {
  projectId: string
  ticketId: string
  titleId: string
  backButtonRef: { current: HTMLButtonElement | null }
  activityLayout: ActivityLayout
  onActivityLayoutChange: (layout: ActivityLayout) => void
  mobilePane: MobilePane
  onMobilePaneChange: (pane: MobilePane) => void
  autoLaunchNotice: string | null
  autoLaunchPending: boolean
  onDismissAutoLaunchNotice?: () => void
  onOpenReadOnlyTerminal?: (ticketId: string) => void
  onOpenTerminalDialog?: (ticketId: string) => void
  onClose: () => void
}

/** Subscribes to the active ticket stores only while the overlay is open so AppShell never re-renders. */
const TicketWorkspaceHeader = memo(function TicketWorkspaceHeader({
  projectId,
  ticketId,
  titleId,
  backButtonRef,
  activityLayout,
  onActivityLayoutChange,
  mobilePane,
  onMobilePaneChange,
  autoLaunchNotice,
  autoLaunchPending,
  onDismissAutoLaunchNotice,
  onOpenReadOnlyTerminal,
  onOpenTerminalDialog,
  onClose,
}: WorkspaceHeaderProps) {
  const ticket = useTicket(projectId, ticketId)
  const workflow = useWorkflowCard(projectId, ticketId)
  const activeTerminal = useTicketTerminal(projectId, ticketId)

  const hasActiveTerminal = Boolean(activeTerminal && isTerminalActive(activeTerminal.status))
  const hasWritableTerminal = Boolean(
    hasActiveTerminal && activeTerminal && !activeTerminal.isReadOnly && activeTerminal.permissionMode !== 'readOnly',
  )
  const canOpenReadOnly = !hasActiveTerminal && isSupportedTerminalProvider(workflow) && Boolean(onOpenReadOnlyTerminal)
  const workflowStatus = workflow
    ? ticketStatusMeta(workflow.column, workflow.substate, Boolean(workflow.waiting))
    : ticket
      ? ticketStatusMeta(ticket.column as Column, (ticket.substate ?? 'idle') as Substate, false)
      : null
  const termChip = terminalStatusChip(activeTerminal, workflow?.waitingDetail)
  const showWorkflowChip = Boolean(workflowStatus && (!termChip || workflow?.substate === 'running' || workflow?.waiting))

  return (
    <>
      <header className="flex shrink-0 flex-wrap items-center gap-2 border-b border-border bg-surface px-3 py-2">
        <Button
          ref={backButtonRef}
          variant="secondary"
          onClick={onClose}
          className="h-8 gap-1.5 px-3 text-[13px]"
        >
          <ArrowLeft aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Back to board</span>
        </Button>

        <div className="flex min-w-0 flex-1 items-center gap-2">
          {ticket?.issueKey && (
            <span className="shrink-0 font-mono text-[12.5px] text-muted-foreground">{ticket.issueKey}</span>
          )}
          <h2
            id={titleId}
            className="min-w-0 truncate font-serif text-[16px] font-medium leading-tight text-foreground"
            title={ticket?.title}
          >
            {ticket?.title ?? 'Ticket workspace'}
          </h2>
          {showWorkflowChip && workflowStatus && (
            <Chip tone={workflowStatus.tone} icon={workflowStatus.icon} spin={workflowStatus.spin} className="hidden shrink-0 sm:inline-flex">
              {workflowStatus.label}
            </Chip>
          )}
          {termChip && (
            <Chip tone={termChip.tone} icon={termChip.icon} className="hidden shrink-0 sm:inline-flex">
              {termChip.label}
            </Chip>
          )}
        </div>

        <div className="flex shrink-0 items-center gap-1.5">
          {/* Desktop layout switcher for centered conversation area */}
          <div
            role="group"
            aria-label="Workspace layout"
            className="hidden items-center rounded-pill border border-border bg-muted p-0.5 lg:inline-flex"
          >
            {(
              [
                { id: 'split', label: 'Split', icon: Columns2 },
                { id: 'workflow', label: 'Workflow', icon: MessageSquareText },
                { id: 'terminal', label: 'Terminal', icon: Terminal },
              ] as const
            ).map(({ id, label, icon: Icon }) => {
              const pressed = activityLayout === id
              return (
                <button
                  key={id}
                  type="button"
                  aria-pressed={pressed}
                  onClick={() => onActivityLayoutChange(id)}
                  className={`inline-flex h-7 cursor-pointer items-center gap-1 rounded-pill px-2.5 text-[12px] font-medium transition-colors duration-150 ${
                    pressed ? 'bg-card text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'
                  }`}
                >
                  <Icon aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{label}</span>
                </button>
              )
            })}
          </div>

          {/* Narrow-screen switcher between Activity and Changes */}
          <div
            role="group"
            aria-label="Workspace view"
            className="inline-flex items-center rounded-pill border border-border bg-muted p-0.5 lg:hidden"
          >
            <button
              type="button"
              aria-pressed={mobilePane === 'activity'}
              onClick={() => onMobilePaneChange('activity')}
              className={`inline-flex h-7 cursor-pointer items-center gap-1 rounded-pill px-2.5 text-[12px] font-medium transition-colors duration-150 ${
                mobilePane === 'activity' ? 'bg-card text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <MessageSquareText aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Activity</span>
            </button>
            <button
              type="button"
              aria-pressed={mobilePane === 'changes'}
              onClick={() => onMobilePaneChange('changes')}
              className={`inline-flex h-7 cursor-pointer items-center gap-1 rounded-pill px-2.5 text-[12px] font-medium transition-colors duration-150 ${
                mobilePane === 'changes' ? 'bg-card text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <GitCompare aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Changes</span>
            </button>
          </div>

          {canOpenReadOnly && !autoLaunchNotice && (
            <Button
              variant="secondary"
              disabled={autoLaunchPending}
              onClick={() => onOpenReadOnlyTerminal?.(ticketId)}
              aria-label="Open read-only"
              className="h-8 gap-1.5 px-2.5 text-[12.5px]"
            >
              {autoLaunchPending ? (
                <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
              ) : (
                <Eye aria-hidden="true" className="size-3.5 shrink-0" />
              )}
              <span className="hidden sm:inline">Open read-only</span>
            </Button>
          )}

          {onOpenTerminalDialog && (
            <Button
              variant="ghost"
              onClick={() => onOpenTerminalDialog(ticketId)}
              aria-label={hasWritableTerminal ? 'Terminal options…' : 'Edit in terminal…'}
              className="h-8 gap-1.5 px-2.5 text-[12.5px]"
            >
              <Terminal aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="hidden sm:inline">{hasWritableTerminal ? 'Terminal options…' : 'Edit in terminal…'}</span>
            </Button>
          )}
        </div>
      </header>

      {autoLaunchNotice && (
        <div
          role="status"
          className="flex shrink-0 flex-wrap items-center gap-2 border-b border-border bg-muted/60 px-3 py-1.5 text-[12.5px] text-foreground"
        >
          <Info aria-hidden="true" className="size-3.5 shrink-0 text-running" />
          <span className="min-w-0 flex-1">{autoLaunchNotice}</span>
          {canOpenReadOnly && (
            <Button
              variant="secondary"
              disabled={autoLaunchPending}
              onClick={() => onOpenReadOnlyTerminal?.(ticketId)}
              className="h-7 gap-1 px-2.5 text-[12px]"
            >
              <Eye aria-hidden="true" className="size-3 shrink-0" />
              <span>Open read-only</span>
            </Button>
          )}
          {onDismissAutoLaunchNotice && (
            <Button
              variant="icon"
              aria-label="Dismiss terminal notice"
              onClick={onDismissAutoLaunchNotice}
              className="size-6"
            >
              <X aria-hidden="true" className="size-3.5" />
            </Button>
          )}
        </div>
      )}
    </>
  )
})

const WorkspaceChangesHeader = memo(function WorkspaceChangesHeader({
  projectId,
  ticketId,
}: {
  projectId: string
  ticketId: string
}) {
  const workflow = useWorkflowCard(projectId, ticketId)
  const branch = workflow?.column !== 'backlog' ? workflow?.branch : null

  return (
    <div className="flex h-10 shrink-0 items-center gap-2 border-b border-border bg-muted/40 px-3">
      <GitCompare aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
      <span className="text-[13px] font-semibold text-muted-foreground">Changes</span>
      {branch && (
        <span className="ml-auto min-w-0 truncate font-mono text-[12px] text-muted-foreground" title={branch}>
          {branch}
        </span>
      )}
    </div>
  )
})

/**
 * Near-full-window focused ticket workspace overlay.
 * Wraps the single mounted DockContainer at a constant React tree position so closing the overlay
 * never unmounts, stops, or drops active PTY sessions.
 */
export const TicketWorkspaceOverlay = memo(function TicketWorkspaceOverlay({
  open,
  projectId,
  ticketId,
  autoLaunchNotice = null,
  autoLaunchPending = false,
  onDismissAutoLaunchNotice,
  onOpenReadOnlyTerminal,
  onOpenTerminalDialog,
  nestedOverlayOpen = false,
  onClose,
  ticketPanel,
  changesPanel,
  dock,
}: TicketWorkspaceOverlayProps) {
  const titleId = useId()
  const dialogRef = useRef<HTMLDivElement>(null)
  const backButtonRef = useRef<HTMLButtonElement>(null)
  const openerRef = useRef<HTMLElement | null>(null)
  const wasOpenRef = useRef(false)
  const lastTicketIdRef = useRef<string | null>(null)
  const onCloseRef = useRef(onClose)
  const nestedOpenRef = useRef(nestedOverlayOpen)

  const [activityLayout, setActivityLayout] = useState<ActivityLayout>('split')
  const [mobilePane, setMobilePane] = useState<MobilePane>('activity')
  const [prevSession, setPrevSession] = useState<{ open: boolean; ticketId: string | null }>({ open, ticketId })

  if (prevSession.open !== open || prevSession.ticketId !== ticketId) {
    setPrevSession({ open, ticketId })

    if (open) {
      setActivityLayout('split')
      setMobilePane('activity')
    }
  }

  useEffect(() => {
    onCloseRef.current = onClose
    nestedOpenRef.current = nestedOverlayOpen
  }, [onClose, nestedOverlayOpen])

  useEffect(() => {
    if (open && ticketId) {
      lastTicketIdRef.current = ticketId
    }
  }, [open, ticketId])

  useEffect(() => {
    if (open && !wasOpenRef.current) {
      wasOpenRef.current = true
      openerRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null

      if (dialogRef.current && !dialogRef.current.contains(document.activeElement)) {
        backButtonRef.current?.focus()
      }
    } else if (!open && wasOpenRef.current) {
      wasOpenRef.current = false
      const opener = openerRef.current
      openerRef.current = null

      if (opener && opener.isConnected) {
        opener.focus()
      } else if (lastTicketIdRef.current) {
        findCardTrigger(lastTicketIdRef.current)?.focus()
      }
    }
  }, [open])

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onKeyDown = (e: KeyboardEvent) => {
      if (nestedOpenRef.current) {
        return
      }

      if (e.key === 'Escape') {
        if (e.defaultPrevented) {
          return
        }

        const target = e.target instanceof Element ? e.target : null

        if (target?.closest('.xterm, [role="alertdialog"], [role="menu"]') || document.querySelector('[role="alertdialog"], [role="menu"]')) {
          return
        }

        e.preventDefault()
        onCloseRef.current()
        return
      }

      if (e.key !== 'Tab' || e.defaultPrevented || (e.target instanceof HTMLElement && e.target.closest('.xterm'))) {
        return
      }

      const container = dialogRef.current

      if (!container) {
        return
      }

      const focusable = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR))
        .filter((element) => element.checkVisibility?.({ visibilityProperty: true }) ?? true)

      if (focusable.length === 0) {
        e.preventDefault()
        container.focus()
        return
      }

      const first = focusable[0]!
      const last = focusable[focusable.length - 1]!
      const active = document.activeElement instanceof HTMLElement ? document.activeElement : null
      const inside = active !== null && container.contains(active)

      if (e.shiftKey) {
        if (!inside || active === first) {
          e.preventDefault()
          last.focus()
        }
      } else if (!inside || active === last) {
        e.preventDefault()
        first.focus()
      }
    }

    document.addEventListener('keydown', onKeyDown)
    return () => document.removeEventListener('keydown', onKeyDown)
  }, [open])

  const handleOverlayKeyDown = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    // Prevent Board's window-level J/K navigation from stealing focus while inside the overlay.
    if (!e.ctrlKey && !e.metaKey && !e.altKey && (e.key === 'j' || e.key === 'k')) {
      e.stopPropagation()
    }
  }

  const isOpen = open && Boolean(projectId && ticketId)

  const showActivityPane = !isOpen || mobilePane === 'activity'
  const showWorkflowPane = isOpen && activityLayout !== 'terminal'
  const showDockPane = !isOpen || activityLayout !== 'workflow'

  return (
    <>
      {isOpen && (
        <div
          aria-hidden="true"
          data-testid="ticket-workspace-backdrop"
          onClick={onClose}
          className="fixed inset-0 z-30 bg-foreground/30 backdrop-blur-[1px]"
        />
      )}

      <div
        ref={dialogRef}
        role={isOpen ? 'dialog' : undefined}
        aria-modal={isOpen ? 'true' : undefined}
        aria-labelledby={isOpen ? titleId : undefined}
        tabIndex={isOpen ? -1 : undefined}
        onKeyDown={isOpen ? handleOverlayKeyDown : undefined}
        className={
          isOpen
            ? 'fixed inset-2 z-40 flex flex-col overflow-hidden rounded-dialog border border-border bg-background shadow-card-drag focus:outline-none sm:inset-4'
            : 'flex shrink-0 flex-col'
        }
      >
        {isOpen && projectId && ticketId && (
          <TicketWorkspaceHeader
            projectId={projectId}
            ticketId={ticketId}
            titleId={titleId}
            backButtonRef={backButtonRef}
            activityLayout={activityLayout}
            onActivityLayoutChange={setActivityLayout}
            mobilePane={mobilePane}
            onMobilePaneChange={setMobilePane}
            autoLaunchNotice={autoLaunchNotice}
            autoLaunchPending={autoLaunchPending}
            onDismissAutoLaunchNotice={onDismissAutoLaunchNotice}
            onOpenReadOnlyTerminal={onOpenReadOnlyTerminal}
            onOpenTerminalDialog={onOpenTerminalDialog}
            onClose={onClose}
          />
        )}

        <div className={isOpen ? 'flex min-h-0 flex-1 flex-col lg:flex-row' : 'flex min-h-0 flex-col'}>
          {/* Centered conversation / workflow + single mounted real AgentDock */}
          <div
            className={
              isOpen
                ? showActivityPane
                  ? 'flex min-h-0 min-w-0 flex-1 flex-col bg-background'
                  : 'hidden lg:flex lg:min-h-0 lg:min-w-0 lg:flex-1 lg:flex-col lg:bg-background'
                : 'flex min-h-0 flex-col'
            }
          >
            {isOpen && (
              <div
                className={
                  showWorkflowPane
                    ? 'flex min-h-0 flex-1 flex-col overflow-hidden bg-background'
                    : 'hidden'
                }
              >
                <div className="mx-auto flex min-h-0 w-full max-w-4xl flex-1 flex-col bg-background lg:border-x lg:border-border/50">
                  {ticketPanel}
                </div>
              </div>
            )}

            <div
              className={
                !isOpen
                  ? 'flex min-h-0 flex-col'
                  : showDockPane
                    ? `flex min-h-0 flex-1 flex-col bg-card ${showWorkflowPane ? 'border-t border-border' : ''}`
                    : 'hidden'
              }
            >
              {dock}
            </div>
          </div>

          {/* Local muted workspace panel (existing ChangesWorkspace) */}
          {isOpen && projectId && ticketId && (
            <section
              aria-label="Workspace changes"
              className={
                mobilePane === 'changes'
                  ? 'flex min-h-0 flex-1 flex-col bg-surface lg:w-[min(40%,540px)] lg:flex-none lg:border-l lg:border-border'
                  : 'hidden min-h-0 flex-col bg-surface lg:flex lg:w-[min(40%,540px)] lg:flex-none lg:border-l lg:border-border'
              }
            >
              <WorkspaceChangesHeader projectId={projectId} ticketId={ticketId} />
              <div className="flex min-h-0 flex-1 flex-col">{changesPanel}</div>
            </section>
          )}
        </div>
      </div>
    </>
  )
})
