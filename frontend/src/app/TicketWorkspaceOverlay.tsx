import {
  memo,
  useCallback,
  useEffect,
  useId,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type ReactNode,
} from 'react'
import {
  ArrowLeft,
  ArrowRight,
  Check,
  Columns2,
  Copy,
  Eye,
  GitBranch,
  GitCompare,
  Info,
  MessageSquare,
  Terminal,
  X,
} from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { Chip } from '../shared/ui/Chip'
import { ResizeHandle } from '../shared/ui/ResizeHandle'
import { useTicketTerminal } from '../features/agents/useProjectTerminals'
import { isTerminalActive, type TerminalDescriptor } from '../features/agents/terminalApi'
import { useWorkflowCard } from '../features/board/useWorkflowCards'
import { useTicketDiffStats } from '../features/git/useGitStatus'
import type { TicketDiffStats } from '../features/git/gitApi'
import { useTicket } from '../features/tickets/useTickets'
import { TicketOverflowMenu } from '../features/tickets/TicketOverflowMenu'
import { ticketStatusMeta } from '../features/workflow/WorkflowBadge'
import { COLUMNS, dragTicket, getWorkflow, type Column, type Substate } from '../features/workflow/workflowApi'
import type { Realtime } from '../lib/realtime'

export type RightPaneMode = 'changes' | 'terminal' | 'both'
export type NarrowWorkspaceTab = 'chat' | 'changes' | 'terminal' | 'info'

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

const DEFAULT_CHAT_PERCENT = 52
const MIN_CHAT_PERCENT = 32
const MAX_CHAT_PERCENT = 72
const DEFAULT_CHANGES_PERCENT = 46
const MIN_CHANGES_PERCENT = 24
const MAX_CHANGES_PERCENT = 76

export interface TicketWorkspaceOverlayProps {
  open: boolean
  projectId: string | null
  ticketId: string | null
  realtime?: Realtime | null
  autoLaunchNotice?: string | null
  onDismissAutoLaunchNotice?: () => void
  /** Optional custom launch callback wired strictly into the ⋯ overflow menu (never normal clicks). */
  onOpenCustomTerminalDialog?: (ticketId: string) => void
  /** Called when user clicks Move to Plan in the top navbar. */
  onMoveToPlan?: (ticketId: string) => void
  /** Called when user clicks Terminal in the chat composer or navbar to ensure a live PTY is focused/started. */
  onEnsureTerminal?: (ticketId: string) => void
  /** Optional callback to remove ticket from board via navbar ⋯ menu. */
  onRemoveTicket?: (ticketId: string) => void
  /** Optional callback to refresh Jira ticket via navbar ⋯ menu. */
  onRefreshTicket?: (ticketId: string) => void
  /** True when a nested modal/dialog (Setup, Launch, Conflict, Command Palette) owns Escape and Tab. */
  nestedOverlayOpen?: boolean
  onClose: () => void
  /** Left primary pane: Claude-style TicketChatPane (receives diff stats + pane focus callbacks). */
  renderChatPane?: (ctx: {
    diffStats: TicketDiffStats
    onFocusChanges: () => void
    onFocusTerminal: () => void
  }) => ReactNode
  /** Fallback static left pane for simple test harnesses. */
  chatPane?: ReactNode
  /** Collapsible slim right Info drawer (`~320px`) toggled by the `Info` navbar button. */
  infoPanel?: ReactNode
  /** Code Changes pane (ChangesWorkspace). */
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

  if (terminal.holdsWorkspaceLease && waitingDetail === 'Terminal open · workflow paused') {
    return {
      icon: Terminal,
      label: 'Workflow paused',
      tone: 'warning' as const,
    }
  }

  return null
}

function findCardTrigger(ticketId: string): HTMLElement | null {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return document.querySelector<HTMLElement>(`[data-card="${CSS.escape(ticketId)}"]`)
  }

  const safeId = ticketId.replace(/"/g, '')
  return document.querySelector<HTMLElement>(`[data-card="${safeId}"]`)
}

function isWideDesktop(): boolean {
  if (typeof window === 'undefined') {
    return false
  }

  return window.innerWidth >= 1280
}

