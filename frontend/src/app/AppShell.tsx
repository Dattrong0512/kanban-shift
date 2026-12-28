import { LoadingState } from '../shared/ui/LoadingState'
import { lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Activity,
  ArrowUpCircle,
  Blocks,
  BookOpen,
  Bot,
  Bug,
  CheckCircle2,
  FolderGit2,
  GitCompare,
  Globe,
  HardDrive,
  Monitor,
  Moon,
  PanelRightClose,
  PanelRightOpen,
  Plug,
  ShieldCheck,
  SlidersHorizontal,
  Sun,
  Terminal,
  Ticket,
  Workflow as WorkflowIcon,
} from 'lucide-react'
import { CommandPalette, type Command } from '../shared/ui/CommandPalette'
import { LOGS_TAB_ID } from '../features/agents/dockPersistence'
import type { BusyConflict } from '../features/agents/TerminalConflictDialog'
import { extractConflictTerminalId } from '../features/agents/terminalConflict'
import {
  findProjectTicketTerminal,
  focusProjectTab,
  handBackProjectTerminal,
  openNewProjectTerminal,
  restartProjectTerminal,
  stopProjectTerminal,
  useSyncProjectTerminals,
  useTicketTerminal,
} from '../features/agents/useProjectTerminals'
import { getWorkspaceLayoutState, promoteTerminal, setLeftSidebarOpen, setRightMainMode, toggleLeftSidebar, useLeftSidebarOpen, type WorkspaceTab } from '../features/workspace/workspaceLayoutStore'
import type { TicketDiffStats, WorkspaceFileChangeDto } from '../features/git/gitApi'
import { refreshTicket, removeTicket } from '../features/jira/jiraApi'
import { announcement } from '../features/board/announce'
import { useSyncAgentSummaries } from '../features/board/useAgentSummaries'
import { getWorkflowCardSnapshot, refreshWorkflowCards, useSyncWorkflowCards, useWorkflowCard, useWorkflowCardsMap } from '../features/board/useWorkflowCards'
import { useSyncGitStatus } from '../features/git/useGitStatus'
import { useJiraConnection } from '../features/jira/useJiraConnection'
import { isInteractiveInputTarget } from '../features/workspace/workspaceActions'
import type { ResumeConversationRequest } from '../features/memory/ConversationsTab'
import { NeedsYouNotifier, useOpenFromNote, type TicketPlace } from '../features/feed/notifications'
import { SetupNotice } from '../features/onboarding/SetupNotice'
import type { SettingsSection } from '../features/settings/SettingsView'
import {
  getTicketsSnapshot,
  refreshTickets,
  useImportedTicketKeys,
  useSyncTickets,
  useTicket,
  useTicketsList,
} from '../features/tickets/useTickets'
import { api, ApiError, apiErrorMessage } from '../lib/api'
import type { ConnectionStatus, Realtime, SystemStatus } from '../lib/realtime'
import { isTerminalActive, type StartTerminalRequest, type TerminalDescriptor } from '../features/agents/terminalApi'
import { applyTheme, loadTheme, subscribeSystemTheme, type Theme } from '../lib/theme'
import type { Project } from '../lib/types'
import { desktop } from '../lib/desktop'
import { canConfirmSkip, dragTicket, getWorkflow, stepsBetween, type Column, type StartTicketBody, type Workflow } from '../features/workflow/workflowApi'
import type { MainTab } from './BoardWorkspace'
import { ChatLanding } from './ChatLanding'
import { IconRail, type View } from './IconRail'
import { ALL_DESTINATIONS, navItemFor, resolveDeepLink, resolveInitialView } from './shellNavigation'
import { PANEL, TicketPanelContainer } from './TicketPanelContainer'
import { BoardScreen, DockScreen, preloadTicketScreens, SkipStepsScreen, StartTicketScreen, TerminalConflictScreen, TicketChatScreen, TicketWorkspaceScreen } from './ticketScreens'
import { Sidebar } from './Sidebar'
import { StatusBar } from './StatusBar'
import { TopBar } from './TopBar'

export { PANEL }
export type { View }

export const RIGHT_PANEL_OPEN_KEY = 'kanbanshift.rightPanelOpen'

const LazyTerminalLaunchDialog = lazy(() => import('../features/agents/TerminalLaunchDialog').then((m) => ({ default: m.TerminalLaunchDialog })))

const DialogLoadingFallback = (
  <div className="fixed inset-0 z-50 grid place-items-center bg-scrim">
    <div className="min-w-44 rounded-card bg-card shadow-card-drag"><LoadingState label="Loading dialog…" /></div>
  </div>
)

const LazyAgentsView = lazy(() => import('../features/feed/AgentsView').then((m) => ({ default: m.AgentsView })))
const LazyJiraView = lazy(() => import('../features/jira/JiraView').then((m) => ({ default: m.JiraView })))
const LazyMemoryView = lazy(() => import('../features/memory/MemoryView').then((m) => ({ default: m.MemoryView })))
const LazyUsageView = lazy(() => import('../features/usage/UsageView').then((m) => ({ default: m.UsageView })))
const LazySettingsView = lazy(() => import('../features/settings/SettingsView').then((m) => ({ default: m.SettingsView })))

function loadPanelOpen(): boolean {
  try {
    return localStorage.getItem(RIGHT_PANEL_OPEN_KEY) === '1'
  } catch {
    return false
  }
}

function savePanelOpen(open: boolean): void {
  try {
    localStorage.setItem(RIGHT_PANEL_OPEN_KEY, open ? '1' : '0')
  } catch {
    // Storage unavailable (private browsing or restricted context).
  }
}

const ViewLoadingFallback = (
  <LoadingState />
)

/** Isolated live-region leaf so workflow announcements never re-render AppShell or Board. */
const BoardLiveAnnouncer = memo(function BoardLiveAnnouncer({ projectId }: { projectId: string | null }) {
  const workflows = useWorkflowCardsMap(projectId)
  const tickets = useTicketsList(projectId)
  const [announced, setAnnounced] = useState('')
  const previousCards = useRef(workflows)

  useEffect(() => {
    const text = announcement(previousCards.current, workflows, tickets)
    previousCards.current = workflows

    if (text) {
      setAnnounced(text)
    }
  }, [workflows, tickets])

  return (
    <p role="status" aria-label="Ticket updates" className="sr-only">
      {announced}
    </p>
  )
})

interface ShellCommandPaletteProps {
  open: boolean
  projectId: string | null
  theme: Theme
  isBoardView: boolean
  panelOpen: boolean
  selectedTicketId: string | null
  onClose: () => void
  onSelectView: (view: View) => void
  onOpenSettingsSection: (section: SettingsSection, focusProjects?: boolean) => void
  onThemeChange: (theme: Theme) => void
  onTogglePanel: () => void
  onShowChanges: () => void
  onSelectTicket: (ticketId: string) => void
  onOpenTicketTerminal: (ticketId: string) => void
}

