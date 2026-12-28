import { ToolRail } from '../features/workspace/ToolRail'
import { LoadingState } from '../shared/ui/LoadingState'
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
import { Button } from '../shared/ui/Button'
import { AgentIcon } from '../shared/ui/AgentIcon'
import { paneIcon } from '../features/panes/paneIcon'
import { PaneLayout } from '../features/panes/PaneLayout'
import { builtinTab, diffTab, fileTab, findTab, WORKSPACE_TABS, type PaneNode, type PaneTab } from '../features/panes/paneTree'
import { isTerminalActive, type StartTerminalRequest } from '../features/agents/terminalApi'
import {
  focusProjectTab,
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
  changePanes,
  defaultTabFor,
  getTicketLayout,
  getWorkspaceLayoutState,
  LEFT_SIDEBAR_AUTO_COLLAPSE_WIDTH,
  isChatVisible,
  mainModeOf,
  openPaneTab,
  promoteTerminal,
  setDiffViewMode as setLayoutDiffViewMode,
  setRequestingChanges,
  setRightMainMode,
  setRightSidebarWidth,
  syncResponsiveWorkspaceLayout,
  syncTicketStep,
  toggleAllDiffsCollapsed,
  toggleChatVisible,
  toggleRightMain,
  toggleRightSection,
  toggleRightSidebar,
  useDiffViewControls,
  useRightSectionsExpanded,
  useRightSidebarOpen,
  useRightSidebarWidth,
  useTicketWorkspaceLayout,
  useWorkspaceShortcuts,
  visiblePanes,
  WorkspaceNavbar,
  WorkspaceRightSidebar,
  WorkspaceTerminalPanel,
  type DiffViewMode,
  type WorkspaceTab,
} from '../features/workspace'
import { ChangesSummary } from '../features/workflow/ChangesSummary'
import { PlanWorkspace } from '../features/workflow/PlanWorkspace'
import type { Column } from '../features/workflow/workflowApi'
import { editorFileKey, useEditorFiles } from '../features/editor/editorStore'
import { LeadSideChat } from '../features/chat/lead'
import { ReviewCommentsPanel } from './ReviewCommentsPanel'
import { ChangesScreen, FileTab, PullRequestTab, TestScreen } from './ticketScreens'

const TicketAgentsDialog = lazy(() =>
  import('../features/workflow/TicketAgentsDialog').then((m) => ({ default: m.TicketAgentsDialog })),
)
const TicketAgentsMonitorDialog = lazy(() =>
  import('../features/agents/TicketAgentsPanel').then((m) => ({ default: m.TicketAgentsMonitorDialog })),
)
const TicketLogs = lazy(() => import('../features/tickets/TicketLogs').then((m) => ({ default: m.TicketLogs })))

