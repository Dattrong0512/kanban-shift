import {
  lazy,
  memo,
  Suspense,
  useCallback,
  useEffect,
  useId,
  useLayoutEffect,
  useMemo,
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
import { TabPanel, Tabs } from '../shared/ui/Tabs'
import { isTerminalActive, type StartTerminalRequest } from '../features/agents/terminalApi'
import {
  openWorkspaceShellTerminal,
  useTicketTerminals,
} from '../features/agents/useProjectTerminals'
import { patchWorkflowCardModels, refreshWorkflowCards, useWorkflowCard } from '../features/board/useWorkflowCards'
import { getTicket } from '../features/jira/jiraApi'
import { useTicket } from '../features/tickets/useTickets'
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
import { openFile } from '../features/git/checkoutApi'
import type { MultiFileDiffFeedHandle } from '../features/git/MultiFileDiffFeed'
import {
  changeStage,
  explainMissingDiff,
  saveEditedFile,
  setCheckoutDiffMode,
  stashChanges,
  useCheckoutView,
  useSyncCheckouts,
  type UndoRequest,
} from '../features/git/checkoutStore'
import { UndoDialog } from '../features/git/GitDialogs'
import { pathsOf } from '../features/git/GitFileList'
import type { DiffMode, TicketDiffStats, WorkspaceFileChangeDto } from '../features/git/gitApi'
import { useTicketDiffStats } from '../features/git/useGitStatus'
import {
  defaultTabFor,
  getTicketLayout,
  getWorkspaceLayoutState,
  LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH,
  MAX_CHAT_SPLIT_PERCENT,
  MIN_CHAT_SPLIT_PERCENT,
  promoteTerminal,
  setChatSplitPercent,
  setDiffViewMode as setLayoutDiffViewMode,
  setLeftSidebarOpen,
  setRequestingChanges,
  setRightMainMode,
  setRightSidebarWidth,
  syncResponsiveWorkspaceLayout,
  syncTicketStep,
  toggleAllDiffsCollapsed,
  toggleChatVisible,
  toggleLeftSidebar,
  toggleRightMain,
  toggleRightSection,
  toggleRightSidebar,
  useChatSplitPercent,
  useDiffViewControls,
  useLeftSidebarOpen,
  useRightSectionsExpanded,
  useRightSidebarOpen,
  useRightSidebarWidth,
  useTicketWorkspaceLayout,
  useWorkspaceShortcuts,
  WorkspaceLeftSidebar,
  WorkspaceNavbar,
  WorkspaceRightSidebar,
  WorkspaceTerminalPanel,
  type DiffViewMode,
  type WorkspaceTab,
} from '../features/workspace'
import { ChangesSummary } from '../features/workflow/ChangesSummary'
import { PlanWorkspace } from '../features/workflow/PlanWorkspace'
import type { Column } from '../features/workflow/workflowApi'
import { ChangesScreen, TestScreen } from './ticketScreens'

const TicketAgentsDialog = lazy(() =>
  import('../features/workflow/TicketAgentsDialog').then((m) => ({ default: m.TicketAgentsDialog })),
)
const TicketAgentsMonitorDialog = lazy(() =>
  import('../features/agents/TicketAgentsPanel').then((m) => ({ default: m.TicketAgentsMonitorDialog })),
)

const FOCUSABLE_SELECTOR =
  'button:not([disabled]), [href], input:not([disabled]), select:not([disabled]), textarea:not([disabled]), [tabindex]:not([tabindex="-1"])'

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
  /** Opens a workflow step's own session in the Terminal tab. */
  onResumeSessionInTerminal?: (ticketId: string, request: StartTerminalRequest) => void | Promise<void>
  /** Opens Browser QA in the project settings. */
  onOpenQaSettings?: () => void
  onOpenVerificationSettings?: () => void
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
    changedFiles: readonly WorkspaceFileChangeDto[]
    onOpenFile: (path: string) => void
    onFocusChanges: () => void
    onFocusTerminal: () => void
    onPromoteTerminal: () => void
    onOpenTab: (tab: WorkspaceTab, requestChanges?: boolean) => void
  }) => ReactNode
  /** Fallback static left pane for simple test harnesses. */
  chatPane?: ReactNode
  /** Fallback static changes pane for simple test harnesses. */
  changesPanel?: ReactNode
  /** Ticket tab body (`TicketPanelContainer` with `embedded` and `suppressLiveStream`). */
  infoPanel?: ReactNode
  /** Incremented by a child surface (such as TicketPanel's team phase line) to open the Agents monitor. */
  agentsOpenRequest?: number
}