/** Subscribes to the ticket list only while the Command Palette is open. */
const ShellCommandPalette = memo(function ShellCommandPalette({
  open,
  projectId,
  theme,
  isBoardView,
  panelOpen,
  selectedTicketId,
  onClose,
  onSelectView,
  onOpenSettingsSection,
  onThemeChange,
  onTogglePanel,
  onShowChanges,
  onSelectTicket,
  onOpenTicketTerminal,
}: ShellCommandPaletteProps) {
  const tickets = useTicketsList(open ? projectId : null)

  const commands = useMemo<Command[]>(() => {
    if (!open) {
      return []
    }

    const list: Command[] = ALL_DESTINATIONS.map((n) => ({
      id: `nav-${n.id}`,
      label: `Go to ${n.label}`,
      icon: n.icon,
      run: () => onSelectView(n.id),
    }))

    list.push(
      { id: 'settings-general', label: 'Settings: General', hint: 'Settings', icon: SlidersHorizontal, run: () => onOpenSettingsSection('general') },
      { id: 'settings-projects', label: 'Manage projects', hint: 'Settings · General', icon: FolderGit2, run: () => onOpenSettingsSection('general', true) },
      { id: 'settings-providers', label: 'Settings: Providers', hint: 'Settings', icon: Bot, run: () => onOpenSettingsSection('providers') },
      { id: 'settings-extensions', label: 'Settings: Local extensions', hint: 'Settings', icon: Plug, run: () => onOpenSettingsSection('extensions') },
      { id: 'settings-jira', label: 'Settings: Jira', hint: 'Settings', icon: Plug, run: () => onOpenSettingsSection('jira') },
      { id: 'settings-global', label: 'Settings: Global defaults', hint: 'Settings', icon: Globe, run: () => onOpenSettingsSection('global') },
      { id: 'settings-verification', label: 'Settings: Verification', hint: 'Settings · Project', icon: CheckCircle2, run: () => onOpenSettingsSection('verification') },
      { id: 'settings-browser-qa', label: 'Settings: Browser QA', hint: 'Settings · Project', icon: Bug, run: () => onOpenSettingsSection('browserQa') },
      { id: 'settings-permissions', label: 'Settings: Permissions', hint: 'Settings · Project', icon: ShieldCheck, run: () => onOpenSettingsSection('permissions') },
      { id: 'settings-memory', label: 'Settings: Memory', hint: 'Settings · Project', icon: BookOpen, run: () => onOpenSettingsSection('memory') },
      { id: 'settings-automation', label: 'Settings: Automation', hint: 'Settings · Project', icon: Blocks, run: () => onOpenSettingsSection('automation') },
      { id: 'settings-storage', label: 'Settings: Storage', hint: 'Settings', icon: HardDrive, run: () => onOpenSettingsSection('storage') },
      { id: 'settings-updates', label: 'Settings: Updates', hint: 'Settings', icon: ArrowUpCircle, run: () => onOpenSettingsSection('updates') },
      { id: 'settings-diagnostics', label: 'Settings: Diagnostics', hint: 'Settings', icon: Activity, run: () => onOpenSettingsSection('diagnostics') },
    )

    if (theme !== 'light') {
      list.push({ id: 'theme-light', label: 'Switch to light theme', icon: Sun, run: () => onThemeChange('light') })
    }

    if (theme !== 'dark') {
      list.push({ id: 'theme-dark', label: 'Switch to dark theme', icon: Moon, run: () => onThemeChange('dark') })
    }

    if (theme !== 'system') {
      list.push({ id: 'theme-system', label: 'Use system theme', icon: Monitor, run: () => onThemeChange('system') })
    }

    if (isBoardView) {
      list.push({
        id: 'panel',
        label: panelOpen ? 'Hide side panel' : 'Show side panel',
        icon: panelOpen ? PanelRightClose : PanelRightOpen,
        run: onTogglePanel,
      })
    }

    list.push({
      id: 'changes',
      label: 'Show changes',
      icon: GitCompare,
      run: onShowChanges,
    })

    if (selectedTicketId) {
      list.push({ id: 'overview', label: 'Open overview of selected ticket', icon: WorkflowIcon, run: () => onSelectTicket(selectedTicketId) })
      list.push({ id: 'terminal', label: 'Open terminal for selected ticket', icon: Terminal, run: () => onOpenTicketTerminal(selectedTicketId) })
    }

    for (const t of tickets) {
      list.push({
        id: `ticket-${t.id}`,
        label: `${t.issueKey} ${t.title}`,
        hint: 'Ticket',
        icon: Ticket,
        run: () => {
          onSelectView('board')
          onSelectTicket(t.id)
        },
      })
    }

    return list
  }, [
    open,
    theme,
    isBoardView,
    panelOpen,
    selectedTicketId,
    tickets,
    onSelectView,
    onOpenSettingsSection,
    onThemeChange,
    onTogglePanel,
    onShowChanges,
    onSelectTicket,
    onOpenTicketTerminal,
  ])

  return <CommandPalette open={open} commands={commands} onClose={onClose} />
})

const JiraWorkspace = memo(function JiraWorkspace({
  project,
  realtime,
  focusBoardSourceToken,
  onOpenTicket,
  onOpenJiraSettings,
}: {
  project: Project | null
  realtime: Realtime | null
  focusBoardSourceToken: number
  onOpenTicket: (ticketId: string) => void
  onOpenJiraSettings: () => void
}) {
  const importedKeys = useImportedTicketKeys(project?.id ?? null)

  return (
    <Suspense fallback={ViewLoadingFallback}>
      <LazyJiraView
        project={project}
        realtime={realtime}
        importedKeys={importedKeys}
        onOpenTicket={onOpenTicket}
        focusBoardSourceToken={focusBoardSourceToken}
        onOpenJiraSettings={onOpenJiraSettings}
      />
    </Suspense>
  )
})

const StartModalHost = memo(function StartModalHost({
  projectId,
  request,
  jiraConnected,
  onClose,
  onTicketRefreshed,
  onStarted,
}: {
  projectId: string
  request: { ticketId: string; targetColumn?: Column; defaultOpenTerminal: boolean; reason?: string }
  jiraConnected: boolean
  onClose: () => void
  onTicketRefreshed: () => void
  onStarted: (ticketId: string, workflow: Workflow, body: StartTicketBody) => void
}) {
  const ticket = useTicket(projectId, request.ticketId)

  if (!ticket) {
    return null
  }

  return (
    <Suspense fallback={DialogLoadingFallback}>
      <StartTicketScreen
        open
        projectId={projectId}
        ticketId={ticket.id}
        ticketKey={ticket.issueKey}
        ticketTitle={ticket.title}
        jiraConnected={jiraConnected}
        targetColumn={request.targetColumn}
        defaultOpenTerminal={request.defaultOpenTerminal}
        reason={request.reason}
        onClose={onClose}
        onTicketRefreshed={onTicketRefreshed}
        onStarted={(wf, body) => onStarted(ticket.id, wf, body)}
      />
    </Suspense>
  )
})

