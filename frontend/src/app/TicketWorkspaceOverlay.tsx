import {
  lazy,
  memo,
  Suspense,
  useCallback,
  useEffect,
  useId,
  useRef,
  useState,
  type KeyboardEvent as ReactKeyboardEvent,
  type ReactNode,
} from 'react'
import { GitCompare, Info, X } from 'lucide-react'
import { apiErrorMessage } from '../lib/api'
import type { Realtime } from '../lib/realtime'
import type { Theme } from '../lib/theme'
import { Button } from '../shared/ui/Button'
import { ResizeHandle } from '../shared/ui/ResizeHandle'
import {
  openWorkspaceShellTerminal,
  useProjectTerminalsLoading,
  useTicketTerminals,
} from '../features/agents/useProjectTerminals'
import { useWorkflowCard } from '../features/board/useWorkflowCards'
import {
  collapseAllDiffPaths,
  expandAllDiffPaths,
  loadTicketChanges,
  setActiveFileInView,
  setDiffViewMode as setStoreDiffViewMode,
  setDiffWrapText,
  useActiveFileInView,
  useCollapsedDiffPaths,
  useDiffViewPrefs,
  useWorkspaceChanges,
  useWorkspaceDiffStats,
} from '../features/git/diffStore'
import type { MultiFileDiffFeedHandle } from '../features/git/MultiFileDiffFeed'
import type { TicketDiffStats } from '../features/git/gitApi'
import { useTicketDiffStats } from '../features/git/useGitStatus'
import {
  demoteTerminal,
  getTicketLayout,
  getWorkspaceLayoutState,
  LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH,
  MAX_CHAT_SPLIT_PERCENT,
  MIN_CHAT_SPLIT_PERCENT,
  promoteTerminal,
  setChatSplitPercent,
  setDiffViewMode as setLayoutDiffViewMode,
  setLeftSidebarOpen,
  setRightMainMode,
  setRightSectionExpanded,
  setRightSidebarOpen,
  syncResponsiveWorkspaceLayout,
  toggleAllDiffsCollapsed,
  toggleChatVisible,
  toggleLeftSidebar,
  toggleRightMainChanges,
  toggleRightSection,
  toggleRightSidebar,
  useChatSplitPercent,
  useDiffViewControls,
  useLeftSidebarOpen,
  useRightSectionsExpanded,
  useRightSidebarOpen,
  useTicketWorkspaceLayout,
  useWorkspaceShortcuts,
  WorkspaceLeftSidebar,
  WorkspaceNavbar,
  WorkspaceRightSidebar,
  WorkspaceTerminalPanel,
  type DiffViewMode,
  type RightSectionKey,
  type RightSidebarFileTreeContext,
} from '../features/workspace'

const LazyMultiFileDiffFeed = lazy(() =>
  import('../features/git/MultiFileDiffFeed').then((m) => ({ default: m.MultiFileDiffFeed })),
)

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

export interface WorkspaceChangesFeedContext {
  projectId: string
  ticketId: string
  diffViewMode: DiffViewMode
  allDiffsCollapsed: boolean
  selectedFilePath: string | null
  onSelectFile: (path: string | null) => void
  diffStats: TicketDiffStats
}