function findCardTrigger(ticketId: string): HTMLElement | null {
  if (typeof CSS !== 'undefined' && typeof CSS.escape === 'function') {
    return document.querySelector<HTMLElement>(`[data-card="${CSS.escape(ticketId)}"]`)
  }

  const safeId = ticketId.replace(/"/g, '')
  return document.querySelector<HTMLElement>(`[data-card="${safeId}"]`)
}

/**
 * Full-viewport (`fixed inset-0 z-40`) 4-zone Ticket Workspace:
 * - Zone 0: `WorkspaceNavbar` (← Board, key, status, branch, diff controls, 4 pane toggles, theme, `⋯`)
 * - Zone 1: Collapsible `WorkspaceLeftSidebar` (260px Workspaces list)
 * - Zone 2: Center-Left Claude Chat (`TicketChatPane` on pure `#FFFFFF`)
 * - Zone 3: Main pane with the Plan, Changes, Terminal and Ticket tabs. The tab follows the workflow step.
 * - Zone 4: Collapsible, resizable `WorkspaceRightSidebar` (Files, Git)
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
  onResumeSessionInTerminal,
  onOpenQaSettings,
  onOpenVerificationSettings,
  onRemoveTicket,
  onRefreshTicket,
  onRemoveWorktree,
  nestedOverlayOpen = false,
  onClose,
  renderChatPane,
  chatPane,
  changesPanel,
  infoPanel,
  agentsOpenRequest = 0,
}: TicketWorkspaceOverlayProps) {
  const titleId = useId()
  const tabsId = useId()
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
  /** The step in which the user last picked a tab, per ticket. That tab stays until the next step. */
  const pickedTabStepRef = useRef(new Map<string, Column>())

  const isOpen = open && Boolean(projectId && ticketId)
  const workflow = useWorkflowCard(isOpen ? projectId : null, isOpen ? ticketId : null)
  const storeTicket = useTicket(isOpen ? projectId : null, isOpen ? ticketId : null)
  const [agentsMonitorTicketId, setAgentsMonitorTicketId] = useState<string | null>(null)
  const [agentsDialogTicketId, setAgentsDialogTicketId] = useState<string | null>(null)
  const [seenAgentsOpenRequest, setSeenAgentsOpenRequest] = useState(agentsOpenRequest)
  if (agentsOpenRequest !== seenAgentsOpenRequest) {
    setSeenAgentsOpenRequest(agentsOpenRequest)
    if (isOpen && ticketId && agentsOpenRequest > 0) {
      setAgentsMonitorTicketId(ticketId)
    }
  }
  const agentsMonitorOpen = isOpen && agentsMonitorTicketId === ticketId
  const agentsDialogOpen = isOpen && agentsDialogTicketId === ticketId
  const [fetchedJiraUrl, setFetchedJiraUrl] = useState<{ ticketId: string; url: string | null } | null>(null)
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const effectiveNestedOpen = nestedOverlayOpen || agentsDialogOpen || agentsMonitorOpen
  const checkoutView = useCheckoutView(isOpen ? projectId : null, isOpen ? ticketId : null, hasWorkspace)
  useSyncCheckouts(isOpen ? projectId : null, checkoutView.checkout, realtime)
  const activeDiffTicketId = checkoutView.diffKey
  const workspaceChanges = useWorkspaceChanges(activeDiffTicketId)
  const workspaceDiffStats = useWorkspaceDiffStats(activeDiffTicketId)
  const activeFileInView = useActiveFileInView(activeDiffTicketId)
  const collapsedDiffPaths = useCollapsedDiffPaths(activeDiffTicketId)
  const liveDiffStats = useTicketDiffStats(projectId, ticketId, realtime, isOpen && hasWorkspace)
  const diffStats: TicketDiffStats = workspaceChanges.changes ? workspaceDiffStats : liveDiffStats
  const ticketTerminals = useTicketTerminals(isOpen ? projectId : null, isOpen ? ticketId : null)
  const activeTerminalCount = ticketTerminals.filter((t) => isTerminalActive(t.status)).length

  const leftSidebarOpen = useLeftSidebarOpen()
  const rightSidebarOpen = useRightSidebarOpen()
  const rightSidebarWidth = useRightSidebarWidth()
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

  // Match the open tab to the workflow step before the first paint.
  const step = isOpen ? workflow?.column ?? null : null
  useLayoutEffect(() => {
    if (ticketId && step) {
      if (pickedTabStepRef.current.get(ticketId) !== step) {
        pickedTabStepRef.current.delete(ticketId)
      }

      syncTicketStep(ticketId, step)
    }
  }, [ticketId, step])

  // Explain's questions wait in the Plan tab. Leaves any tab but the default one alone, and one the user picked in this step.
  const handleExplainReady = useCallback(() => {
    if (!ticketId || pickedTabStepRef.current.has(ticketId)) {
      return
    }

    if (getTicketLayout(getWorkspaceLayoutState(), ticketId).rightMainMode === defaultTabFor(step)) {
      setRightMainMode(ticketId, 'plan')
    }
  }, [ticketId, step])

  // Preload diffStore for the RightSidebar FileTree while another tab is open.
  useEffect(() => {
    if (!activeDiffTicketId || ticketLayout.rightMainMode === 'changes') {
      return
    }

    if (workspaceChanges.changes === null && !workspaceChanges.loading) {
      void loadTicketChanges(activeDiffTicketId)
    }
  }, [activeDiffTicketId, ticketLayout.rightMainMode, workspaceChanges.changes, workspaceChanges.loading])

  const storeJiraUrl = (storeTicket as { jiraUrl?: string | null } | undefined)?.jiraUrl
  const resolvedJiraUrl =
    storeJiraUrl !== undefined
      ? storeJiraUrl
      : fetchedJiraUrl?.ticketId === ticketId
        ? fetchedJiraUrl.url
        : null

  useEffect(() => {
    if (!isOpen || !ticketId || storeJiraUrl !== undefined) {
      return undefined
    }

    let cancelled = false
    getTicket(ticketId)
      .then((detail) => {
        if (!cancelled && detail && typeof detail.jiraUrl === 'string') {
          setFetchedJiraUrl({ ticketId, url: detail.jiraUrl })
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [isOpen, ticketId, storeJiraUrl])

  useWorkspaceShortcuts({
    enabled: isOpen,
    ticketId,
    nestedOverlayOpen: effectiveNestedOpen,
  })

  useEffect(() => {
    ticketIdRef.current = ticketId
    onCloseRef.current = onClose
    nestedOpenRef.current = effectiveNestedOpen
  }, [ticketId, onClose, effectiveNestedOpen])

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

  const handleLaunchShell = useCallback(() => {
    if (!projectId || !ticketId || !canLaunchShell || shellInFlightTicketsRef.current.has(ticketId)) {
      return
    }

    const targetTicketId = ticketId
    promoteTerminal(targetTicketId)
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
  }, [projectId, ticketId, canLaunchShell])

  const handleOpenTab = useCallback(
    (tab: WorkspaceTab, requestChanges = false) => {
      if (!ticketId) {
        return
      }

      if (step) {
        pickedTabStepRef.current.set(ticketId, step)
      }

      setRightMainMode(ticketId, tab)

      if (requestChanges) {
        setRequestingChanges(ticketId, tab)
      }
    },
    [ticketId, step],
  )

  const handleOpenTerminalTab = useCallback(() => handleOpenTab('terminal'), [handleOpenTab])

  const handleRequestPlanChanges = useCallback(
    (open: boolean) => {
      if (ticketId) {
        setRequestingChanges(ticketId, open ? 'plan' : null)
      }
    },
    [ticketId],
  )

  const handleRequestCodeChanges = useCallback(
    (open: boolean) => {
      if (ticketId) {
        setRequestingChanges(ticketId, open ? 'changes' : null)
      }
    },
    [ticketId],
  )

  const handleResumeSession = useCallback(
    (request: StartTerminalRequest) => {
      if (ticketId) {
        void onResumeSessionInTerminal?.(ticketId, request)
      }
    },
    [ticketId, onResumeSessionInTerminal],
  )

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
    (path: string, mode: DiffMode = 'current') => {
      if (ticketId && checkoutView.mode !== mode) {
        setCheckoutDiffMode(ticketId, mode)
        pendingScrollPathRef.current = path
        setRightMainMode(ticketId, 'changes')
        return
      }

      setSelectedFilePath(path)

      if (ticketId) {
        setActiveFileInView(activeDiffTicketId ?? ticketId, path, { immediate: true })
        setRightMainMode(ticketId, 'changes')
      }

      if (diffFeedRef.current) {
        diffFeedRef.current.scrollToFile(path)
      } else {
        pendingScrollPathRef.current = path
      }
    },
    [ticketId, activeDiffTicketId, checkoutView.mode, setSelectedFilePath],
  )

  const shownCheckout = checkoutView.checkout
  const explainMissing = useMemo(
    () => (projectId && shownCheckout ? (path: string) => explainMissingDiff(projectId, shownCheckout, path) : undefined),
    [projectId, shownCheckout],
  )

  const [undo, setUndo] = useState<UndoRequest | null>(null)
  const handleUndo = useCallback((files: readonly WorkspaceFileChangeDto[]) => {
    // The diff compares with the last commit, so Undo goes back to it.
    const request: UndoRequest = { tracked: [], created: [], includeStaged: true }

    for (const file of files) {
      // Git only knows a rename once it is staged. Before that it is a missing file and a new one.
      const renamed = file.status === 'renamed' && !file.staged && file.oldPath

      if (renamed) {
        request.tracked.push(renamed)
      }

      const list = renamed || file.untracked || file.status === 'added' ? request.created : request.tracked
      list.push(file.path)
    }

    setUndo(request)
  }, [])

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
  const mode = ticketLayout.rightMainMode ?? 'ticket'
  const showRightMain = ticketLayout.rightMainMode !== null
  const showSplitHandle = showChat && showRightMain
  const currentRightWidthPx = Math.round(((100 - chatSplitPercent) / 100) * centerWidth)

  const resolvedChatPane = renderChatPane
    ? renderChatPane({
        diffStats,
        changedFiles: hasWorkspace ? workspaceChanges.files : [],
        onOpenFile: handleSelectFileFromTree,
        onFocusChanges: handleFocusChanges,
        onFocusTerminal: handleOpenAgentCli,
        onPromoteTerminal: handleOpenTerminalTab,
        onOpenTab: handleOpenTab,
      })
    : chatPane

  const resolvedChangesPane =
    changesPanel ??
      (activeDiffTicketId ? (
        <Suspense
          fallback={
            <div className="flex min-h-0 flex-1 items-center justify-center bg-surface p-6 text-ui text-muted-foreground">
              Loading changes…
            </div>
          }
        >
          <ChangesScreen
            key={activeDiffTicketId}
            ref={attachDiffFeedRef}
            viewKey={activeDiffTicketId}
            onToggleStage={checkoutView.checkout && checkoutView.mode === 'current'
              ? (file, stage) => changeStage(projectId, checkoutView.checkout!, pathsOf(file), stage)
              : undefined}
            onStageAll={checkoutView.checkout && checkoutView.mode === 'current'
              ? (files) => changeStage(projectId, checkoutView.checkout!, files.flatMap(pathsOf), true)
              : undefined}
            onStash={checkoutView.checkout && checkoutView.mode === 'current' ? () => stashChanges(projectId, checkoutView.checkout!) : undefined}
            onOpenWith={checkoutView.checkout ? (path, app) => openFile(projectId, checkoutView.checkout!.id, path, app) : undefined}
            onUndo={checkoutView.checkout && checkoutView.mode === 'current' ? handleUndo : undefined}
            onSaveFile={checkoutView.checkout && checkoutView.mode === 'current'
              ? (path, expected, content) => saveEditedFile(projectId, checkoutView.checkout!, path, expected, content)
              : undefined}
            viewMode={diffViewMode}
            wrapText={diffViewPrefs.wrapText}
            disabled={workflow?.substate === 'running'}
            onActiveFileChange={setSelectedFilePath}
            explainMissing={explainMissing}
          />
        </Suspense>
      ) : (
        <div
          data-testid="workspace-changes-empty"
          className="flex min-h-0 flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground"
        >
          <GitCompare aria-hidden="true" className="size-6 opacity-50" />
          <p className="text-ui font-medium text-foreground">No changes yet</p>
          <p className="max-w-xs text-meta">Workspace diffs will appear here as files change.</p>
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
        onToggleLeftSidebar={toggleLeftSidebar}
        onToggleChat={() => toggleChatVisible(ticketId)}
        onToggleMainPane={() => toggleRightMain(ticketId)}
        onToggleRightSidebar={toggleRightSidebar}
        onDiffViewModeChange={handleDiffViewModeChange}
        onToggleWrapDiffLines={handleToggleWrapDiffLines}
        onToggleCollapseAllDiffs={handleToggleCollapseAllDiffs}
        onOpenAgentCli={onOpenAgentCli}
        onOpenCustomTerminalDialog={onOpenCustomTerminalDialog}
        onOpenAgents={() => setAgentsMonitorTicketId(ticketId)}
        jiraUrl={resolvedJiraUrl}
        onRefreshTicket={onRefreshTicket}
        onRemoveWorktree={onRemoveWorktree}
        onRemoveTicket={onRemoveTicket}
        onClose={onClose}
      />

      {autoLaunchNotice && (
        <div
          role="status"
          className="flex shrink-0 flex-wrap items-center gap-2 border-b border-border bg-muted/60 px-3 py-1.5 text-meta text-foreground"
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

      {/* 4-Zone Workspace Body: Left Sidebar | Chat | Main pane (Plan / Changes / Test / Ticket / Terminal) | Right Sidebar */}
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
              className="flex min-h-0 min-w-0 flex-1 flex-col overflow-hidden bg-surface"
            >
              <Tabs
                label="Ticket workspace"
                idPrefix={tabsId}
                className="shrink-0 bg-background px-4"
                value={mode}
                onChange={(next) => handleOpenTab(next)}
                items={[
                  { id: 'plan', label: 'Plan' },
                  { id: 'changes', label: 'Changes', badge: diffStats.filesChanged > 0 ? diffStats.filesChanged : undefined },
                  { id: 'test', label: 'Verification' },
                  { id: 'ticket', label: 'Ticket' },
                  { id: 'terminal', label: 'Terminal', badge: activeTerminalCount > 0 ? activeTerminalCount : undefined },
                ]}
              />

              {/* Stays mounted, so a half-written request or plan edit survives a look at another tab. */}
              <div
                role="tabpanel"
                id={`${tabsId}-panel-plan`}
                aria-labelledby={`${tabsId}-tab-plan`}
                className={mode === 'plan' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}
              >
                <PlanWorkspace
                  key={ticketId}
                  projectId={projectId}
                  ticketId={ticketId}
                  realtime={realtime}
                  requestingChanges={ticketLayout.requestingChanges === 'plan'}
                  onRequestingChangesChange={handleRequestPlanChanges}
                  onExplainReady={handleExplainReady}
                  onResumeSessionInTerminal={onResumeSessionInTerminal ? handleResumeSession : undefined}
                />
              </div>

              <TabPanel idPrefix={tabsId} tabId="changes" active={mode === 'changes'} className="flex min-h-0 flex-1 flex-col">
                {hasWorkspace && (
                  <ChangesSummary
                    key={ticketId}
                    projectId={projectId}
                    ticketId={ticketId}
                    realtime={realtime}
                    requestingChanges={ticketLayout.requestingChanges === 'changes'}
                    onRequestingChangesChange={handleRequestCodeChanges}
                    onResumeSessionInTerminal={onResumeSessionInTerminal ? handleResumeSession : undefined}
                  />
                )}
                <section aria-label="Workspace changes" className="flex min-h-0 flex-1 flex-col overflow-hidden bg-surface">
                  {resolvedChangesPane}
                </section>
                {undo && shownCheckout && (
                  <UndoDialog projectId={projectId} checkout={shownCheckout} request={undo} onClose={() => setUndo(null)} />
                )}
              </TabPanel>

              <TabPanel idPrefix={tabsId} tabId="test" active={mode === 'test'} className="flex min-h-0 flex-1 flex-col">
                <Suspense fallback={<p className="p-4 text-ui text-muted-foreground">Loading tests…</p>}>
                  <TestScreen
                    key={ticketId}
                    projectId={projectId}
                    ticketId={ticketId}
                    realtime={realtime ?? null}
                    onOpenQaSettings={onOpenQaSettings}
                    onOpenVerificationSettings={onOpenVerificationSettings}
                  />
                </Suspense>
              </TabPanel>

              <TabPanel idPrefix={tabsId} tabId="terminal" active={mode === 'terminal'} className="flex min-h-0 flex-1 flex-col">
                <WorkspaceTerminalPanel
                  key={ticketId}
                  projectId={projectId}
                  ticketId={ticketId}
                  realtime={realtime}
                  canLaunchShell={canLaunchShell}
                  launchingShell={launchingShell}
                  launchError={shellError}
                  onLaunchShell={handleLaunchShell}
                  onOpenAgentCli={handleOpenAgentCli}
                />
              </TabPanel>

              <TabPanel idPrefix={tabsId} tabId="ticket" active={mode === 'ticket'} className="flex min-h-0 flex-1 flex-col">
                {infoPanel}
              </TabPanel>
            </div>
          )}
        </div>

        {/* Zone 4: Collapsible Right Sidebar (Files | Git) */}
        {rightSidebarOpen && (
          <WorkspaceRightSidebar
            checkoutView={checkoutView}
            projectId={projectId}
            projectName={projectName}
            ticketId={ticketId}
            realtime={realtime}
            diffStats={diffStats}
            selectedFilePath={selectedFilePath}
            expandedSections={rightSectionsExpanded}
            width={rightSidebarWidth}
            onWidthChange={setRightSidebarWidth}
            onToggleSection={toggleRightSection}
            onSelectFile={handleSelectFileFromTree}
          />
        )}
      </div>

      {agentsMonitorOpen && (
        <Suspense fallback={null}>
          <TicketAgentsMonitorDialog
            open={true}
            projectId={projectId}
            ticketId={ticketId}
            realtime={realtime}
            canConfigure={hasWorkspace}
            onConfigure={() => {
              setAgentsMonitorTicketId(null)
              setAgentsDialogTicketId(ticketId)
            }}
            onClose={() => setAgentsMonitorTicketId(null)}
          />
        </Suspense>
      )}

      {hasWorkspace && agentsDialogOpen && (
        <Suspense fallback={null}>
          <TicketAgentsDialog
            open={true}
            ticketId={ticketId}
            onClose={() => setAgentsDialogTicketId(null)}
            onSaved={(updated) => {
              patchWorkflowCardModels(projectId, updated)
              refreshWorkflowCards(projectId)
            }}
          />
        </Suspense>
      )}
    </div>
  )
})