const LaunchTerminalDialogHost = memo(function LaunchTerminalDialogHost({
  projectId,
  ticketId,
  previous,
  onCancel,
  onLaunch,
}: {
  projectId: string | null
  ticketId: string
  onCancel: () => void
  previous?: TerminalDescriptor
  onLaunch: (ticketId: string, request: StartTerminalRequest) => Promise<void>
}) {
  const ticket = useTicket(projectId, ticketId)
  const workflow = useWorkflowCard(projectId, ticketId)

  if (!ticket) {
    return null
  }

  return (
    <Suspense fallback={DialogLoadingFallback}>
      <LazyTerminalLaunchDialog
        open
        ticketKey={ticket.issueKey}
        previous={previous}
        defaultProvider={workflow?.codeProvider ?? null}
        onCancel={onCancel}
        onLaunch={(req) => onLaunch(ticket.id, req)}
      />
    </Suspense>
  )
})

const WorkspaceChatHost = memo(function WorkspaceChatHost({
  projectId,
  projectName,
  ticketId,
  realtime,
  diffStats,
  changedFiles,
  onOpenFile,
  onFocusChanges,
  onFocusTerminal,
  onPromoteTerminal,
  onOpenTab,
  onOpenLogs,
  onRequestStart,
  onStepStarted,
  onResumeSessionInTerminal,
}: {
  projectId: string
  projectName: string | null
  ticketId: string
  realtime: Realtime | null
  diffStats: TicketDiffStats
  changedFiles: readonly WorkspaceFileChangeDto[]
  onOpenFile: (path: string) => void
  onFocusChanges: () => void
  onFocusTerminal: () => void
  onPromoteTerminal: () => void
  onOpenTab: (tab: WorkspaceTab, requestChanges?: boolean) => void
  onOpenLogs: (error?: string) => void
  onRequestStart: (ticketId: string) => void
  onStepStarted: (ticketId: string, column: Column) => void
  onResumeSessionInTerminal: (ticketId: string, request: StartTerminalRequest) => Promise<boolean | void>
}) {
  const activeTerminal = useTicketTerminal(projectId, ticketId)

  return (
    <Suspense
      fallback={
        <div className="flex min-h-0 flex-1 items-center justify-center bg-background text-ui text-muted-foreground">
          Loading chat…
        </div>
      }
    >
      <TicketChatScreen
        key={ticketId}
        projectId={projectId}
        projectName={projectName}
        ticketId={ticketId}
        realtime={realtime}
        diffStats={diffStats}
        changedFiles={changedFiles}
        onOpenFile={onOpenFile}
        activeTerminal={activeTerminal}
        onFocusChanges={onFocusChanges}
        onFocusTerminal={onFocusTerminal}
        onPromoteTerminal={onPromoteTerminal}
        onOpenTab={onOpenTab}
        onOpenLogs={onOpenLogs}
        onRequestStart={onRequestStart}
        onStepStarted={onStepStarted}
        onResumeSessionInTerminal={onResumeSessionInTerminal}
      />
    </Suspense>
  )
})

interface Props {
  connection: ConnectionStatus
  system?: SystemStatus | null
  initialView?: View
  projects?: Project[]
  currentProject?: Project | null
  onSelectProject?: (id: string) => void
  onAddProject?: () => void
  onRemoveProject?: (id: string) => Promise<void>
  onLogout?: () => void
  realtime?: Realtime | null
}