export interface TicketWorkspaceOverlayProps {
  open: boolean
  projectId: string | null
  projectName?: string | null
  ticketId: string | null
  realtime?: Realtime | null
  theme?: Theme
  onThemeChange?: (next: Theme) => void
  autoLaunchNotice?: string | null
  onDismissAutoLaunchNotice?: () => void
  onSelectTicket?: (ticketId: string) => void
  /** Called when user explicitly requests opt-in interactive CLI (`kind: "agent"`). */
  onOpenAgentCli?: (ticketId: string) => void
  /** Optional custom launch callback wired strictly into the ⋯ overflow menu (never normal clicks). */
  onOpenCustomTerminalDialog?: (ticketId: string) => void
  /** Called when user clicks Move to Plan in the top navbar. */
  onMoveToPlan?: (ticketId: string) => void
  /** Optional callback to remove ticket from board via navbar ⋯ menu. */
  onRemoveTicket?: (ticketId: string) => void
  /** Optional callback to refresh Jira ticket via navbar ⋯ menu. */
  onRefreshTicket?: (ticketId: string) => void
  /** Optional callback to remove ticket worktree via navbar ⋯ menu. */
  onRemoveWorktree?: (ticketId: string) => void
  /** True when a nested modal/dialog (Setup, Launch, Conflict, Command Palette) owns Escape and Tab. */
  nestedOverlayOpen?: boolean
  onClose: () => void
  /** Zone 2 Center-Left pane: Claude-style TicketChatPane (receives diff stats + pane focus callbacks). */
  renderChatPane?: (ctx: {
    diffStats: TicketDiffStats
    onFocusChanges: () => void
    onFocusTerminal: () => void
    onPromoteTerminal: () => void
  }) => ReactNode
  /** Fallback static left pane for simple test harnesses. */
  chatPane?: ReactNode
  /** Zone 3 Center-Right primary slot for `fe-diff-engine`'s `MultiFileDiffFeed`. */
  renderChangesFeed?: (ctx: WorkspaceChangesFeedContext) => ReactNode
  /** Backward-compatible static changes pane slot for tests or pre-merge fallbacks. */
  changesPanel?: ReactNode
  /** Zone 4 `Changes` accordion slot for `fe-diff-engine`'s folder-first `FileTree`. */
  renderFileTree?: (ctx: RightSidebarFileTreeContext) => ReactNode
  /** Zone 4 `Ticket` accordion body (`TicketPanelContainer` with `embedded` and `suppressLiveStream`). */
  infoPanel?: ReactNode
}

function findCardTrigger(ticketId: string): HTMLElement | null {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return document.querySelector<HTMLElement>(`[data-card="${CSS.escape(ticketId)}"]`)
  }

  const safeId = ticketId.replace(/"/g, '')
  return document.querySelector<HTMLElement>(`[data-card="${safeId}"]`)
}

/**
 * Full-viewport (`fixed inset-0 z-40`) 4-zone `vibe-kanban` Ticket Workspace:
 * - Zone 0: Slim 36px `WorkspaceNavbar` (← Board, key, status, Move to Plan, centered branch, diff controls, 4 pane toggles, Theme toggle, `⋯`)
 * - Zone 1: Collapsible `WorkspaceLeftSidebar` (260px Workspaces list)
 * - Zone 2: Center-Left Claude Chat (`TicketChatPane` on pure `#FFFFFF`)
 * - Zone 3: Center-Right Code Changes PRIMARY DEFAULT (`changes`, even when 0 changes; promotes Terminal ONLY via `⤢`)
 * - Zone 4: Collapsible `WorkspaceRightSidebar` (300px accordions: Changes, Git, strictly ticket-scoped Terminal, Ticket)
 */