interface WorkspaceHeaderProps {
  projectId: string
  ticketId: string
  titleId: string
  backButtonRef: { current: HTMLButtonElement | null }
  rightMode: RightPaneMode
  onRightModeChange: (mode: RightPaneMode) => void
  narrowTab: NarrowWorkspaceTab
  onNarrowTabChange: (tab: NarrowWorkspaceTab) => void
  infoOpen: boolean
  onToggleInfo: () => void
  diffStats: TicketDiffStats
  autoLaunchNotice: string | null
  onDismissAutoLaunchNotice?: () => void
  onOpenCustomTerminalDialog?: (ticketId: string) => void
  onMoveToPlan?: (ticketId: string) => void
  onEnsureTerminal?: (ticketId: string) => void
  onRemoveTicket?: (ticketId: string) => void
  onRefreshTicket?: (ticketId: string) => void
  onClose: () => void
}

/** Slim (~44px) Vibe-Kanban-inspired top navbar subscribing to ticket stores only while open. */
const TicketWorkspaceHeader = memo(function TicketWorkspaceHeader({
  projectId,
  ticketId,
  titleId,
  backButtonRef,
  rightMode,
  onRightModeChange,
  narrowTab,
  onNarrowTabChange,
  infoOpen,
  onToggleInfo,
  diffStats,
  autoLaunchNotice,
  onDismissAutoLaunchNotice,
  onOpenCustomTerminalDialog,
  onMoveToPlan,
  onEnsureTerminal,
  onRemoveTicket,
  onRefreshTicket,
  onClose,
}: WorkspaceHeaderProps) {
  const ticket = useTicket(projectId, ticketId)
  const workflow = useWorkflowCard(projectId, ticketId)
  const activeTerminal = useTicketTerminal(projectId, ticketId)
  const [copiedBranch, setCopiedBranch] = useState(false)
  const [movingToPlan, setMovingToPlan] = useState(false)
  const [canStartPlanState, setCanStartPlanState] = useState<{ key: string; allowed: boolean }>({
    key: '',
    allowed: false,
  })

  const branch = workflow?.column !== 'backlog' ? workflow?.branch ?? null : null
  const workflowStatus = workflow
    ? ticketStatusMeta(workflow.column, workflow.substate, Boolean(workflow.waiting))
    : ticket
      ? ticketStatusMeta(ticket.column as Column, (ticket.substate ?? 'idle') as Substate, false)
      : null
  const termChip = terminalStatusChip(activeTerminal, workflow?.waitingDetail)

  // D16 explicit manual Explain gate CTA only when Explain has actually passed and allowedActions permits startPlan.
  const isExplainIdle = Boolean(workflow && workflow.column === 'explain' && workflow.substate === 'idle')
  const explainGateKey = isExplainIdle ? `${ticketId}:${workflow?.revision ?? 0}:${workflow?.updatedAt ?? 0}` : ''

  useEffect(() => {
    if (!explainGateKey) {
      return
    }

    let cancelled = false
    getWorkflow(ticketId)
      .then((full) => {
        if (cancelled) {
          return
        }

        const allowed = Array.isArray(full?.allowedActions) && full.allowedActions.includes('startPlan')
        setCanStartPlanState({ key: explainGateKey, allowed })
      })
      .catch(() => {
        if (!cancelled) {
          setCanStartPlanState({ key: explainGateKey, allowed: false })
        }
      })

    return () => {
      cancelled = true
    }
  }, [ticketId, explainGateKey])

  const showMoveToPlan = isExplainIdle && canStartPlanState.key === explainGateKey && canStartPlanState.allowed
  const colIndex = workflow ? COLUMNS.findIndex((c) => c.id === workflow.column) : -1
  const moveBackTargets =
    workflow && workflow.column !== 'backlog' && colIndex > 0 ? COLUMNS.slice(0, colIndex).map((c) => c.id) : []

  const handleCopyBranch = () => {
    if (!branch) {
      return
    }

    if (typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
      void navigator.clipboard.writeText(branch).catch(() => undefined)
    }

    setCopiedBranch(true)
    window.setTimeout(() => {
      setCopiedBranch(false)
    }, 1500)
  }

  const handleMoveToPlanClick = () => {
    if (onMoveToPlan) {
      onMoveToPlan(ticketId)
      return
    }

    setMovingToPlan(true)
    void dragTicket(ticketId, 'plan')
      .catch(() => undefined)
      .finally(() => {
        setMovingToPlan(false)
      })
  }

  const handleMoveBack = (target: Column) => {
    void dragTicket(ticketId, target).catch(() => undefined)
  }

  return (
    <>
      <header className="flex h-11 shrink-0 items-center gap-2 border-b border-border bg-surface px-3">
        <Button
          ref={backButtonRef}
          variant="ghost"
          onClick={onClose}
          aria-label="Back to board"
          className="h-8 gap-1.5 px-2.5 text-[13px] font-medium"
        >
          <ArrowLeft aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Board</span>
        </Button>

        <span aria-hidden="true" className="h-4 w-px shrink-0 bg-border" />

        <div className="flex min-w-0 flex-1 items-center gap-2">
          {ticket?.issueKey && (
            <span className="shrink-0 font-mono text-[12.5px] font-medium text-muted-foreground">
              {ticket.issueKey}
            </span>
          )}
          <h2
            id={titleId}
            className="min-w-0 truncate text-[14px] font-medium text-foreground"
            title={ticket?.title}
          >
            {ticket?.title ?? 'Ticket workspace'}
          </h2>
          {workflowStatus && (
            <Chip
              tone={workflowStatus.tone}
              icon={workflowStatus.icon}
              spin={workflowStatus.spin}
              className="hidden shrink-0 sm:inline-flex"
            >
              {workflowStatus.label}
            </Chip>
          )}
          {termChip && (
            <Chip tone={termChip.tone} icon={termChip.icon} className="hidden shrink-0 xl:inline-flex">
              {termChip.label}
            </Chip>
          )}
          {showMoveToPlan && (
            <Button
              variant="primary"
              disabled={movingToPlan}
              onClick={handleMoveToPlanClick}
              className="h-7 shrink-0 gap-1 px-2.5 text-[12px]"
            >
              <span>Move to Plan</span>
              <ArrowRight aria-hidden="true" className="size-3" />
            </Button>
          )}
          {branch && (
            <button
              type="button"
              onClick={handleCopyBranch}
              title={`Copy branch: ${branch}`}
              aria-label={copiedBranch ? `Copied branch ${branch}` : `Copy branch ${branch}`}
              className="hidden h-7 max-w-[200px] shrink-0 cursor-pointer items-center gap-1 rounded-pill border border-border bg-card px-2 font-mono text-[12px] text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground md:inline-flex"
            >
              <GitBranch aria-hidden="true" className="size-3 shrink-0" />
              <span className="truncate">{branch}</span>
              {copiedBranch ? (
                <Check aria-hidden="true" className="size-3 shrink-0 text-success" />
              ) : (
                <Copy aria-hidden="true" className="size-3 shrink-0" />
              )}
            </button>
          )}
        </div>

        <div className="flex shrink-0 items-center gap-1.5">
          {/* Desktop right-pane mode toggles: Changes (N) · Terminal (>_) · Both */}
          <div
            role="group"
            aria-label="Workspace pane mode"
            className="hidden items-center rounded-pill border border-border bg-muted p-0.5 lg:inline-flex"
          >
            <button
              type="button"
              aria-pressed={rightMode === 'changes'}
              onClick={() => onRightModeChange('changes')}
              className={`inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-pill px-2.5 text-[12px] font-medium transition-colors duration-150 ${
                rightMode === 'changes'
                  ? 'bg-card text-foreground shadow-card'
                  : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <GitCompare aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Changes</span>
              {diffStats.filesChanged > 0 && (
                <span className="rounded-pill bg-muted px-1.5 font-mono text-[12px] text-foreground">
                  {diffStats.filesChanged}
                </span>
              )}
            </button>
            <button
              type="button"
              aria-pressed={rightMode === 'terminal'}
              onClick={() => {
                onRightModeChange('terminal')
                onEnsureTerminal?.(ticketId)
              }}
              className={`inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-pill px-2.5 text-[12px] font-medium transition-colors duration-150 ${
                rightMode === 'terminal'
                  ? 'bg-card text-foreground shadow-card'
                  : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <Terminal aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Terminal</span>
            </button>
            <button
              type="button"
              aria-pressed={rightMode === 'both'}
              onClick={() => {
                onRightModeChange('both')
                onEnsureTerminal?.(ticketId)
              }}
              className={`inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-pill px-2.5 text-[12px] font-medium transition-colors duration-150 ${
                rightMode === 'both'
                  ? 'bg-card text-foreground shadow-card'
                  : 'text-muted-foreground hover:text-foreground'
              }`}
            >
              <Columns2 aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Both</span>
            </button>
          </div>

          {/* Narrow (< 1024px) 4-way pane switcher: Chat · Changes · Terminal · Info */}
          <div
            role="group"
            aria-label="Workspace view"
            className="inline-flex items-center rounded-pill border border-border bg-muted p-0.5 lg:hidden"
          >
            {(
              [
                { id: 'chat', label: 'Chat', icon: MessageSquare },
                { id: 'changes', label: 'Changes', icon: GitCompare },
                { id: 'terminal', label: 'Terminal', icon: Terminal },
                { id: 'info', label: 'Info', icon: Info },
              ] as const
            ).map(({ id, label, icon: Icon }) => {
              const pressed = narrowTab === id
              return (
                <button
                  key={id}
                  type="button"
                  aria-pressed={pressed}
                  onClick={() => {
                    onNarrowTabChange(id)

                    if (id === 'terminal') {
                      onEnsureTerminal?.(ticketId)
                    }
                  }}
                  className={`inline-flex h-7 cursor-pointer items-center gap-1 rounded-pill px-2 text-[12px] font-medium transition-colors duration-150 ${
                    pressed ? 'bg-card text-foreground shadow-card' : 'text-muted-foreground hover:text-foreground'
                  }`}
                >
                  <Icon aria-hidden="true" className="size-3.5 shrink-0" />
                  <span className="hidden sm:inline">{label}</span>
                  {id === 'changes' && diffStats.filesChanged > 0 && (
                    <span className="font-mono text-[12px]">{diffStats.filesChanged}</span>
                  )}
                </button>
              )
            })}
          </div>

          {/* Desktop Info inspector drawer toggle */}
          <button
            type="button"
            aria-pressed={infoOpen}
            aria-label={infoOpen ? 'Close ticket info' : 'Open ticket info'}
            onClick={onToggleInfo}
            className={`hidden h-8 cursor-pointer items-center gap-1.5 rounded-pill border px-2.5 text-[12.5px] font-medium transition-colors duration-150 lg:inline-flex ${
              infoOpen
                ? 'border-primary/40 bg-primary/10 text-foreground'
                : 'border-border bg-card text-muted-foreground hover:bg-muted hover:text-foreground'
            }`}
          >
            <Info aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Info</span>
          </button>

          {/* Ticket overflow menu (includes demoted Custom launch… option) */}
          <TicketOverflowMenu
            busy={false}
            canRefresh={Boolean(onRefreshTicket)}
            moveBackTargets={moveBackTargets}
            onRefresh={onRefreshTicket ? () => onRefreshTicket(ticketId) : undefined}
            onMoveBack={moveBackTargets.length > 0 ? handleMoveBack : undefined}
            onRemoveTicket={onRemoveTicket ? () => onRemoveTicket(ticketId) : undefined}
            onCustomTerminalLaunch={
              onOpenCustomTerminalDialog ? () => onOpenCustomTerminalDialog(ticketId) : undefined
            }
          />
        </div>
      </header>

      {autoLaunchNotice && (
        <div
          role="status"
          className="flex shrink-0 flex-wrap items-center gap-2 border-b border-border bg-muted/60 px-3 py-1.5 text-[12.5px] text-foreground"
        >
          <Info aria-hidden="true" className="size-3.5 shrink-0 text-running" />
          <span className="min-w-0 flex-1">{autoLaunchNotice}</span>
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

/**
 * Vibe-Kanban-inspired near-fullscreen focused ticket workspace overlay.
 * Resizable 2-pane split (`Chat` ~52% left | `Workspace` Changes/Terminal/Both ~48% right)
 * plus optional collapsible slim `Info` drawer (~320px).
 * Wraps the single mounted DockContainer at a constant React tree position so opening/closing
 * or switching right-pane modes NEVER unmounts, resets, or drops active ConPTY sessions.
 */
export const TicketWorkspaceOverlay = memo(function TicketWorkspaceOverlay({
  open,
  projectId,
  ticketId,
  realtime = null,
  autoLaunchNotice = null,
  onDismissAutoLaunchNotice,
  onOpenCustomTerminalDialog,
  onMoveToPlan,
  onEnsureTerminal,
  onRemoveTicket,
  onRefreshTicket,
  nestedOverlayOpen = false,
  onClose,
  renderChatPane,
  chatPane,
  infoPanel,
  changesPanel,
  dock,
}: TicketWorkspaceOverlayProps) {
  const titleId = useId()
  const dialogRef = useRef<HTMLDivElement>(null)
  const splitContainerRef = useRef<HTMLDivElement>(null)
  const rightStackRef = useRef<HTMLDivElement>(null)
  const backButtonRef = useRef<HTMLButtonElement>(null)
  const openerRef = useRef<HTMLElement | null>(null)
  const wasOpenRef = useRef(false)
  const lastTicketIdRef = useRef<string | null>(null)
  const onCloseRef = useRef(onClose)
  const nestedOpenRef = useRef(nestedOverlayOpen)

  const isOpen = open && Boolean(projectId && ticketId)
  const diffStats = useTicketDiffStats(projectId, ticketId, realtime, isOpen)

  const [rightMode, setRightMode] = useState<RightPaneMode>('terminal')
  const [userPickedMode, setUserPickedMode] = useState(false)
  const [narrowTab, setNarrowTab] = useState<NarrowWorkspaceTab>('chat')
  const [infoOpen, setInfoOpen] = useState(false)
  const [chatPercent, setChatPercent] = useState(DEFAULT_CHAT_PERCENT)
  const [changesPercent, setChangesPercent] = useState(DEFAULT_CHANGES_PERCENT)
  const [prevSession, setPrevSession] = useState<{ open: boolean; ticketId: string | null }>({ open, ticketId })

  if (prevSession.open !== open || prevSession.ticketId !== ticketId) {
    setPrevSession({ open, ticketId })

    if (open) {
      setRightMode(isWideDesktop() && diffStats.filesChanged > 0 ? 'both' : 'terminal')
      setUserPickedMode(false)
      setNarrowTab('chat')
      setInfoOpen(false)
    }
  }

  // On wide screens (>= 1280px), if files are already changed once status hydrates and user hasn't manually switched modes, promote to Both.
  useEffect(() => {
    if (isOpen && !userPickedMode && isWideDesktop() && diffStats.filesChanged > 0 && rightMode === 'terminal') {
      setRightMode('both')
    }
  }, [isOpen, userPickedMode, diffStats.filesChanged, rightMode])

  const handleRightModeChange = useCallback((mode: RightPaneMode) => {
    setUserPickedMode(true)
    setRightMode(mode)
  }, [])

  const handleFocusChanges = useCallback(() => {
    setUserPickedMode(true)
    setRightMode((prev) => (prev === 'both' ? 'both' : 'changes'))
    setNarrowTab('changes')
  }, [])

  const handleFocusTerminal = useCallback(() => {
    setUserPickedMode(true)
    setRightMode((prev) => (prev === 'both' ? 'both' : 'terminal'))
    setNarrowTab('terminal')

    if (ticketId) {
      onEnsureTerminal?.(ticketId)
    }
  }, [ticketId, onEnsureTerminal])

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

        if (
          target?.closest('.xterm, [role="alertdialog"], [role="menu"]') ||
          document.querySelector('[role="alertdialog"], [role="menu"]')
        ) {
          return
        }

        // Ignore Escape if an inner popover dialog inside the overlay is open (focus may remain on its trigger).
        const innerDialog = target?.closest('[role="dialog"]')

        if ((innerDialog && innerDialog !== dialogRef.current) || dialogRef.current?.querySelector('[role="dialog"]')) {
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

  const handleSplitDragStart = useCallback(() => {
    if (splitContainerRef.current) {
      splitContainerRef.current.dataset.dockResizing = 'true'
    }
  }, [])

  const handleSplitDragEnd = useCallback(() => {
    if (splitContainerRef.current) {
      delete splitContainerRef.current.dataset.dockResizing
    }

    if (typeof window !== 'undefined') {
      window.dispatchEvent(new Event('kanbanshift:dock-resize-end'))
    }
  }, [])

  const handleSplitResize = useCallback((nextRightWidthPx: number) => {
    const total = splitContainerRef.current?.clientWidth ?? 1200

    if (total <= 0) {
      return
    }

    const nextChatPct = Math.round(((total - nextRightWidthPx) / total) * 100)
    setChatPercent(Math.max(MIN_CHAT_PERCENT, Math.min(MAX_CHAT_PERCENT, nextChatPct)))
  }, [])

  const handleVerticalSplitResize = useCallback((nextTerminalHeightPx: number) => {
    const total = rightStackRef.current?.clientHeight ?? 700

    if (total <= 0) {
      return
    }

    const nextChangesPct = Math.round(((total - nextTerminalHeightPx) / total) * 100)
    setChangesPercent(Math.max(MIN_CHANGES_PERCENT, Math.min(MAX_CHANGES_PERCENT, nextChangesPct)))
  }, [])

  const showChangesDesktop = rightMode === 'changes' || rightMode === 'both'
  const showTerminalDesktop = rightMode === 'terminal' || rightMode === 'both'

  const rightPaneVisibleOnNarrow = narrowTab === 'changes' || narrowTab === 'terminal'
  const rightPaneClass = !isOpen
    ? 'flex min-h-0 flex-col'
    : rightPaneVisibleOnNarrow
      ? 'flex min-h-0 min-w-0 flex-1 flex-col bg-surface lg:border-l lg:border-border'
      : 'hidden min-h-0 min-w-0 flex-1 flex-col bg-surface lg:flex lg:border-l lg:border-border'

  const changesSectionClass =
    narrowTab === 'changes'
      ? showChangesDesktop
        ? 'flex min-h-0 flex-1 flex-col overflow-hidden bg-surface'
        : 'flex min-h-0 flex-1 flex-col overflow-hidden bg-surface lg:hidden'
      : showChangesDesktop
        ? 'hidden min-h-0 flex-1 flex-col overflow-hidden bg-surface lg:flex'
        : 'hidden'

  const dockHostClass = !isOpen
    ? 'flex min-h-0 flex-col'
    : narrowTab === 'terminal'
      ? showTerminalDesktop
        ? 'flex min-h-0 flex-1 flex-col bg-card'
        : 'flex min-h-0 flex-1 flex-col bg-card lg:hidden'
      : showTerminalDesktop
        ? 'hidden min-h-0 flex-1 flex-col bg-card lg:flex'
        : 'hidden'

  const resolvedChatPane = isOpen
    ? renderChatPane
      ? renderChatPane({
          diffStats,
          onFocusChanges: handleFocusChanges,
          onFocusTerminal: handleFocusTerminal,
        })
      : chatPane
    : null

  const splitTotalWidth = splitContainerRef.current?.clientWidth ?? 1200
  const currentRightWidthPx = Math.round(((100 - chatPercent) / 100) * splitTotalWidth)
  const rightStackHeight = rightStackRef.current?.clientHeight ?? 700
  const currentTerminalHeightPx = Math.round(((100 - changesPercent) / 100) * rightStackHeight)

  return (
    <>
      {isOpen && (
        <div
          aria-hidden="true"
          data-testid="ticket-workspace-backdrop"
          onClick={onClose}
          className="fixed inset-0 z-30 bg-foreground/25 backdrop-blur-[1px]"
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
        {isOpen && projectId && ticketId ? (
          <TicketWorkspaceHeader
            projectId={projectId}
            ticketId={ticketId}
            titleId={titleId}
            backButtonRef={backButtonRef}
            rightMode={rightMode}
            onRightModeChange={handleRightModeChange}
            narrowTab={narrowTab}
            onNarrowTabChange={setNarrowTab}
            infoOpen={infoOpen}
            onToggleInfo={() => setInfoOpen((prev) => !prev)}
            diffStats={diffStats}
            autoLaunchNotice={autoLaunchNotice}
            onDismissAutoLaunchNotice={onDismissAutoLaunchNotice}
            onOpenCustomTerminalDialog={onOpenCustomTerminalDialog}
            onMoveToPlan={onMoveToPlan}
            onEnsureTerminal={onEnsureTerminal}
            onRemoveTicket={onRemoveTicket}
            onRefreshTicket={onRefreshTicket}
            onClose={onClose}
          />
        ) : null}

        <div
          ref={splitContainerRef}
          className={isOpen ? 'flex min-h-0 flex-1 overflow-hidden' : 'flex min-h-0 flex-col'}
        >
          {/* Slot 0: Left Main — Claude-style Chat & Workflow Stream (~52%) */}
          {isOpen ? (
            <div
              style={{ flexBasis: `${chatPercent}%` }}
              className={
                narrowTab === 'chat'
                  ? 'flex min-h-0 min-w-0 flex-1 flex-col bg-background lg:flex-none'
                  : 'hidden min-h-0 min-w-0 flex-col bg-background lg:flex lg:flex-none'
              }
            >
              {resolvedChatPane}
            </div>
          ) : null}

          {/* Slot 1: Horizontal split resize handle (desktop only) */}
          {isOpen ? (
            <div className="hidden lg:flex">
              <ResizeHandle
                orientation="vertical"
                label="Resize chat and workspace panes"
                value={currentRightWidthPx}
                min={Math.round(splitTotalWidth * ((100 - MAX_CHAT_PERCENT) / 100))}
                max={Math.round(splitTotalWidth * ((100 - MIN_CHAT_PERCENT) / 100))}
                onDragStart={handleSplitDragStart}
                onDragEnd={handleSplitDragEnd}
                onChange={handleSplitResize}
              />
            </div>
          ) : null}

          {/* Slot 2: Right Main — Changes + Single Stable DockContainer (ALWAYS at positional index 2!) */}
          <div ref={rightStackRef} className={rightPaneClass}>
            {/* Sub-slot 0: Code Changes pane */}
            {isOpen ? (
              <section
                aria-label="Workspace changes"
                style={rightMode === 'both' ? { flexBasis: `${changesPercent}%` } : undefined}
                className={`${changesSectionClass} ${rightMode === 'both' ? 'lg:flex-none' : ''}`}
              >
                {changesPanel}
              </section>
            ) : null}

            {/* Sub-slot 1: Vertical split handle between Changes (top) and Terminal (bottom) in Both mode */}
            {isOpen && rightMode === 'both' ? (
              <div className="hidden lg:block">
                <ResizeHandle
                  orientation="horizontal"
                  label="Resize changes and terminal panes"
                  value={currentTerminalHeightPx}
                  min={Math.round(rightStackHeight * ((100 - MAX_CHANGES_PERCENT) / 100))}
                  max={Math.round(rightStackHeight * ((100 - MIN_CHANGES_PERCENT) / 100))}
                  onDragStart={handleSplitDragStart}
                  onDragEnd={handleSplitDragEnd}
                  onChange={handleVerticalSplitResize}
                />
              </div>
            ) : null}

            {/* Sub-slot 2: Single stable DockContainer mount — NEVER remounted across open/close/mode switches */}
            <div className={dockHostClass}>{dock}</div>
          </div>

          {/* Slot 3: Collapsible slim right Info drawer (~320px) */}
          {isOpen && (infoOpen || narrowTab === 'info') && infoPanel ? (
            <aside
              aria-label="Ticket info drawer"
              className={
                narrowTab === 'info'
                  ? 'flex min-h-0 flex-1 flex-col bg-surface lg:w-[320px] lg:flex-none lg:border-l lg:border-border'
                  : 'hidden min-h-0 w-[320px] shrink-0 flex-col border-l border-border bg-surface lg:flex'
              }
            >
              {infoPanel}
            </aside>
          ) : null}
        </div>
      </div>
    </>
  )
})