export function AppShell({
  connection,
  system = null,
  initialView,
  projects = [],
  currentProject = null,
  onSelectProject,
  onAddProject,
  onRemoveProject,
  onLogout,
  realtime = null,
}: Props) {
  const initialDeepLink = useMemo(
    () => (typeof window !== 'undefined' ? resolveDeepLink(window.location) : null),
    [],
  )
  const initialTicketTarget = !initialView && initialDeepLink?.view === 'board' ? initialDeepLink.ticketId : null
  const [view, setView] = useState<View>(() => resolveInitialView(initialView))
  const [settingsSection, setSettingsSection] = useState<SettingsSection>(
    () => initialDeepLink?.settingsSection ?? 'general',
  )
  const [focusProjectsToken, setFocusProjectsToken] = useState(0)
  const [focusBoardSourceToken, setFocusBoardSourceToken] = useState(0)
  const [panelOpen, setPanelOpen] = useState<boolean>(loadPanelOpen)
  const [dockExpandRequest, setDockExpandRequest] = useState(0)
  const [theme, setTheme] = useState<Theme>(loadTheme)
  const [mainTab, setMainTab] = useState<MainTab>('board')
  const [startModalRequest, setStartModalRequest] = useState<{
    ticketId: string
    targetColumn?: Column
    defaultOpenTerminal: boolean
    reason?: string
  } | null>(null)
  const [workflowRefreshKey, setWorkflowRefreshKey] = useState(0)
  const [agentsOpenRequest, setAgentsOpenRequest] = useState(0)
  const [launchDialog, setLaunchDialog] = useState<{ ticketId: string; previous?: TerminalDescriptor } | null>(null)
  const [boardError, setBoardError] = useState<string | null>(null)
  const [skipRequest, setSkipRequest] = useState<{ ticketId: string; from: Column; target: Column } | null>(null)
  const [skipping, setSkipping] = useState(false)
  const [selection, setSelection] = useState<{ projectId: string; ticketId: string } | null>(() =>
    initialTicketTarget && currentProject ? { projectId: currentProject.id, ticketId: initialTicketTarget } : null,
  )
  const [workspaceOverlay, setWorkspaceOverlay] = useState<{ projectId: string; ticketId: string } | null>(() =>
    initialTicketTarget && currentProject ? { projectId: currentProject.id, ticketId: initialTicketTarget } : null,
  )
  const [pendingDeepLinkTicketId, setPendingDeepLinkTicketId] = useState<string | null>(() =>
    initialTicketTarget && !currentProject ? initialTicketTarget : null,
  )
  const [autoLaunchNotice, setAutoLaunchNotice] = useState<{ projectId: string; ticketId: string; message: string } | null>(null)
  const [paletteOpen, setPaletteOpen] = useState(false)
  const autoLaunchInFlightRef = useRef<Set<string>>(new Set())
  const workspaceOpenerRef = useRef<HTMLElement | null>(null)
  const wasWorkspaceOpenRef = useRef(false)
  const lastWorkspaceTicketIdRef = useRef<string | null>(null)

  const projectId = currentProject?.id ?? null

  if (pendingDeepLinkTicketId !== null && projectId !== null) {
    setPendingDeepLinkTicketId(null)
    setSelection((prev) => prev ?? { projectId, ticketId: pendingDeepLinkTicketId })
    setWorkspaceOverlay((prev) => prev ?? { projectId, ticketId: pendingDeepLinkTicketId })
  }

  // Sync project-scoped external stores without subscribing AppShell itself to live data changes.
  useSyncGitStatus(projectId, realtime)
  useSyncTickets(projectId, realtime)
  useSyncWorkflowCards(projectId, realtime, workflowRefreshKey)
  useSyncAgentSummaries(projectId, realtime)
  useSyncProjectTerminals(projectId, realtime)

  const jira = useJiraConnection(realtime)
  const jiraConnected = jira.connection?.status === 'connected' && Boolean(jira.connection.cloudId)
  const jiraLoaded = jira.connection !== null || jira.error !== null
  const jiraDisconnected = jiraLoaded && !jiraConnected
  const isBoardView = view === 'board'
  const selectedTicketId = selection && selection.projectId === projectId ? selection.ticketId : null
  const workspaceTicketId =
    isBoardView && workspaceOverlay && workspaceOverlay.projectId === projectId ? workspaceOverlay.ticketId : null
  const workspaceOpen = workspaceTicketId !== null
  const currentAutoLaunchNotice =
    autoLaunchNotice && autoLaunchNotice.projectId === projectId && autoLaunchNotice.ticketId === workspaceTicketId
      ? autoLaunchNotice.message
      : null

  const openWorkspaceOverlayForTicket = useCallback((nextProjectId: string, nextTicketId: string) => {
    if (!wasWorkspaceOpenRef.current) {
      const active = document.activeElement
      workspaceOpenerRef.current = active instanceof HTMLElement && active !== document.body ? active : null
    }

    lastWorkspaceTicketIdRef.current = nextTicketId
    setWorkspaceOverlay({ projectId: nextProjectId, ticketId: nextTicketId })
  }, [])

  useEffect(() => preloadTicketScreens(), [])

  useEffect(() => {
    if (workspaceOpen) {
      wasWorkspaceOpenRef.current = true

      if (workspaceTicketId) {
        lastWorkspaceTicketIdRef.current = workspaceTicketId
      }

      return
    }

    if (!wasWorkspaceOpenRef.current) {
      return
    }

    wasWorkspaceOpenRef.current = false
    const opener = workspaceOpenerRef.current
    workspaceOpenerRef.current = null
    const closedTicketId = lastWorkspaceTicketIdRef.current
    lastWorkspaceTicketIdRef.current = null

    if (opener && opener.isConnected) {
      opener.focus()
    } else if (closedTicketId) {
      const selector =
        typeof CSS !== 'undefined' && typeof CSS.escape === 'function'
          ? `[data-card="${CSS.escape(closedTicketId)}"]`
          : `[data-card="${closedTicketId.replace(/"/g, '')}"]`
      document.querySelector<HTMLElement>(selector)?.focus()
    }
  }, [workspaceOpen, workspaceTicketId])

  const toggleRightPanel = useCallback(() => {
    setPanelOpen((prev) => {
      const next = !prev
      savePanelOpen(next)
      return next
    })
  }, [])

  const expandDock = useCallback(() => {
    setDockExpandRequest((n) => n + 1)
  }, [])

  const handleSelectView = useCallback((nextView: View) => {
    setView(nextView)

    if (nextView !== 'board') {
      setWorkspaceOverlay(null)
    }
  }, [])

  const openSettingsSection = useCallback((section: SettingsSection, focusProjects = false) => {
    setView('settings')
    setWorkspaceOverlay(null)
    setSettingsSection(section)

    if (focusProjects) {
      setFocusProjectsToken((n) => n + 1)
    }
  }, [])

  const goHome = useCallback(() => {
    setView('chat')
    setWorkspaceOverlay(null)
  }, [])

  const openManageProjects = useCallback(() => {
    openSettingsSection('general', true)
  }, [openSettingsSection])

  const onSelectProjectRef = useRef(onSelectProject)
  const onAddProjectRef = useRef(onAddProject)

  useEffect(() => {
    onSelectProjectRef.current = onSelectProject
  }, [onSelectProject])

  useEffect(() => {
    onAddProjectRef.current = onAddProject
  }, [onAddProject])

  const handleSelectProjectForChat = useCallback((nextProject: Project) => {
    onSelectProjectRef.current?.(nextProject.id)
  }, [])

  const handleAddProjectForChat = useCallback(() => {
    if (onAddProjectRef.current) {
      onAddProjectRef.current()
    } else {
      openManageProjects()
    }
  }, [openManageProjects])

  const openProvidersSettings = useCallback(() => {
    openSettingsSection('providers')
  }, [openSettingsSection])

  const openJiraSettings = useCallback(() => {
    openSettingsSection('jira')
  }, [openSettingsSection])

  const openQaSettings = useCallback(() => {
    openSettingsSection('browserQa')
  }, [openSettingsSection])

  const openVerificationSettings = useCallback(() => {
    openSettingsSection('verification')
  }, [openSettingsSection])

  const openPermissionsSettings = useCallback(() => {
    openSettingsSection('permissions')
  }, [openSettingsSection])

  const openJiraBoardSource = useCallback(() => {
    setView('jira')
    setFocusBoardSourceToken((n) => n + 1)
  }, [])

  const showChanges = useCallback(() => {
    setView('board')
    setWorkspaceOverlay(null)
    setMainTab('changes')
  }, [])

  const openPalette = useCallback(() => {
    setPaletteOpen(true)
  }, [])

  const closePalette = useCallback(() => {
    setPaletteOpen(false)
  }, [])

  const dismissBoardError = useCallback(() => {
    setBoardError(null)
  }, [])

  const closeWorkspaceOverlay = useCallback(() => {
    setWorkspaceOverlay(null)
  }, [])

  const dismissAutoLaunchNotice = useCallback(() => {
    setAutoLaunchNotice(null)
  }, [])

  const clearSelection = useCallback(() => {
    setSelection(null)
    setWorkspaceOverlay(null)
  }, [])

  const refreshCurrentTickets = useCallback(() => {
    refreshTickets(projectId)
  }, [projectId])

  const isBacklogTicket = useCallback(
    (ticketId: string): boolean => {
      const column =
        getWorkflowCardSnapshot(projectId, ticketId)?.column ??
        getTicketsSnapshot(projectId).byId.get(ticketId)?.column ??
        'backlog'
      return column === 'backlog'
    },
    [projectId],
  )

  const isConfiguredTicket = useCallback(
    (ticketId: string): boolean => {
      const card = getWorkflowCardSnapshot(projectId, ticketId)
      return Boolean(card?.codeProvider && card?.branch)
    },
    [projectId],
  )

  const openSetupModal = useCallback(
    (ticketId: string, opts?: { targetColumn?: Column; defaultOpenTerminal?: boolean; reason?: string }) => {
      if (!projectId) {
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      setStartModalRequest({
        ticketId,
        targetColumn: opts?.targetColumn,
        defaultOpenTerminal: opts?.defaultOpenTerminal ?? !getWorkspaceLayoutState().chatFirst,
        reason: opts?.reason,
      })
    },
    [projectId],
  )

  const reenterExplain = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      setBoardError(null)
      dragTicket(ticketId, 'explain')
        .then(() => {
          setView('board')
          setSelection({ projectId, ticketId })
          setWorkflowRefreshKey((n) => n + 1)
          refreshWorkflowCards(projectId)
          refreshTickets(projectId)
          expandDock()

          const existingTerminal = findProjectTicketTerminal(projectId, ticketId)
          focusProjectTab(projectId, existingTerminal && isTerminalActive(existingTerminal.status) ? existingTerminal.terminalId : LOGS_TAB_ID)
        })
        .catch((e: unknown) => {
          const message = apiErrorMessage(e, 'Could not restart Explain for this ticket.')
          const code = e instanceof ApiError ? e.code : null

          if (code === 'workspace_missing' || code === 'workspace_invalid' || code === 'branch_changed' || code === 'not_started') {
            openSetupModal(ticketId, { targetColumn: 'explain', reason: message })
            return
          }

          setBoardError(message)
        })
    },
    [projectId, expandDock, openSetupModal],
  )

  const handleStepStarted = useCallback(
    (ticketId: string, column: Column) => {
      if (!projectId) {
        return
      }

      const existingTerminal = findProjectTicketTerminal(projectId, ticketId)

      if (column !== 'explain' && existingTerminal && isTerminalActive(existingTerminal.status)) {
        return
      }

      expandDock()
      focusProjectTab(projectId, LOGS_TAB_ID)
    },
    [projectId, expandDock],
  )

  const launchInstantTerminal = useCallback(
    async (
      ticketId: string,
      opts?: { automatic?: boolean; previous?: TerminalDescriptor },
    ) => {
      if (!projectId) {
        return
      }

      const automatic = opts?.automatic ?? false
      const key = `${projectId}:${ticketId}`

      if (autoLaunchInFlightRef.current.has(key)) {
        return
      }

      const existing = findProjectTicketTerminal(projectId, ticketId, !automatic)

      if (!opts?.previous && existing && isTerminalActive(existing.status)) {
        focusProjectTab(projectId, existing.terminalId, true)
        promoteTerminal(ticketId)
        setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? null : prev))
        return
      }

      const card = getWorkflowCardSnapshot(projectId, ticketId)
      const provider = opts?.previous?.provider ?? card?.codeProvider ?? null

      if (!card || !card.branch || (provider !== 'claudeCode' && provider !== 'codex')) {
        return
      }

      autoLaunchInFlightRef.current.add(key)

      try {
        const permissionMode = automatic
          ? 'readOnly'
          : opts?.previous?.permissionMode && opts.previous.permissionMode !== 'readOnly'
            ? opts.previous.permissionMode
            : provider === 'claudeCode'
              ? 'acceptEdits'
              : 'default'

        await openNewProjectTerminal(projectId, ticketId, {
          kind: 'agent',
          provider,
          model: opts?.previous?.model ?? card.codeModel ?? undefined,
          effort: opts?.previous?.effort ?? card.codeEffort ?? undefined,
          permissionMode,
          role: 'code',
        })
        promoteTerminal(ticketId)
        setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? null : prev))
      } catch (e: unknown) {
        const conflictId = extractConflictTerminalId(e)

        if (conflictId) {
          focusProjectTab(projectId, conflictId, true)
          promoteTerminal(ticketId)
          setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? null : prev))
          return
        }

        setAutoLaunchNotice({
          projectId,
          ticketId,
          message: apiErrorMessage(e, 'Could not start the ticket terminal right now.'),
        })
      } finally {
        autoLaunchInFlightRef.current.delete(key)
      }
    },
    [projectId],
  )

  const openTicketWorkspace = useCallback(
    (ticketId: string, opts?: { keyboardEnter?: boolean }) => {
      if (!projectId) {
        return
      }

      if (opts?.keyboardEnter && isBacklogTicket(ticketId) && !isConfiguredTicket(ticketId)) {
        openSetupModal(ticketId, { targetColumn: 'explain' })
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      openWorkspaceOverlayForTicket(projectId, ticketId)
      setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? prev : null))
    },
    [projectId, isBacklogTicket, isConfiguredTicket, openSetupModal, openWorkspaceOverlayForTicket],
  )

  const previewTimer = useRef<number | undefined>(undefined)
  useEffect(() => () => window.clearTimeout(previewTimer.current), [projectId, view, mainTab, workspaceOpen])

  const previewTicket = useCallback((ticketId: string, open = false) => {
    window.clearTimeout(previewTimer.current)
    if (!projectId) {
      return
    }
    if (open) {
      setPanelOpen(loadPanelOpen())
      openTicketWorkspace(ticketId)
      return
    }
    setSelection({ projectId, ticketId })
    // Opening the panel immediately moves the rightmost cards out from under a double-click.
    if (!panelOpen) {
      previewTimer.current = window.setTimeout(() => setPanelOpen(true), 300)
    }
  }, [projectId, openTicketWorkspace, panelOpen])

  const selectTicket = useCallback(
    (ticketId: string) => {
      openTicketWorkspace(ticketId)
    },
    [openTicketWorkspace],
  )

  const openTicketOf = useCallback(
    ({ projectId: ticketProjectId, ticketId }: TicketPlace) => {
      if (ticketProjectId !== projectId) {
        onSelectProject?.(ticketProjectId)
      }

      setView('board')
      setSelection({ projectId: ticketProjectId, ticketId })
      openWorkspaceOverlayForTicket(ticketProjectId, ticketId)
    },
    [projectId, onSelectProject, openWorkspaceOverlayForTicket],
  )
  useOpenFromNote(openTicketOf)

  const openTicketWorkspaceFromKeyboard = useCallback(
    (ticketId: string) => {
      openTicketWorkspace(ticketId, { keyboardEnter: true })
    },
    [openTicketWorkspace],
  )

  /** Demoted to "Custom launch…" inside the ⋯ overflow menu; normal clicks launch immediately without blocking dialogs. */
  const openCustomTerminalDialog = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      if (isBacklogTicket(ticketId) && !isConfiguredTicket(ticketId)) {
        openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: true })
        return
      }

      setLaunchDialog({ ticketId, previous: findProjectTicketTerminal(projectId, ticketId) })
    },
    [projectId, isBacklogTicket, isConfiguredTicket, openSetupModal],
  )

  const openTicketTerminal = useCallback(
    (ticketId: string, previous?: TerminalDescriptor) => {
      if (!projectId) {
        return
      }

      if (isBacklogTicket(ticketId) && !isConfiguredTicket(ticketId)) {
        openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: true })
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      openWorkspaceOverlayForTicket(projectId, ticketId)
      promoteTerminal(ticketId)
      void launchInstantTerminal(ticketId, { automatic: false, previous })
    },
    [projectId, isBacklogTicket, isConfiguredTicket, openSetupModal, openWorkspaceOverlayForTicket, launchInstantTerminal],
  )

  const handleOverlayRefreshTicket = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      void refreshTicket(ticketId)
        .then(() => {
          refreshTickets(projectId)
          refreshWorkflowCards(projectId)
          setWorkflowRefreshKey((n) => n + 1)
        })
        .catch((e: unknown) => {
          setBoardError(apiErrorMessage(e, 'Could not refresh the ticket from Jira.'))
        })
    },
    [projectId],
  )

  const handleOverlayRemoveWorktree = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      if (!window.confirm('Remove this ticket worktree from disk? The branch is kept.')) {
        return
      }

      void getWorkflow(ticketId)
        .then(async (wf) => {
          if (!wf?.workspacePath) {
            return
          }

          await api<void>(`/api/projects/${encodeURIComponent(projectId)}/git/worktrees/remove`, {
            method: 'POST',
            body: { path: wf.workspacePath },
          })
          setWorkflowRefreshKey((n) => n + 1)
          refreshWorkflowCards(projectId)
          refreshTickets(projectId)
        })
        .catch((e: unknown) => {
          setBoardError(apiErrorMessage(e, 'Could not remove the worktree.'))
        })
    },
    [projectId],
  )

  const handleOverlayRemoveTicket = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      if (!window.confirm('Remove this ticket from the board and delete its evidence files? Jira is not changed.')) {
        return
      }

      void removeTicket(ticketId)
        .then(() => {
          clearSelection()
          refreshTickets(projectId)
          refreshWorkflowCards(projectId)
        })
        .catch((e: unknown) => {
          setBoardError(apiErrorMessage(e, 'Could not remove the ticket.'))
        })
    },
    [projectId, clearSelection],
  )

  const [conflict, setConflict] = useState<(BusyConflict & { ticketId: string; projectId: string }) | null>(null)
  const [replacing, setReplacing] = useState(false)
  const [replaceError, setReplaceError] = useState<string | null>(null)

  const showLaunchedTerminal = useCallback((ticketId: string, terminalId?: string) => {
    if (projectId) {
      setView('board')
      setSelection({ projectId, ticketId })
      openWorkspaceOverlayForTicket(projectId, ticketId)
      promoteTerminal(ticketId)

      if (terminalId) {
        focusProjectTab(projectId, terminalId, true)
      }
    }
  }, [projectId, openWorkspaceOverlayForTicket])

  const launchTerminal = useCallback(async (ticketId: string, request: StartTerminalRequest) => {
    if (!projectId) {
      return false
    }

    try {
      await openNewProjectTerminal(projectId, ticketId, request)
      showLaunchedTerminal(ticketId)
      return true
    } catch (error) {
      const activeTerminalId = extractConflictTerminalId(error)
      if (!activeTerminalId || request.replaceTerminalId) {
        throw error
      }

      setReplaceError(null)
      setConflict({ projectId, ticketId, request, activeTerminalId })
      return false
    }
  }, [projectId, showLaunchedTerminal])

  const replaceConflictingTerminal = async () => {
    if (!conflict || conflict.projectId !== projectId) {
      return
    }

    setReplacing(true)
    setReplaceError(null)
    try {
      await launchTerminal(conflict.ticketId, { ...conflict.request, replaceTerminalId: conflict.activeTerminalId })
      setConflict(null)
    } catch (error) {
      setReplaceError(apiErrorMessage(error, 'Could not replace the open terminal.'))
    } finally {
      setReplacing(false)
    }
  }

  const handleTicketStarted = useCallback(
    (ticketId: string, _workflow: Workflow, startedWith: StartTicketBody) => {
      if (!projectId) {
        return
      }

      setStartModalRequest(null)
      setSelection({ projectId, ticketId })
      openWorkspaceOverlayForTicket(projectId, ticketId)
      setWorkflowRefreshKey((n) => n + 1)
      refreshWorkflowCards(projectId)
      refreshTickets(projectId)

      if (startedWith.openTerminal && (startedWith.codeProvider === 'claudeCode' || startedWith.codeProvider === 'codex')) {
        const permissionMode = startedWith.permissionMode ?? (startedWith.codeProvider === 'claudeCode' ? 'bypassPermissions' : 'fullAccess')
        promoteTerminal(ticketId)
        void launchTerminal(ticketId, {
          kind: 'agent',
          provider: startedWith.codeProvider,
          profileId: startedWith.codeProfileId,
          model: startedWith.codeModel,
          effort: startedWith.codeEffort,
          permissionMode,
          role: 'code',
        }).catch((e: unknown) => {
          setBoardError(apiErrorMessage(e, 'Could not launch the interactive terminal.'))
        })
      }
    },
    [projectId, openWorkspaceOverlayForTicket, launchTerminal],
  )

  const handleResumeSessionInTerminal = useCallback(
    async (ticketId: string, request: StartTerminalRequest) => {
      await launchTerminal(ticketId, request)
    },
    [launchTerminal],
  )

  const handleResumeConversationInTerminal = useCallback(
    (request: ResumeConversationRequest) => launchTerminal(request.ticketId, {
      provider: request.provider,
      cliSessionId: request.cliSessionId,
      role: 'code',
    }),
    [launchTerminal],
  )

  const handleHandBackTerminal = useCallback(
    async (terminalId: string) => {
      await handBackProjectTerminal(projectId, terminalId)
    },
    [projectId],
  )

  const handleStopTerminal = useCallback(
    (terminalId: string) => {
      void stopProjectTerminal(projectId, terminalId).catch((e: unknown) => {
        setBoardError(apiErrorMessage(e, 'Could not stop the terminal.'))
      })
    },
    [projectId],
  )

  const handleRestartTerminal = useCallback(
    (terminal: TerminalDescriptor) => {
      void restartProjectTerminal(projectId, terminal).catch((e: unknown) => {
        setBoardError(apiErrorMessage(e, 'Could not restart the terminal.'))
      })
    },
    [projectId],
  )

  const requestStartFromPanel = useCallback(
    (ticketId: string) => {
      if (isConfiguredTicket(ticketId)) {
        reenterExplain(ticketId)
        return
      }

      setBoardError(null)
      openSetupModal(ticketId, { targetColumn: 'explain' })
    },
    [isConfiguredTicket, reenterExplain, openSetupModal],
  )

  const refreshBoard = useCallback(() => {
    setWorkflowRefreshKey((n) => n + 1)
    refreshWorkflowCards(projectId)
    refreshTickets(projectId)
  }, [projectId])

  // Drag-and-drop and "Move to…" both go through the workflow engine; unconfigured Backlog opens the start dialog.
  const moveTicket = useCallback(
    (ticketId: string, target: Column) => {
      const from = getWorkflowCardSnapshot(projectId, ticketId)?.column ?? 'backlog'

      if (isBacklogTicket(ticketId)) {
        if (target === 'done') {
          setBoardError('Start the ticket first.')
          return
        }

        setBoardError(null)
        if (!isConfiguredTicket(ticketId)) {
          openSetupModal(ticketId, { targetColumn: target })
        } else if (target === 'explain') {
          reenterExplain(ticketId)
        } else {
          setSkipRequest({ ticketId, from: 'backlog', target })
        }
        return
      }

      setBoardError(null)
      dragTicket(ticketId, target)
        .then(refreshBoard)
        .catch((e: unknown) => {
          if (canConfirmSkip(e) && stepsBetween(from, target).length > 0) {
            setSkipRequest({ ticketId, from, target })
            return
          }

          setBoardError(apiErrorMessage(e, 'Could not move the ticket.'))
        })
    },
    [projectId, isBacklogTicket, isConfiguredTicket, reenterExplain, openSetupModal, refreshBoard],
  )

  const confirmSkip = useCallback(() => {
    if (!skipRequest) {
      return
    }

    setSkipping(true)
    dragTicket(skipRequest.ticketId, skipRequest.target, undefined, true)
      .then(refreshBoard)
      .catch((e: unknown) => setBoardError(apiErrorMessage(e, 'Could not move the ticket.')))
      .finally(() => {
        setSkipping(false)
        setSkipRequest(null)
      })
  }, [skipRequest, refreshBoard])

  const closeStartModal = useCallback(() => {
    setStartModalRequest(null)
  }, [])

  const closeLaunchDialog = useCallback(() => {
    setLaunchDialog(null)
  }, [])

  useEffect(() => {
    applyTheme(theme)

    if (theme !== 'system') {
      return undefined
    }

    return subscribeSystemTheme(() => {
      applyTheme('system')
    })
  }, [theme])

  const sidebarOpen = useLeftSidebarOpen()
  const openSidebar = useCallback(() => setLeftSidebarOpen(true), [])
  const closeSidebar = useCallback(() => setLeftSidebarOpen(false), [])
  const openUsage = useCallback(() => handleSelectView('usage'), [handleSelectView])

  // UI guidelines: Ctrl+K opens the command palette from anywhere, including text fields.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && e.shiftKey && !e.altKey && e.key.toLowerCase() === 'b' && !isInteractiveInputTarget(e.target)) {
        e.preventDefault()
        toggleLeftSidebar()
        return
      }

      if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        setPaletteOpen((o) => !o)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  useEffect(() => {
    const syncFromLocation = () => {
      const target = resolveDeepLink(window.location)

      if (!target) {
        return
      }

      setView(target.view)

      if (target.settingsSection) {
        setSettingsSection(target.settingsSection)
      }

      if (target.ticketId && projectId) {
        setSelection({ projectId, ticketId: target.ticketId })
        setWorkspaceOverlay({ projectId, ticketId: target.ticketId })
      } else if (target.view !== 'board') {
        setWorkspaceOverlay(null)
      }
    }

    window.addEventListener('popstate', syncFromLocation)
    window.addEventListener('hashchange', syncFromLocation)
    return () => {
      window.removeEventListener('popstate', syncFromLocation)
      window.removeEventListener('hashchange', syncFromLocation)
    }
  }, [projectId])

  const current = navItemFor(view)

  return (
    <>
      <ShellCommandPalette
        open={paletteOpen}
        projectId={projectId}
        theme={theme}
        isBoardView={isBoardView}
        panelOpen={panelOpen}
        selectedTicketId={selectedTicketId}
        onClose={closePalette}
        onSelectView={handleSelectView}
        onOpenSettingsSection={openSettingsSection}
        onThemeChange={setTheme}
        onTogglePanel={toggleRightPanel}
        onShowChanges={showChanges}
        onSelectTicket={selectTicket}
        onOpenTicketTerminal={openTicketTerminal}
      />
      {currentProject && startModalRequest && (
        <StartModalHost
          projectId={currentProject.id}
          request={startModalRequest}
          jiraConnected={jiraConnected}
          onClose={closeStartModal}
          onTicketRefreshed={refreshCurrentTickets}
          onStarted={handleTicketStarted}
        />
      )}
      {launchDialog && (
        <LaunchTerminalDialogHost
          projectId={projectId}
          ticketId={launchDialog.ticketId}
          previous={launchDialog.previous}
          onCancel={closeLaunchDialog}
          onLaunch={handleResumeSessionInTerminal}
        />
      )}
      {conflict && conflict.projectId === projectId && (
        <Suspense fallback={DialogLoadingFallback}>
          <TerminalConflictScreen
            conflict={conflict}
            busy={replacing}
            error={replaceError}
            onGoToOpen={(id) => {
              showLaunchedTerminal(conflict.ticketId, id)
              setConflict(null)
            }}
            onStopAndResume={() => void replaceConflictingTerminal()}
            onCancel={() => setConflict(null)}
          />
        </Suspense>
      )}
      {skipRequest && (
        <Suspense fallback={DialogLoadingFallback}>
          <SkipStepsScreen
            ticketKey={getTicketsSnapshot(projectId).byId.get(skipRequest.ticketId)?.issueKey ?? 'this ticket'}
            target={skipRequest.target}
            skipped={stepsBetween(skipRequest.from, skipRequest.target)}
            busy={skipping}
            onCancel={() => setSkipRequest(null)}
            onConfirm={confirmSkip}
          />
        </Suspense>
      )}
      <BoardLiveAnnouncer projectId={projectId} />
      {projects.map((project) => (
        <NeedsYouNotifier key={project.id} projectId={project.id} realtime={realtime} onOpen={openTicketOf} />
      ))}
      <div className="grid h-full grid-cols-[minmax(0,1fr)] grid-rows-[minmax(0,1fr)_var(--layout-statusbar)]">
        <div className="flex min-h-0">
          {!sidebarOpen && (
            <IconRail
              view={view}
              projectId={projectId}
              sidebarOpen={false}
              onSelectView={handleSelectView}
              onGoHome={goHome}
              onOpenSidebar={openSidebar}
            />
          )}
          {sidebarOpen && (
            <Sidebar
              view={view}
              realtime={realtime}
              projects={projects}
              currentProject={currentProject}
              activeTicketId={workspaceTicketId}
              onSelectView={handleSelectView}
              onGoHome={goHome}
              onSelectProject={onSelectProject}
              onAddProject={onAddProject}
              onManageProjects={openManageProjects}
              onSelectTicket={selectTicket}
              onClose={closeSidebar}
            />
          )}

          <div className="flex min-h-0 min-w-0 flex-1 flex-col">
            <TopBar
              view={view}
              project={currentProject}
              sidebarOpen={sidebarOpen}
              onOpenSidebar={openSidebar}
              onOpenPalette={openPalette}
              onSelectView={handleSelectView}
            />
            <main className="relative flex min-h-0 min-w-0 flex-1 flex-col bg-background" aria-label={current.label}>
              <SetupNotice realtime={realtime} jiraStatus={jiraLoaded ? (jira.connection?.status ?? null) : undefined} onOpenProviders={openProvidersSettings} onOpenJira={openJiraSettings} />
              <div className="min-h-0 flex-1" data-chat-canvas={view === 'chat' ? 'true' : undefined}>
                {view === 'chat' ? (
                  <ChatLanding
                    project={currentProject}
                    projects={projects}
                    realtime={realtime}
                    onSelectProject={handleSelectProjectForChat}
                    onAddProject={handleAddProjectForChat}
                  />
                ) : view === 'board' ? (
                <div data-dock-workspace className="flex h-full min-h-0 flex-col">
                  <div inert={workspaceOpen} className="flex min-h-0 flex-1 flex-col">
                    <Suspense fallback={ViewLoadingFallback}>
                      <BoardScreen
                        projectId={projectId}
                        currentProject={currentProject}
                        mainTab={mainTab}
                        onMainTabChange={setMainTab}
                        selectedTicketId={selectedTicketId}
                        boardError={boardError}
                        onDismissBoardError={dismissBoardError}
                        jiraConnected={jiraConnected}
                        jiraDisconnected={jiraDisconnected}
                        overlayOpen={workspaceOpen}
                        onSelectTicket={previewTicket}
                        onOpenTerminal={openTicketWorkspaceFromKeyboard}
                        onMoveTicket={moveTicket}
                        onLoadFromJira={openJiraBoardSource}
                        onConnectJira={openJiraSettings}
                        onAddProject={onAddProject}
                        panelOpen={panelOpen}
                        onTogglePanel={toggleRightPanel}
                      />
                    </Suspense>
                  </div>
                  {workspaceOpen && (
                    <Suspense fallback={DialogLoadingFallback}>
                      <TicketWorkspaceScreen
                        open
                        projectId={projectId}
                        projectName={currentProject?.name ?? null}
                        ticketId={workspaceTicketId}
                        realtime={realtime}
                        autoLaunchNotice={currentAutoLaunchNotice}
                        onDismissAutoLaunchNotice={dismissAutoLaunchNotice}
                        onOpenAgentCli={openTicketTerminal}
                        onOpenQaSettings={openQaSettings}
                        onOpenVerificationSettings={openVerificationSettings}
                        onOpenCustomTerminalDialog={openCustomTerminalDialog}
                        onResumeSessionInTerminal={handleResumeSessionInTerminal}
                        onRefreshTicket={handleOverlayRefreshTicket}
                        onRemoveWorktree={handleOverlayRemoveWorktree}
                        onRemoveTicket={handleOverlayRemoveTicket}
                        nestedOverlayOpen={Boolean(startModalRequest || launchDialog || conflict || paletteOpen)}
                        agentsOpenRequest={agentsOpenRequest}
                        onClose={closeWorkspaceOverlay}
                        renderChatPane={({ diffStats, changedFiles, onOpenFile, onFocusChanges, onFocusTerminal, onPromoteTerminal, onOpenTab, onOpenLogs }) =>
                          projectId && workspaceTicketId ? (
                            <WorkspaceChatHost
                              projectId={projectId}
                              projectName={currentProject?.name ?? null}
                              ticketId={workspaceTicketId}
                              realtime={realtime}
                              diffStats={diffStats}
                              changedFiles={changedFiles}
                              onOpenFile={onOpenFile}
                              onFocusChanges={onFocusChanges}
                              onFocusTerminal={onFocusTerminal}
                              onPromoteTerminal={onPromoteTerminal}
                              onOpenTab={onOpenTab}
                              onOpenLogs={onOpenLogs}
                              onRequestStart={requestStartFromPanel}
                              onStepStarted={handleStepStarted}
                              onResumeSessionInTerminal={launchTerminal}
                            />
                          ) : null
                        }
                        infoPanel={
                          <TicketPanelContainer
                            projectId={projectId}
                            selectedTicketId={workspaceTicketId}
                            realtime={realtime}
                            jiraConnected={jiraConnected}
                            workflowRefreshKey={workflowRefreshKey}
                            embedded
                            suppressLiveStream
                            onRemoved={clearSelection}
                            onTicketRefreshed={refreshCurrentTickets}
                            onRequestStart={requestStartFromPanel}
                            onStepStarted={handleStepStarted}
                            onOpenTerminal={openTicketTerminal}
                            onCustomTerminalLaunch={openCustomTerminalDialog}
                            onOpenPermissionsSettings={openPermissionsSettings}
                            onResumeSessionInTerminal={handleResumeSessionInTerminal}
                            onHandBackTerminal={handleHandBackTerminal}
                            onOpenVerification={workspaceTicketId ? () => setRightMainMode(workspaceTicketId, 'test') : undefined}
                            onOpenAgents={() => setAgentsOpenRequest((n) => n + 1)}
                          />
                        }
                      />
                    </Suspense>
                  )}
                  {/* Board-only background terminal pill host — unmounted while workspace overlay is open */}
                  {!workspaceOpen && (
                    <Suspense fallback={null}>
                      <DockScreen
                        projectId={projectId}
                        realtime={realtime}
                        selectedTicketId={selectedTicketId}
                        expandRequest={dockExpandRequest}
                        boardHidden
                        onSelectTicket={selectTicket}
                        onOpenTerminal={openTicketTerminal}
                        onResumeSessionInTerminal={handleResumeSessionInTerminal}
                        onRestartTerminal={handleRestartTerminal}
                        onHandBackTerminal={handleHandBackTerminal}
                        onStopTerminal={handleStopTerminal}
                      />
                    </Suspense>
                  )}
                </div>
              ) : view === 'agents' ? (
                <Suspense fallback={ViewLoadingFallback}>
                  <LazyAgentsView project={currentProject} onOpenTicket={selectTicket} />
                </Suspense>
              ) : view === 'jira' ? (
                <JiraWorkspace
                  project={currentProject}
                  realtime={realtime}
                  focusBoardSourceToken={focusBoardSourceToken}
                  onOpenTicket={selectTicket}
                  onOpenJiraSettings={openJiraSettings}
                />
              ) : view === 'memory' ? (
                <Suspense fallback={ViewLoadingFallback}>
                  <LazyMemoryView
                    project={currentProject}
                    realtime={realtime}
                    onOpenTicket={selectTicket}
                    onResumeInTerminal={handleResumeConversationInTerminal}
                    onAddProject={onAddProject}
                  />
                </Suspense>
              ) : view === 'usage' ? (
                <Suspense fallback={ViewLoadingFallback}>
                  <LazyUsageView realtime={realtime} onOpenTicket={selectTicket} />
                </Suspense>
              ) : (
                <Suspense fallback={ViewLoadingFallback}>
                  <LazySettingsView
                    realtime={realtime}
                    connection={connection}
                    system={system}
                    theme={theme}
                    onThemeChange={setTheme}
                    projects={projects}
                    currentProject={currentProject}
                    onSelectProject={onSelectProject}
                    onAddProject={onAddProject}
                    onRemoveProject={onRemoveProject}
                    section={settingsSection}
                    onSectionChange={setSettingsSection}
                    focusProjectsToken={focusProjectsToken}
                  />
                </Suspense>
              )}
            </div>
          </main>
          </div>

          {isBoardView && panelOpen && !workspaceOpen && (
            <TicketPanelContainer
              projectId={projectId}
              selectedTicketId={selectedTicketId}
              realtime={realtime}
              jiraConnected={jiraConnected}
              workflowRefreshKey={workflowRefreshKey}
              onRemoved={clearSelection}
              onTicketRefreshed={refreshCurrentTickets}
              onRequestStart={requestStartFromPanel}
              onStepStarted={handleStepStarted}
              onOpenTerminal={openTicketTerminal}
              onCustomTerminalLaunch={openCustomTerminalDialog}
              onOpenPermissionsSettings={openPermissionsSettings}
              onResumeSessionInTerminal={handleResumeSessionInTerminal}
              onHandBackTerminal={handleHandBackTerminal}
            />
          )}
        </div>
        <StatusBar
          connection={connection}
          theme={theme}
          onThemeChange={setTheme}
          onOpenUsage={openUsage}
          // The window has no other way to sign in again.
          onLogout={desktop() ? undefined : onLogout}
        />
      </div>
    </>
  )
}