export const TicketWorkspaceOverlay = memo(function TicketWorkspaceOverlay({
  open,
  projectId,
  projectName = null,
  ticketId,
  realtime = null,
  theme = 'light',
  onThemeChange,
  autoLaunchNotice = null,
  onDismissAutoLaunchNotice,
  onSelectTicket,
  onOpenAgentCli,
  onOpenCustomTerminalDialog,
  onMoveToPlan,
  onRemoveTicket,
  onRefreshTicket,
  onRemoveWorktree,
  nestedOverlayOpen = false,
  onClose,
  renderChatPane,
  chatPane,
  renderChangesFeed,
  changesPanel,
  renderFileTree,
  infoPanel,
}: TicketWorkspaceOverlayProps) {
  const titleId = useId()
  const dialogRef = useRef<HTMLDivElement>(null)
  const centerSplitRef = useRef<HTMLDivElement>(null)
  const chatPaneRef = useRef<HTMLDivElement>(null)
  const backButtonRef = useRef<HTMLButtonElement>(null)
  const openerRef = useRef<HTMLElement | null>(null)
  const wasOpenRef = useRef(false)
  const lastTicketIdRef = useRef<string | null>(null)
  const ticketIdRef = useRef<string | null>(ticketId)
  const onCloseRef = useRef(onClose)
  const nestedOpenRef = useRef(nestedOverlayOpen)

  const diffFeedRef = useRef<MultiFileDiffFeedHandle | null>(null)
  const pendingScrollPathRef = useRef<string | null>(null)

  const isOpen = open && Boolean(projectId && ticketId)
  const workflow = useWorkflowCard(isOpen ? projectId : null, isOpen ? ticketId : null)
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const activeDiffTicketId = isOpen && hasWorkspace ? ticketId : null
  const workspaceChanges = useWorkspaceChanges(activeDiffTicketId)
  const workspaceDiffStats = useWorkspaceDiffStats(activeDiffTicketId)
  const activeFileInView = useActiveFileInView(activeDiffTicketId)
  const collapsedDiffPaths = useCollapsedDiffPaths(activeDiffTicketId)
  const liveDiffStats = useTicketDiffStats(projectId, ticketId, realtime, isOpen && hasWorkspace)
  const diffStats: TicketDiffStats = workspaceChanges.changes ? workspaceDiffStats : liveDiffStats
  const ticketTerminals = useTicketTerminals(isOpen ? projectId : null, isOpen ? ticketId : null)
  const terminalsLoading = useProjectTerminalsLoading(isOpen ? projectId : null)

  const leftSidebarOpen = useLeftSidebarOpen()
  const rightSidebarOpen = useRightSidebarOpen()
  const chatSplitPercent = useChatSplitPercent()
  const rightSectionsExpanded = useRightSectionsExpanded()
  const { diffViewMode, allDiffsCollapsed: layoutAllDiffsCollapsed } = useDiffViewControls()
  const diffViewPrefs = useDiffViewPrefs()
  const ticketLayout = useTicketWorkspaceLayout(ticketId)

  const [selectedFileState, setSelectedFileState] = useState<{ ticketId: string | null; path: string | null }>({
    ticketId: null,
    path: null,
  })
  const [launchingShellTicketId, setLaunchingShellTicketId] = useState<string | null>(null)
  const [shellErrorState, setShellErrorState] = useState<{ ticketId: string | null; message: string | null }>({
    ticketId: null,
    message: null,
  })
  const [centerWidth, setCenterWidth] = useState(1000)
  const shellInFlightTicketsRef = useRef<Set<string>>(new Set())

  const launchingShell = ticketId !== null && launchingShellTicketId === ticketId
  const shellError = shellErrorState.ticketId === ticketId ? shellErrorState.message : null

  const selectedFilePath =
    activeFileInView ?? (selectedFileState.ticketId === ticketId ? selectedFileState.path : null)

  const setSelectedFilePath = useCallback(
    (path: string | null) => {
      setSelectedFileState({ ticketId, path })
    },
    [ticketId],
  )

  const allDiffsCollapsed =
    workspaceChanges.files.length > 0
      ? workspaceChanges.files.every((file) => collapsedDiffPaths.has(file.path))
      : layoutAllDiffsCollapsed

  const attachDiffFeedRef = useCallback((handle: MultiFileDiffFeedHandle | null) => {
    diffFeedRef.current = handle

    if (handle && pendingScrollPathRef.current) {
      const target = pendingScrollPathRef.current
      pendingScrollPathRef.current = null
      handle.scrollToFile(target)
    }
  }, [])

  // Preload diffStore for the RightSidebar FileTree even when workspace opens in promoted terminal mode.
  useEffect(() => {
    if (!activeDiffTicketId || ticketLayout.rightMainMode === 'changes') {
      return
    }

    if (workspaceChanges.changes === null && !workspaceChanges.loading) {
      void loadTicketChanges(activeDiffTicketId)
    }
  }, [activeDiffTicketId, ticketLayout.rightMainMode, workspaceChanges.changes, workspaceChanges.loading])

  useWorkspaceShortcuts({
    enabled: isOpen,
    ticketId,
    nestedOverlayOpen,
  })

  useEffect(() => {
    ticketIdRef.current = ticketId
    onCloseRef.current = onClose
    nestedOpenRef.current = nestedOverlayOpen
  }, [ticketId, onClose, nestedOverlayOpen])

  useEffect(() => {
    if (isOpen && ticketId) {
      lastTicketIdRef.current = ticketId
    }
  }, [isOpen, ticketId])

  useEffect(() => {
    if (!isOpen) {
      return undefined
    }

    let wasNarrow = window.innerWidth <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH

    const onResize = () => {
      const isNarrow = window.innerWidth <= LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH

      if (isNarrow && !wasNarrow) {
        syncResponsiveWorkspaceLayout(ticketIdRef.current)
      }

      wasNarrow = isNarrow
    }

    window.addEventListener('resize', onResize)
    return () => window.removeEventListener('resize', onResize)
  }, [isOpen])

  useEffect(() => {
    if (!isOpen) {
      return undefined
    }

    const el = centerSplitRef.current

    if (!el) {
      return undefined
    }

    const updateWidth = () => {
      const measured = Math.round(el.clientWidth)

      if (measured > 0) {
        setCenterWidth((prev) => (prev === measured ? prev : measured))
      }
    }

    updateWidth()

    if (typeof ResizeObserver === 'undefined') {
      return undefined
    }

    const observer = new ResizeObserver(updateWidth)
    observer.observe(el)
    return () => observer.disconnect()
  }, [isOpen])

  useEffect(() => {
    if (isOpen && !wasOpenRef.current) {
      wasOpenRef.current = true
      syncResponsiveWorkspaceLayout(ticketIdRef.current)
      openerRef.current = document.activeElement instanceof HTMLElement ? document.activeElement : null

      if (dialogRef.current && !dialogRef.current.contains(document.activeElement)) {
        backButtonRef.current?.focus()
      }
    } else if (!isOpen && wasOpenRef.current) {
      wasOpenRef.current = false
      const opener = openerRef.current
      openerRef.current = null

      if (opener && opener.isConnected) {
        opener.focus()
      } else if (lastTicketIdRef.current) {
        findCardTrigger(lastTicketIdRef.current)?.focus()
      }
    }
  }, [isOpen])

  useEffect(() => {
    if (!isOpen) {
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

      const focusable = Array.from(container.querySelectorAll<HTMLElement>(FOCUSABLE_SELECTOR)).filter(
        (element) => element.checkVisibility?.({ visibilityProperty: true }) ?? true,
      )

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
  }, [isOpen])

  const handleOverlayKeyDown = (e: ReactKeyboardEvent<HTMLDivElement>) => {
    // Prevent Board's window-level J/K navigation from stealing focus while inside the overlay.
    if (!e.ctrlKey && !e.metaKey && !e.altKey && (e.key === 'j' || e.key === 'k')) {
      e.stopPropagation()
    }
  }

  const canLaunchShell = hasWorkspace

  const launchShell = useCallback(
    (suppressSidebarExpand = false) => {
      if (!projectId || !ticketId || !canLaunchShell || shellInFlightTicketsRef.current.has(ticketId)) {
        return
      }

      const targetTicketId = ticketId
      const isPromotedNow =
        suppressSidebarExpand || getTicketLayout(getWorkspaceLayoutState(), targetTicketId).terminalPromoted

      if (!isPromotedNow) {
        setRightSidebarOpen(true)
        setRightSectionExpanded('terminal', true)
      }

      shellInFlightTicketsRef.current.add(targetTicketId)
      setLaunchingShellTicketId(targetTicketId)
      setShellErrorState({ ticketId: targetTicketId, message: null })

      void openWorkspaceShellTerminal(projectId, targetTicketId)
        .catch((error: unknown) => {
          setShellErrorState({
            ticketId: targetTicketId,
            message: apiErrorMessage(error, 'Could not launch a workspace shell right now.'),
          })
        })
        .finally(() => {
          shellInFlightTicketsRef.current.delete(targetTicketId)
          setLaunchingShellTicketId((prev) => (prev === targetTicketId ? null : prev))
        })
    },
    [projectId, ticketId, canLaunchShell],
  )

  const handleLaunchShell = useCallback(() => {
    launchShell(false)
  }, [launchShell])

  const handleToggleRightSection = useCallback(
    (section: RightSectionKey) => {
      const willExpand = !rightSectionsExpanded[section]
      toggleRightSection(section)

      if (section === 'terminal' && willExpand && !terminalsLoading && ticketTerminals.length === 0 && canLaunchShell) {
        launchShell(false)
      }
    },
    [rightSectionsExpanded, terminalsLoading, ticketTerminals.length, canLaunchShell, launchShell],
  )

  const handlePromoteTerminal = useCallback(() => {
    if (!ticketId) {
      return
    }

    promoteTerminal(ticketId)

    if (!terminalsLoading && ticketTerminals.length === 0 && canLaunchShell) {
      launchShell(true)
    }
  }, [ticketId, terminalsLoading, ticketTerminals.length, canLaunchShell, launchShell])

  const handleFocusPromotedTerminal = useCallback(() => {
    if (!ticketId) {
      return
    }

    promoteTerminal(ticketId)
  }, [ticketId])

  const handleDemoteTerminal = useCallback(() => {
    if (!ticketId) {
      return
    }

    demoteTerminal(ticketId)
  }, [ticketId])

  const handleOpenAgentCli = useCallback(() => {
    if (!ticketId) {
      return
    }

    onOpenAgentCli?.(ticketId)
  }, [ticketId, onOpenAgentCli])

  const handleFocusChanges = useCallback(() => {
    if (!ticketId) {
      return
    }

    setRightMainMode(ticketId, 'changes')
  }, [ticketId])

  const handleDiffViewModeChange = useCallback((mode: DiffViewMode) => {
    setLayoutDiffViewMode(mode)
    setStoreDiffViewMode(mode)
  }, [])

  const handleToggleWrapDiffLines = useCallback(() => {
    setDiffWrapText(!diffViewPrefs.wrapText)
  }, [diffViewPrefs.wrapText])

  const handleToggleCollapseAllDiffs = useCallback(() => {
    if (activeDiffTicketId && workspaceChanges.files.length > 0) {
      if (allDiffsCollapsed) {
        if (diffFeedRef.current) {
          diffFeedRef.current.expandAll()
        } else {
          expandAllDiffPaths(activeDiffTicketId)
        }
      } else if (diffFeedRef.current) {
        diffFeedRef.current.collapseAll()
      } else {
        collapseAllDiffPaths(activeDiffTicketId)
      }

      return
    }

    toggleAllDiffsCollapsed()
  }, [activeDiffTicketId, workspaceChanges.files.length, allDiffsCollapsed])

  const handleSelectFileFromTree = useCallback(
    (path: string) => {
      setSelectedFilePath(path)

      if (ticketId) {
        setActiveFileInView(ticketId, path, { immediate: true })
        setRightMainMode(ticketId, 'changes')
      }

      if (diffFeedRef.current) {
        diffFeedRef.current.scrollToFile(path)
      } else {
        pendingScrollPathRef.current = path
      }
    },
    [ticketId, setSelectedFilePath],
  )

  const handleSplitDragStart = useCallback(() => {
    if (centerSplitRef.current) {
      centerSplitRef.current.dataset.dockResizing = 'true'
    }
  }, [])

  const handleSplitDrag = useCallback((nextRightWidthPx: number) => {
    const total = centerSplitRef.current?.clientWidth ?? 1000

    if (total <= 0 || !chatPaneRef.current) {
      return
    }

    // Direct DOM mutation during drag: zero React re-renders per pointermove frame!
    const nextChatPct = Math.max(
      MIN_CHAT_SPLIT_PERCENT,
      Math.min(MAX_CHAT_SPLIT_PERCENT, Math.round(((total - nextRightWidthPx) / total) * 100)),
    )
    chatPaneRef.current.style.flexBasis = `${nextChatPct}%`
  }, [])

  const handleSplitDragEnd = useCallback(() => {
    if (centerSplitRef.current) {
      delete centerSplitRef.current.dataset.dockResizing
    }

    if (typeof window !== 'undefined') {
      window.dispatchEvent(new Event('kanbanshift:dock-resize-end'))
    }
  }, [])

  const handleSplitCommit = useCallback((nextRightWidthPx: number) => {
    const total = centerSplitRef.current?.clientWidth ?? 1000

    if (total <= 0) {
      return
    }

    const nextChatPct = Math.round(((total - nextRightWidthPx) / total) * 100)
    setChatSplitPercent(nextChatPct)
  }, [])

  if (!isOpen || !projectId || !ticketId) {
    return null
  }

  const showChat = ticketLayout.isChatVisible
  const showRightMain = ticketLayout.rightMainMode !== null
  const showSplitHandle = showChat && showRightMain
  const currentRightWidthPx = Math.round(((100 - chatSplitPercent) / 100) * centerWidth)

  const resolvedChatPane = renderChatPane
    ? renderChatPane({
        diffStats,
        onFocusChanges: handleFocusChanges,
        onFocusTerminal: handleOpenAgentCli,
        onPromoteTerminal: handleFocusPromotedTerminal,
      })
    : chatPane

  const resolvedChangesPane = renderChangesFeed
    ? renderChangesFeed({
        projectId,
        ticketId,
        diffViewMode,
        allDiffsCollapsed,
        selectedFilePath,
        onSelectFile: setSelectedFilePath,
        diffStats,
      })
    : changesPanel ??
      (hasWorkspace ? (
        <Suspense
          fallback={
            <div className="flex min-h-0 flex-1 items-center justify-center bg-surface p-6 text-[13px] text-muted-foreground">
              Loading changes…
            </div>
          }
        >
          <LazyMultiFileDiffFeed
            key={ticketId}
            ref={attachDiffFeedRef}
            projectId={projectId}
            ticketId={ticketId}
            viewMode={diffViewMode}
            wrapText={diffViewPrefs.wrapText}
            disabled={workflow?.substate === 'running'}
            realtime={realtime}
            onActiveFileChange={setSelectedFilePath}
          />
        </Suspense>
      ) : (
        <div
          data-testid="workspace-changes-empty"
          className="flex min-h-0 flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground"
        >
          <GitCompare aria-hidden="true" className="size-6 opacity-50" />
          <p className="text-[13.5px] font-medium text-foreground">No changes yet</p>
          <p className="max-w-xs text-[12.5px]">Workspace diffs will appear here as files change.</p>
        </div>
      ))

  return (
    <div
      ref={dialogRef}
      role="dialog"
      aria-modal="true"
      aria-labelledby={titleId}
      tabIndex={-1}
      data-testid="ticket-workspace-overlay"
      onKeyDown={handleOverlayKeyDown}
      className="fixed inset-0 z-40 flex flex-col overflow-hidden bg-background focus:outline-none"
    >
      {/* Zone 0: Slim 36px Workspace Navbar */}
      <WorkspaceNavbar
        projectId={projectId}
        ticketId={ticketId}
        titleId={titleId}
        backButtonRef={backButtonRef}
        theme={theme}
        onThemeChange={onThemeChange}
        leftSidebarOpen={leftSidebarOpen}
        rightSidebarOpen={rightSidebarOpen}
        isChatVisible={ticketLayout.isChatVisible}
        rightMainMode={ticketLayout.rightMainMode}
        diffViewMode={diffViewMode}
        wrapDiffLines={diffViewPrefs.wrapText}
        allDiffsCollapsed={allDiffsCollapsed}
        diffStats={diffStats}
        onToggleLeftSidebar={toggleLeftSidebar}
        onToggleChat={() => toggleChatVisible(ticketId)}
        onToggleChanges={() => toggleRightMainChanges(ticketId)}
        onToggleRightSidebar={toggleRightSidebar}
        onDiffViewModeChange={handleDiffViewModeChange}
        onToggleWrapDiffLines={handleToggleWrapDiffLines}
        onToggleCollapseAllDiffs={handleToggleCollapseAllDiffs}
        onMoveToPlan={onMoveToPlan}
        onOpenAgentCli={onOpenAgentCli}
        onOpenCustomTerminalDialog={onOpenCustomTerminalDialog}
        onRefreshTicket={onRefreshTicket}
        onRemoveWorktree={onRemoveWorktree}
        onRemoveTicket={onRemoveTicket}
        onClose={onClose}
      />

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

      {/* 4-Zone Workspace Body: Left Sidebar | Chat | Right Main (Changes / Promoted Terminal) | Right Sidebar */}
      <div className="flex min-h-0 flex-1 overflow-hidden">
        {/* Zone 1: Collapsible Workspaces Left Sidebar */}
        {leftSidebarOpen && (
          <WorkspaceLeftSidebar
            projectId={projectId}
            activeTicketId={ticketId}
            activeDiffStats={diffStats}
            onSelectTicket={(nextId) => onSelectTicket?.(nextId)}
            onClose={() => setLeftSidebarOpen(false)}
          />
        )}

        {/* Center Split: Zone 2 (Chat) + ResizeHandle + Zone 3 (Right Main) */}
        <div ref={centerSplitRef} className="flex min-h-0 min-w-0 flex-1 overflow-hidden">
          {showChat && (
            <div
              ref={chatPaneRef}
              style={showSplitHandle ? { flexBasis: `${chatSplitPercent}%` } : undefined}
              className={
                showSplitHandle
                  ? 'flex min-h-0 min-w-0 flex-none flex-col bg-background'
                  : 'flex min-h-0 min-w-0 flex-1 flex-col bg-background'
              }
            >
              {resolvedChatPane}
            </div>
          )}

          {showSplitHandle && (
            <ResizeHandle
              orientation="vertical"
              label="Resize chat and workspace panes"
              value={currentRightWidthPx}
              min={Math.round(centerWidth * ((100 - MAX_CHAT_SPLIT_PERCENT) / 100))}
              max={Math.round(centerWidth * ((100 - MIN_CHAT_SPLIT_PERCENT) / 100))}
              onDragStart={handleSplitDragStart}
              onDrag={handleSplitDrag}
              onDragEnd={handleSplitDragEnd}
              onChange={handleSplitCommit}
            />
          )}

          {showRightMain && (
            <div
              className={`flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-surface ${
                showChat ? 'border-l border-border' : ''
              }`}
            >
              {ticketLayout.rightMainMode === 'terminal' && ticketLayout.terminalPromoted ? (
                <WorkspaceTerminalPanel
                  key={ticketId}
                  projectId={projectId}
                  ticketId={ticketId}
                  realtime={realtime}
                  promoted
                  canLaunchShell={canLaunchShell}
                  launchingShell={launchingShell}
                  launchError={shellError}
                  onLaunchShell={handleLaunchShell}
                  onOpenAgentCli={handleOpenAgentCli}
                  onDemote={handleDemoteTerminal}
                />
              ) : (
                <section
                  aria-label="Workspace changes"
                  className="flex min-h-0 flex-1 flex-col overflow-hidden bg-surface"
                >
                  {resolvedChangesPane}
                </section>
              )}
            </div>
          )}
        </div>

        {/* Zone 4: Collapsible Right Sidebar (Changes | Git | Terminal | Ticket) */}
        {rightSidebarOpen && (
          <WorkspaceRightSidebar
            projectId={projectId}
            projectName={projectName}
            ticketId={ticketId}
            realtime={realtime}
            diffStats={diffStats}
            selectedFilePath={selectedFilePath}
            expandedSections={rightSectionsExpanded}
            terminalPromoted={ticketLayout.terminalPromoted}
            launchingShell={launchingShell}
            shellError={shellError}
            onToggleSection={handleToggleRightSection}
            onSelectFile={handleSelectFileFromTree}
            onLaunchShell={handleLaunchShell}
            onOpenAgentCli={handleOpenAgentCli}
            onPromoteTerminal={handlePromoteTerminal}
            onDemoteTerminal={handleDemoteTerminal}
            renderFileTree={renderFileTree}
            ticketInfoPanel={infoPanel}
          />
        )}
      </div>
    </div>
  )
})
