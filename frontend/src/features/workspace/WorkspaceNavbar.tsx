import { memo, useEffect, useRef, useState, type KeyboardEvent as ReactKeyboardEvent } from 'react'
import {
  AlertTriangle,
  AlignJustify,
  ArrowLeft,
  Check,
  ChevronsDownUp,
  ChevronsUpDown,
  Columns2,
  Copy,
  Eye,
  FolderMinus,
  GitBranch,
  MessageSquare,
  Moon,
  MoreHorizontal,
  PanelTop,
  PanelLeft,
  PanelRight,
  RefreshCw,
  Sun,
  Terminal,
  Trash2,
  Users,
  WrapText,
  X,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { resolveTheme, type Theme } from '../../lib/theme'
import { Chip } from '../../shared/ui/Chip'
import { OpenInJiraLink } from '../../shared/ui/OpenInJiraLink'
import { isTerminalActive, type TerminalDescriptor } from '../agents/terminalApi'
import { useTicketTerminal } from '../agents/useProjectTerminals'
import { useAgentSummary } from '../board/useAgentSummaries'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { UpdateButton } from '../system/UpdateButton'
import { useTicket } from '../tickets/useTickets'
import { ticketStatusMeta } from '../workflow/WorkflowBadge'
import {
  COLUMNS,
  columnLabel,
  dragTicket,
  normalizeColumn,
  type Column,
  type Substate,
} from '../workflow/workflowApi'
import { WORKSPACE_SHORTCUTS } from './workspaceActions'
import type { DiffViewMode, RightMainMode } from './workspaceLayoutStore'

export interface WorkspaceNavbarProps {
  projectId: string
  ticketId: string
  titleId: string
  backButtonRef: { current: HTMLButtonElement | null }
  theme: Theme
  onThemeChange?: (next: Theme) => void
  leftSidebarOpen: boolean
  rightSidebarOpen: boolean
  isChatVisible: boolean
  rightMainMode: RightMainMode
  diffViewMode: DiffViewMode
  wrapDiffLines?: boolean
  allDiffsCollapsed: boolean
  onToggleLeftSidebar: () => void
  onToggleChat: () => void
  onToggleMainPane: () => void
  onToggleRightSidebar: () => void
  onDiffViewModeChange: (mode: DiffViewMode) => void
  onToggleWrapDiffLines?: () => void
  onToggleCollapseAllDiffs: () => void
  onOpenAgentCli?: (ticketId: string) => void
  onOpenCustomTerminalDialog?: (ticketId: string) => void
  onOpenAgents?: () => void
  jiraUrl?: string | null
  onRefreshTicket?: (ticketId: string) => void
  onRemoveWorktree?: (ticketId: string) => void
  onRemoveTicket?: (ticketId: string) => void
  onClose: () => void
}

const MENU_ITEM_CLASS =
  'flex w-full cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-ui text-foreground transition-colors duration-150 hover:bg-muted focus-visible:bg-muted disabled:cursor-not-allowed disabled:opacity-50'

function terminalStatusChip(terminal: TerminalDescriptor | null, waitingDetail?: string | null) {
  if (!terminal || !isTerminalActive(terminal.status) || terminal.kind === 'shell' || terminal.kind === 'chat' || terminal.role === 'shell') {
    return null
  }

  if (terminal.isReadOnly || terminal.permissionMode === 'readOnly') {
    return {
      icon: Eye,
      label: 'Read-only terminal',
      tone: 'running' as const,
    }
  }

  if (terminal.holdsWorkspaceLease && waitingDetail === 'Terminal open · workflow paused') {
    return {
      icon: Terminal,
      label: 'Workflow paused',
      tone: 'warning' as const,
    }
  }

  return null
}

function WorkspaceOverflowMenu({
  hasWorktree,
  moveBackTargets,
  onOpenAgentCli,
  onOpenCustomTerminalDialog,
  onRefresh,
  onMoveBack,
  onRemoveWorktree,
  onRemoveTicket,
}: {
  hasWorktree: boolean
  moveBackTargets: Column[]
  onOpenAgentCli?: () => void
  onOpenCustomTerminalDialog?: () => void
  onRefresh?: () => void
  onMoveBack?: (target: Column) => void
  onRemoveWorktree?: () => void
  onRemoveTicket?: () => void
}) {
  const [open, setOpen] = useState(false)
  const containerRef = useRef<HTMLDivElement>(null)
  const triggerRef = useRef<HTMLButtonElement>(null)
  const menuRef = useRef<HTMLDivElement>(null)

  useEffect(() => {
    if (!open) {
      return undefined
    }

    const onMouseDown = (event: MouseEvent) => {
      if (!containerRef.current?.contains(event.target as Node)) {
        setOpen(false)
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [open])

  useEffect(() => {
    if (!open) {
      return
    }

    const first = menuRef.current?.querySelector<HTMLElement>('[role="menuitem"]:not([disabled])')
    first?.focus()
  }, [open])

  const closeAndReturnFocus = () => {
    setOpen(false)
    triggerRef.current?.focus()
  }

  const onMenuKeyDown = (event: ReactKeyboardEvent<HTMLDivElement>) => {
    if (event.key === 'Escape') {
      event.preventDefault()
      event.stopPropagation()
      closeAndReturnFocus()
      return
    }

    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp' && event.key !== 'Home' && event.key !== 'End') {
      return
    }

    const items = Array.from(menuRef.current?.querySelectorAll<HTMLElement>('[role="menuitem"]:not([disabled])') ?? [])

    if (items.length === 0) {
      return
    }

    event.preventDefault()
    const current = items.indexOf(document.activeElement as HTMLElement)

    if (event.key === 'Home') {
      items[0]?.focus()
      return
    }

    if (event.key === 'End') {
      items[items.length - 1]?.focus()
      return
    }

    const delta = event.key === 'ArrowDown' ? 1 : -1
    const next = current < 0 ? 0 : (current + delta + items.length) % items.length
    items[next]?.focus()
  }

  const runAction = (fn?: () => void) => {
    setOpen(false)
    fn?.()
  }

  return (
    <div ref={containerRef} className="relative">
      <button
        ref={triggerRef}
        type="button"
        aria-label="More actions"
        aria-haspopup="menu"
        aria-expanded={open}
        title="More ticket actions"
        onClick={() => setOpen((prev) => !prev)}
        className={`inline-flex size-7 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground ${
          open ? 'bg-muted text-foreground' : ''
        }`}
      >
        <MoreHorizontal aria-hidden="true" className="size-4" />
      </button>

      {open && (
        <div
          ref={menuRef}
          role="menu"
          aria-label="Ticket actions"
          onKeyDown={onMenuKeyDown}
          className="absolute right-0 z-50 mt-1.5 w-56 rounded-lg border border-border bg-card p-1.5 shadow-card-drag"
        >
          {onOpenAgentCli && (
            <button type="button" role="menuitem" onClick={() => runAction(onOpenAgentCli)} className={MENU_ITEM_CLASS}>
              <Terminal aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Open in CLI</span>
            </button>
          )}

          {onOpenCustomTerminalDialog && (
            <button
              type="button"
              role="menuitem"
              onClick={() => runAction(onOpenCustomTerminalDialog)}
              className={MENU_ITEM_CLASS}
            >
              <Terminal aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Custom launch…</span>
            </button>
          )}

          {onRefresh && (
            <button type="button" role="menuitem" onClick={() => runAction(onRefresh)} className={MENU_ITEM_CLASS}>
              <RefreshCw aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span>Refresh Jira</span>
            </button>
          )}

          {moveBackTargets.length > 0 && onMoveBack && (
            <div role="group" aria-label="Move back to" className="mt-1 border-t border-border pt-1">
              <p className="px-2.5 py-1 text-meta font-semibold text-muted-foreground">Move back to…</p>
              {moveBackTargets.map((target) => (
                <button
                  key={target}
                  type="button"
                  role="menuitem"
                  aria-label={`Move back to ${columnLabel(target)}`}
                  onClick={() => runAction(() => onMoveBack(target))}
                  className={MENU_ITEM_CLASS}
                >
                  <ArrowLeft aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                  <span>{columnLabel(target)}</span>
                </button>
              ))}
            </div>
          )}

          {(hasWorktree && onRemoveWorktree) || onRemoveTicket ? (
            <div className="mt-1 border-t border-border pt-1">
              {hasWorktree && onRemoveWorktree && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => runAction(onRemoveWorktree)}
                  className={MENU_ITEM_CLASS}
                >
                  <FolderMinus aria-hidden="true" className="size-4 shrink-0 text-warning" />
                  <span>Remove worktree</span>
                </button>
              )}

              {onRemoveTicket && (
                <button
                  type="button"
                  role="menuitem"
                  onClick={() => runAction(onRemoveTicket)}
                  className={MENU_ITEM_CLASS}
                >
                  <Trash2 aria-hidden="true" className="size-4 shrink-0 text-danger" />
                  <span>Remove from board</span>
                </button>
              )}
            </div>
          ) : null}
        </div>
      )}
    </div>
  )
}

/**
 * Zone 0 — Slim 36px (`h-9`) workspace navbar.
 * Left: `← Board` + ticket key + accessible title + status badge.
 * Center: centered copyable muted branch label.
 * Right: 3 hairline-divided icon clusters (Contextual Diff controls | 4 Pane toggles | Light/Dark Theme toggle + `⋯` menu).
 */
export const WorkspaceNavbar = memo(function WorkspaceNavbar({
  projectId,
  ticketId,
  titleId,
  backButtonRef,
  theme,
  onThemeChange,
  leftSidebarOpen,
  rightSidebarOpen,
  isChatVisible,
  rightMainMode,
  diffViewMode,
  wrapDiffLines = true,
  allDiffsCollapsed,
  onToggleLeftSidebar,
  onToggleChat,
  onToggleMainPane,
  onToggleRightSidebar,
  onDiffViewModeChange,
  onToggleWrapDiffLines,
  onToggleCollapseAllDiffs,
  onOpenAgentCli,
  onOpenCustomTerminalDialog,
  onOpenAgents,
  jiraUrl = null,
  onRefreshTicket,
  onRemoveWorktree,
  onRemoveTicket,
  onClose,
}: WorkspaceNavbarProps) {
  const ticket = useTicket(projectId, ticketId)
  const workflow = useWorkflowCard(projectId, ticketId)
  const activeTerminal = useTicketTerminal(projectId, ticketId)
  const summary = useAgentSummary(projectId, ticketId)
  const [copiedState, setCopiedState] = useState<{ ticketId: string; copied: boolean }>({
    ticketId,
    copied: false,
  })
  const [actionErrorState, setActionErrorState] = useState<{ ticketId: string; message: string | null }>({
    ticketId,
    message: null,
  })
  const copyTimerRef = useRef<number | null>(null)

  const copiedBranch = copiedState.ticketId === ticketId && copiedState.copied
  const actionError = actionErrorState.ticketId === ticketId ? actionErrorState.message : null

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }
    }
  }, [])

  const branch = workflow?.column !== 'backlog' ? workflow?.branch ?? null : null
  const effectiveJiraUrl = jiraUrl ?? (ticket as { jiraUrl?: string | null } | undefined)?.jiraUrl ?? null
  // A question from the agent matters more than the step the ticket is in, even when that step is Done.
  const waitsForUser = Boolean(summary?.needsUser) && workflow?.substate !== 'blocked'
  const workflowStatus = workflow
    ? ticketStatusMeta(workflow.column, waitsForUser ? 'awaitingUser' : workflow.substate, Boolean(workflow.waiting), workflow.skippedSteps)
    : ticket
      ? ticketStatusMeta(normalizeColumn(ticket.column), (ticket.substate ?? 'idle') as Substate, false)
      : null
  const termChip = terminalStatusChip(activeTerminal, workflow?.waitingDetail)

  const colIndex = workflow ? COLUMNS.findIndex((c) => c.id === workflow.column) : -1
  const moveBackTargets =
    workflow && workflow.column !== 'backlog' && colIndex > 0 ? COLUMNS.slice(0, colIndex).map((c) => c.id) : []

  const resolvedTheme = resolveTheme(theme)
  const nextTheme: Theme = resolvedTheme === 'dark' ? 'light' : 'dark'
  const themeToggleLabel = resolvedTheme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'

  const handleCopyBranch = () => {
    if (!branch) {
      return
    }

    const clipboard = typeof navigator !== 'undefined' ? navigator.clipboard : undefined

    if (!clipboard?.writeText) {
      return
    }

    const targetTicketId = ticketId
    void clipboard
      .writeText(branch)
      .then(() => {
        setCopiedState({ ticketId: targetTicketId, copied: true })

        if (copyTimerRef.current !== null) {
          window.clearTimeout(copyTimerRef.current)
        }

        copyTimerRef.current = window.setTimeout(() => {
          setCopiedState((prev) =>
            prev.ticketId === targetTicketId ? { ticketId: targetTicketId, copied: false } : prev,
          )
          copyTimerRef.current = null
        }, 1500)
      })
      .catch(() => undefined)
  }

  const handleMoveBack = (target: Column) => {
    const targetTicketId = ticketId
    setActionErrorState({ ticketId: targetTicketId, message: null })
    void dragTicket(targetTicketId, target).catch((error: unknown) => {
      setActionErrorState({
        ticketId: targetTicketId,
        message: apiErrorMessage(error, `Could not move ticket to ${columnLabel(target)}.`),
      })
    })
  }

  const paneButtonClass = (active: boolean) =>
    `inline-flex size-7 cursor-pointer items-center justify-center rounded-md transition-colors duration-150 ${
      active
        ? 'bg-muted text-foreground ring-1 ring-inset ring-border'
        : 'text-muted-foreground hover:bg-muted/70 hover:text-foreground'
    }`

  return (
    <>
      <header
        aria-label="Workspace navigation"
        className="flex h-9 shrink-0 items-center justify-between gap-2 border-b border-border bg-surface px-2"
      >
      {/* Left: ← Board + compact ticket key + title + status badge */}
      <div className="flex min-w-0 items-center gap-1.5">
        <button
          ref={backButtonRef}
          type="button"
          onClick={onClose}
          aria-label="Back to board"
          className="inline-flex h-7 shrink-0 cursor-pointer items-center gap-1 rounded-md px-2 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
        >
          <ArrowLeft aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Board</span>
        </button>

        <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-border" />

        {ticket?.issueKey && (
          <span className="shrink-0 font-mono text-code font-medium text-foreground">{ticket.issueKey}</span>
        )}

        <OpenInJiraLink url={effectiveJiraUrl} variant="header" labelClassName="hidden lg:inline" />

        <h2
          id={titleId}
          title={ticket?.title}
          className="max-xl:sr-only max-w-[220px] truncate text-meta font-medium text-muted-foreground xl:block xl:whitespace-nowrap"
        >
          {ticket?.title ?? 'Ticket workspace'}
        </h2>

        {workflowStatus && (
          <Chip
            tone={workflowStatus.tone}
            icon={workflowStatus.icon}
            spin={workflowStatus.spin}
            className="hidden h-6 shrink-0 px-2 text-meta sm:inline-flex"
          >
            {workflowStatus.label}
          </Chip>
        )}

        {termChip && (
          <Chip tone={termChip.tone} icon={termChip.icon} className="hidden h-6 shrink-0 px-2 text-meta 2xl:inline-flex">
            {termChip.label}
          </Chip>
        )}

      </div>

      {/* Center: centered muted branch label (copyable on click) */}
      <div className="hidden min-w-0 flex-1 items-center justify-center md:flex">
        {branch ? (
          <button
            type="button"
            onClick={handleCopyBranch}
            title={`Copy branch: ${branch}`}
            aria-label={copiedBranch ? `Copied branch ${branch}` : `Copy branch ${branch}`}
            className="inline-flex h-7 max-w-[340px] cursor-pointer items-center gap-1.5 rounded-md px-2 font-mono text-code text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
          >
            <GitBranch aria-hidden="true" className="size-3 shrink-0" />
            <span className="truncate">{branch}</span>
            {copiedBranch ? (
              <Check aria-hidden="true" className="size-3 shrink-0 text-success" />
            ) : (
              <Copy aria-hidden="true" className="size-3 shrink-0 opacity-70" />
            )}
          </button>
        ) : ticket?.title ? (
          <span className="max-w-[300px] truncate text-meta text-muted-foreground xl:hidden">{ticket.title}</span>
        ) : null}
      </div>

      {/* Right: 3 hairline-divided crisp icon clusters */}
      <div className="flex shrink-0 items-center gap-1">
        {/* Cluster 1: Contextual Diff controls (only when rightMainMode === 'changes') */}
        {rightMainMode === 'changes' && (
          <>
            <div role="group" aria-label="Diff view controls" className="hidden items-center gap-0.5 sm:inline-flex">
              <button
                type="button"
                aria-label="Split diff view"
                aria-pressed={diffViewMode === 'split'}
                title="Side-by-side split diff"
                onClick={() => onDiffViewModeChange('split')}
                className={paneButtonClass(diffViewMode === 'split')}
              >
                <Columns2 aria-hidden="true" className="size-3.5" />
              </button>
              <button
                type="button"
                aria-label="Unified diff view"
                aria-pressed={diffViewMode === 'unified'}
                title="Unified inline diff"
                onClick={() => onDiffViewModeChange('unified')}
                className={paneButtonClass(diffViewMode === 'unified')}
              >
                <AlignJustify aria-hidden="true" className="size-3.5" />
              </button>
              {onToggleWrapDiffLines && (
                <button
                  type="button"
                  aria-label="Wrap diff lines"
                  aria-pressed={wrapDiffLines}
                  title={wrapDiffLines ? 'Disable line wrap' : 'Wrap long diff lines'}
                  onClick={onToggleWrapDiffLines}
                  className={paneButtonClass(wrapDiffLines)}
                >
                  <WrapText aria-hidden="true" className="size-3.5" />
                </button>
              )}
              <button
                type="button"
                aria-label={allDiffsCollapsed ? 'Expand all diffs' : 'Collapse all diffs'}
                aria-pressed={allDiffsCollapsed}
                title={allDiffsCollapsed ? 'Expand all files' : 'Collapse all files'}
                onClick={onToggleCollapseAllDiffs}
                className={paneButtonClass(allDiffsCollapsed)}
              >
                {allDiffsCollapsed ? (
                  <ChevronsUpDown aria-hidden="true" className="size-3.5" />
                ) : (
                  <ChevronsDownUp aria-hidden="true" className="size-3.5" />
                )}
              </button>
            </div>
            <span aria-hidden="true" className="mx-0.5 hidden h-4 w-px bg-border sm:inline-block" />
          </>
        )}

        {/* Cluster 2: 4 Pane toggles (Left Sidebar | Chat | Main pane | Right Sidebar) */}
        <div role="group" aria-label="Workspace panes" className="inline-flex items-center gap-0.5">
          <button
            type="button"
            aria-label="Toggle workspaces sidebar"
            aria-pressed={leftSidebarOpen}
            title={`${WORKSPACE_SHORTCUTS.toggleLeftSidebar.label} (${WORKSPACE_SHORTCUTS.toggleLeftSidebar.shortcut})`}
            onClick={onToggleLeftSidebar}
            className={paneButtonClass(leftSidebarOpen)}
          >
            <PanelLeft aria-hidden="true" className="size-3.5" />
          </button>

          <button
            type="button"
            aria-label="Toggle chat pane"
            aria-pressed={isChatVisible}
            title="Chat pane"
            onClick={onToggleChat}
            className={paneButtonClass(isChatVisible)}
          >
            <MessageSquare aria-hidden="true" className="size-3.5" />
          </button>

          <button
            type="button"
            aria-label="Toggle main pane"
            aria-pressed={rightMainMode !== null}
            title={`${WORKSPACE_SHORTCUTS.toggleMainPane.label} (${WORKSPACE_SHORTCUTS.toggleMainPane.shortcut})`}
            onClick={onToggleMainPane}
            className={paneButtonClass(rightMainMode !== null)}
          >
            <PanelTop aria-hidden="true" className="size-3.5" />
          </button>

          <button
            type="button"
            aria-label="Toggle right sidebar"
            aria-pressed={rightSidebarOpen}
            title={`${WORKSPACE_SHORTCUTS.toggleRightSidebar.label} (${WORKSPACE_SHORTCUTS.toggleRightSidebar.shortcut})`}
            onClick={onToggleRightSidebar}
            className={paneButtonClass(rightSidebarOpen)}
          >
            <PanelRight aria-hidden="true" className="size-3.5" />
          </button>
        </div>

        <span aria-hidden="true" className="mx-0.5 h-4 w-px bg-border" />

        {/* Cluster 3: Agents button + Update button + Light/Dark Theme toggle + ⋯ ticket overflow menu */}
        <div className="inline-flex items-center gap-0.5">
          {onOpenAgents && (
            <button
              type="button"
              aria-label="Agents"
              title="Agents"
              onClick={onOpenAgents}
              className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-md px-2 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <Users aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="hidden sm:inline">Agents</span>
            </button>
          )}
          <UpdateButton variant="navbar" />
          {onThemeChange && (
            <button
              type="button"
              aria-label={themeToggleLabel}
              title={themeToggleLabel}
              onClick={() => onThemeChange(nextTheme)}
              className="inline-flex size-7 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              {resolvedTheme === 'dark' ? (
                <Sun aria-hidden="true" className="size-3.5" />
              ) : (
                <Moon aria-hidden="true" className="size-3.5" />
              )}
            </button>
          )}

          <WorkspaceOverflowMenu
            hasWorktree={Boolean(branch)}
            moveBackTargets={moveBackTargets}
            onOpenAgentCli={onOpenAgentCli ? () => onOpenAgentCli(ticketId) : undefined}
            onOpenCustomTerminalDialog={
              onOpenCustomTerminalDialog ? () => onOpenCustomTerminalDialog(ticketId) : undefined
            }
            onRefresh={onRefreshTicket ? () => onRefreshTicket(ticketId) : undefined}
            onMoveBack={moveBackTargets.length > 0 ? handleMoveBack : undefined}
            onRemoveWorktree={onRemoveWorktree ? () => onRemoveWorktree(ticketId) : undefined}
            onRemoveTicket={onRemoveTicket ? () => onRemoveTicket(ticketId) : undefined}
          />
        </div>
      </div>
      </header>
      {actionError && (
        <div
          role="alert"
          data-testid="workspace-navbar-error"
          className="flex shrink-0 items-center justify-between gap-2 border-b border-border bg-danger/10 px-3 py-1.5 text-meta text-danger"
        >
          <span className="flex min-w-0 items-center gap-1.5">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">{actionError}</span>
          </span>
          <button
            type="button"
            aria-label="Dismiss error"
            onClick={() => setActionErrorState({ ticketId, message: null })}
            className="inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded text-danger hover:bg-danger/15"
          >
            <X aria-hidden="true" className="size-3.5" />
          </button>
        </div>
      )}
    </>
  )
})