export interface TicketWorkspaceOverlayProps {
  open: boolean
  projectId: string | null
  projectName?: string | null
  ticketId: string | null
  realtime?: Realtime | null
  autoLaunchNotice?: string | null
  onDismissAutoLaunchNotice?: () => void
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
    onOpenLogs: (error?: string) => void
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
 * - Zone 2 and 3: `PaneLayout` with the chat, the tabs about the work (one follows the workflow step) and open files
 * - Zone 4: Collapsible, resizable `WorkspaceRightSidebar` (Git, Files)
 */
export const TicketWorkspaceOverlay = memo(function TicketWorkspaceOverlay({
  open,
  projectId,
  projectName = null,
  ticketId,
  realtime = null,
  autoLaunchNotice = null,
  onDismissAutoLaunchNotice,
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
  const dialogRef = useRef<HTMLDivElement>(null)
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

  const rightSidebarOpen = useRightSidebarOpen()
  const rightSidebarWidth = useRightSidebarWidth()
  const rightSectionsExpanded = useRightSectionsExpanded()
  const { diffViewMode, allDiffsCollapsed: layoutAllDiffsCollapsed } = useDiffViewControls()
  const diffViewPrefs = useDiffViewPrefs()
  const ticketLayout = useTicketWorkspaceLayout(ticketId)
  const mainMode = mainModeOf(ticketLayout)
  const panes = useMemo(() => visiblePanes(ticketLayout), [ticketLayout])

  const [selectedFileState, setSelectedFileState] = useState<{ ticketId: string | null; path: string | null }>({
    ticketId: null,
    path: null,
  })
  const [launchingShellTicketId, setLaunchingShellTicketId] = useState<string | null>(null)
  const [shellErrorState, setShellErrorState] = useState<{ ticketId: string | null; message: string | null }>({
    ticketId: null,
    message: null,
  })
  const shellInFlightTicketsRef = useRef<Set<string>>(new Set())
  const [chatLogError, setChatLogError] = useState<{ ticketId: string; message: string } | null>(null)
  const [leadChatOpen, setLeadChatOpen] = useState(false)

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

    if (mainModeOf(getTicketLayout(getWorkspaceLayoutState(), ticketId)) === defaultTabFor(step)) {
      setRightMainMode(ticketId, 'plan')
    }
  }, [ticketId, step])

  // Preload diffStore for the RightSidebar FileTree while another tab is open.
  useEffect(() => {
    if (!activeDiffTicketId || mainMode === 'changes') {
      return
    }

    if (workspaceChanges.changes === null && !workspaceChanges.loading) {
      void loadTicketChanges(activeDiffTicketId)
    }
  }, [activeDiffTicketId, mainMode, workspaceChanges.changes, workspaceChanges.loading])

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

  const handleOpenTerminalTab = useCallback(() => {
    if (ticketId) {
      promoteTerminal(ticketId)
    }
  }, [ticketId])

  const handleOpenPreviousTranscript = useCallback(() => {
    if (ticketId) {
      openPaneTab(ticketId, builtinTab('chat'))
    }
  }, [ticketId])

  const handleCloseLeadChat = useCallback(() => {
    setLeadChatOpen(false)
    const trigger = dialogRef.current?.querySelector<HTMLButtonElement>('button[aria-label="Show or hide Chat"]')
    trigger?.focus()
  }, [])

  const handleOpenLogs = useCallback((error?: string) => {
    if (ticketId && error) {
      setChatLogError({ ticketId, message: error })
    }

    handleOpenTab('logs')
  }, [ticketId, handleOpenTab])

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

  const handleOpenLogTerminal = useCallback(async (request: StartTerminalRequest) => {
    if (ticketId) {
      await onResumeSessionInTerminal?.(ticketId, request)
    }
  }, [ticketId, onResumeSessionInTerminal])

  const handleFocusLogTerminal = useCallback((terminalId: string) => {
    focusProjectTab(projectId, terminalId, true)
    handleOpenTerminalTab()
  }, [projectId, handleOpenTerminalTab])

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

  const handlePanesChange = useCallback(
    (change: (panes: PaneNode) => PaneNode) => {
      if (!ticketId) {
        return
      }

      const before = mainModeOf(getTicketLayout(getWorkspaceLayoutState(), ticketId))
      changePanes(ticketId, change)

      // A tab the user picks stays until the next step.
      if (step && mainModeOf(getTicketLayout(getWorkspaceLayoutState(), ticketId)) !== before) {
        pickedTabStepRef.current.set(ticketId, step)
      }
    },
    [ticketId, step],
  )

  const openFiles = useEditorFiles()
  const isDirty = useCallback(
    (tab: PaneTab) => (tab.kind === 'file' || tab.kind === 'diff') && Boolean(projectId && openFiles[editorFileKey(projectId, tab.checkoutId, tab.path)]?.dirty),
    [openFiles, projectId],
  )

  const checkoutId = shownCheckout?.id ?? null
  const handleOpenFile = useCallback(
    (path: string, id: string) => {
      if (ticketId) {
        openPaneTab(ticketId, fileTab(id, path))
      }
    },
    [ticketId],
  )

  const checkoutMode = checkoutView.mode
  const handleReviewFile = useCallback(
    (path: string) => {
      if (ticketId && checkoutId) {
        openPaneTab(ticketId, diffTab(checkoutId, path, checkoutMode === 'base' ? 'base' : 'head'))
      }
    },
    [ticketId, checkoutId, checkoutMode],
  )

  /** The ticket whose pull request tab starts with the form for a new one. */
  const [creatingPullRequest, setCreatingPullRequest] = useState<string | null>(null)
  const handleOpenPullRequest = useCallback(
    (create: boolean) => {
      if (ticketId) {
        setCreatingPullRequest(create ? ticketId : null)
        openPaneTab(ticketId, builtinTab('pullRequest'))
      }
    },
    [ticketId],
  )

  if (!isOpen || !projectId || !ticketId) {
    return null
  }

  const resolvedChatPane = renderChatPane
    ? renderChatPane({
        diffStats,
        changedFiles: hasWorkspace ? workspaceChanges.files : [],
        onOpenFile: handleSelectFileFromTree,
        onFocusChanges: handleFocusChanges,
        onFocusTerminal: handleOpenAgentCli,
        onPromoteTerminal: handleOpenTerminalTab,
        onOpenTab: handleOpenTab,
        onOpenLogs: handleOpenLogs,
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
            onReviewFile={shownCheckout ? handleReviewFile : undefined}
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

  const hasPullRequestTab = Boolean(shownCheckout?.ticketId && shownCheckout.branch && !shownCheckout.missing)
  const closedTabs = [...WORKSPACE_TABS, ...(hasPullRequestTab ? (['pullRequest'] as const) : [])]
    .filter((kind) => !findTab(ticketLayout.panes, kind))
    .map((kind) => builtinTab(kind))

  const badge = (tab: PaneTab) => {
    const count = tab.kind === 'changes' ? diffStats.filesChanged : tab.kind === 'terminal' ? activeTerminalCount : 0
    return count > 0 ? count : undefined
  }

  const tabIcon = (tab: PaneTab) =>
    tab.kind === 'chat' && workflow?.codeProvider ? <AgentIcon provider={workflow.codeProvider} className="size-3.5 shrink-0" /> : paneIcon(tab)

  const renderTab = (tab: PaneTab): ReactNode => {
    switch (tab.kind) {
      case 'chat':
        return resolvedChatPane
      case 'plan':
        return (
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
        )
      case 'changes':
        return (
          <>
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
            <section aria-label="Workspace changes" className="flex min-h-0 flex-1 flex-col overflow-hidden bg-background">
              {resolvedChangesPane}
            </section>
            {shownCheckout?.ticketId && <ReviewCommentsPanel ticketId={shownCheckout.ticketId} onJumpToLine={(comment) => handleReviewFile(comment.path)} />}
            {undo && shownCheckout && (
              <UndoDialog projectId={projectId} checkout={shownCheckout} request={undo} onClose={() => setUndo(null)} />
            )}
          </>
        )
      case 'test':
        return (
          <Suspense fallback={<LoadingState label="Loading tests…" />}>
            <TestScreen
              key={ticketId}
              projectId={projectId}
              ticketId={ticketId}
              realtime={realtime ?? null}
              onOpenQaSettings={onOpenQaSettings}
              onOpenVerificationSettings={onOpenVerificationSettings}
            />
          </Suspense>
        )
      case 'terminal':
        return (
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
        )
      case 'logs':
        return (
          <Suspense fallback={<LoadingState label="Loading logs…" />}>
            <TicketLogs
              key={ticketId}
              ticketId={ticketId}
              ticketKey={storeTicket?.issueKey}
              projectId={projectId}
              realtime={realtime}
              chatError={chatLogError?.ticketId === ticketId ? chatLogError.message : undefined}
              terminalErrors={[...new Set([autoLaunchNotice, shellError, ...ticketTerminals.map((terminal) => terminal.errorDetail)]
                .filter((error): error is string => Boolean(error)))]}
              onOpenInTerminal={onResumeSessionInTerminal ? handleOpenLogTerminal : undefined}
              onFocusTerminal={handleFocusLogTerminal}
            />
          </Suspense>
        )
      case 'ticket':
        return infoPanel
      case 'pullRequest':
        return (
          <PullRequestTab
            projectId={projectId}
            checkout={shownCheckout}
            startCreating={creatingPullRequest === ticketId}
            onOpenFile={handleReviewFile}
          />
        )
      case 'file':
      case 'diff':
        return <FileTab key={tab.id} tab={tab} projectId={projectId} />
    }
  }

  return (
    <div
      ref={dialogRef}
      role="dialog"
      aria-labelledby={titleId}
      tabIndex={-1}
      data-testid="ticket-workspace-overlay"
      onKeyDown={handleOverlayKeyDown}
      className="absolute inset-0 z-40 flex flex-col overflow-hidden bg-background focus:outline-none"
    >
      {/* Zone 0: ticket bar */}
      <WorkspaceNavbar
        projectId={projectId}
        ticketId={ticketId}
        titleId={titleId}
        backButtonRef={backButtonRef}
        rightSidebarOpen={rightSidebarOpen}
        isChatVisible={isChatVisible(ticketLayout)}
        rightMainMode={mainMode}
        diffViewMode={diffViewMode}
        wrapDiffLines={diffViewPrefs.wrapText}
        allDiffsCollapsed={allDiffsCollapsed}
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
          <Button variant="secondary" onClick={() => handleOpenTab('logs')}>
            View logs
          </Button>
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

      {/* Workspace body: panes | right sidebar */}
      <div className="flex min-h-0 flex-1 overflow-hidden">
        {/* The panes: chat, the work, open files. The user splits and moves them. */}
        <PaneLayout
          root={panes}
          onChange={handlePanesChange}
          renderTab={renderTab}
          // A half-written request, plan edit or file survives a look at another tab.
          keepMounted={(tab) => tab.kind === 'chat' || tab.kind === 'plan'}
          badge={badge}
          icon={tabIcon}
          isDirty={isDirty}
          closedTabs={closedTabs}
        />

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
            onOpenFile={handleOpenFile}
            onOpenPullRequest={handleOpenPullRequest}
          />
        )}
        {leadChatOpen && (
          <div className="flex min-h-0 w-[360px] min-w-[280px] max-w-[42vw] shrink-0 flex-col overflow-hidden">
            <LeadSideChat
              projectId={projectId}
              ticketId={ticketId}
              ticketKey={storeTicket?.issueKey ?? ticketId}
              realtime={realtime}
              onOpenTranscript={handleOpenPreviousTranscript}
              onClose={handleCloseLeadChat}
            />
          </div>
        )}
        <ToolRail
          current={mainMode}
          files={rightSidebarOpen}
          chat={leadChatOpen}
          changes={diffStats.filesChanged}
          terminals={activeTerminalCount}
          onTab={(tab) => {
            if (mainMode === tab && isChatVisible(ticketLayout)) {
              setRightMainMode(ticketId, null)
            } else {
              handleOpenTab(tab)
            }
          }}
          onFiles={toggleRightSidebar}
          onTeam={() => setAgentsMonitorTicketId(ticketId)}
          onChat={() => setLeadChatOpen((open) => !open)}
        />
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
