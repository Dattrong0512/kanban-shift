import { lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Activity,
  Blocks,
  BookOpen,
  Bot,
  CheckCircle2,
  FolderGit2,
  GitCompare,
  Globe,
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
import { LOGS_TAB_ID } from '../features/agents/AgentDock'
import { TerminalConflictDialog, extractConflictTerminalId, type BusyConflict } from '../features/agents/TerminalConflictDialog'
import {
  findProjectTicketTerminal,
  focusProjectTab,
  handBackProjectTerminal,
  openNewProjectTerminal,
  restartProjectTerminal,
  stopProjectTerminal,
  useSyncProjectTerminals,
} from '../features/agents/useProjectTerminals'
import { announcement } from '../features/board/announce'
import { useSyncAgentSummaries } from '../features/board/useAgentSummaries'
import { getWorkflowCardSnapshot, getWorkflowCardsSnapshot, refreshWorkflowCards, useSyncWorkflowCards, useWorkflowCard, useWorkflowCardsMap } from '../features/board/useWorkflowCards'
import { useSyncGitStatus } from '../features/git/useGitStatus'
import { useJiraConnection } from '../features/jira/useJiraConnection'
import type { ResumeConversationRequest } from '../features/memory/ConversationsTab'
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
import { ApiError, apiErrorMessage } from '../lib/api'
import type { ConnectionStatus, Realtime, SystemStatus } from '../lib/realtime'
import { getConcurrencyLimits } from '../features/providers/concurrencyApi'
import { isProviderReady, listProviders } from '../features/providers/providerApi'
import { isTerminalActive, listProjectTerminals, type StartTerminalRequest, type TerminalDescriptor } from '../features/agents/terminalApi'
import { applyTheme, loadTheme, subscribeSystemTheme, type Theme } from '../lib/theme'
import type { Project } from '../lib/types'
import { dragTicket, getProjectWorkflowDefaults, startTicket, type Column, type StartTicketBody, type Workflow } from '../features/workflow/workflowApi'
import { BoardWorkspace, type MainTab } from './BoardWorkspace'
import { DockContainer } from './DockContainer'
import { ALL_NAV, IconRail, TOP_NAV, type View } from './IconRail'
import { PANEL, TicketPanelContainer } from './TicketPanelContainer'
import { TicketWorkspaceOverlay } from './TicketWorkspaceOverlay'
import { TopBar } from './TopBar'

export { PANEL }
export type { View }

export const RIGHT_PANEL_OPEN_KEY = 'kanbanshift.rightPanelOpen'

const LazyStartTicketModal = lazy(() => import('../features/workflow/StartTicketModal').then((m) => ({ default: m.StartTicketModal })))
const LazyTerminalLaunchDialog = lazy(() => import('../features/agents/TerminalLaunchDialog').then((m) => ({ default: m.TerminalLaunchDialog })))

const DialogLoadingFallback = (
  <div className="fixed inset-0 z-50 grid place-items-center bg-foreground/25">
    <p role="status" className="rounded-card bg-card px-4 py-3 text-[13px] text-muted-foreground">Loading dialog…</p>
  </div>
)

const LazyChangesWorkspace = lazy(() => import('./ChangesWorkspace').then((m) => ({ default: m.ChangesWorkspace })))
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
  <div className="flex h-full items-center justify-center text-[13px] text-muted-foreground">Loading…</div>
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

    const list: Command[] = ALL_NAV.map((n) => ({
      id: `nav-${n.id}`,
      label: `Go to ${n.label}`,
      icon: n.icon,
      run: () => onSelectView(n.id),
    }))

    list.push(
      { id: 'settings-general', label: 'Settings: General', hint: 'Settings', icon: SlidersHorizontal, run: () => onOpenSettingsSection('general') },
      { id: 'settings-projects', label: 'Manage projects', hint: 'Settings · General', icon: FolderGit2, run: () => onOpenSettingsSection('general', true) },
      { id: 'settings-providers', label: 'Settings: Providers', hint: 'Settings', icon: Bot, run: () => onOpenSettingsSection('providers') },
      { id: 'settings-jira', label: 'Settings: Jira', hint: 'Settings', icon: Plug, run: () => onOpenSettingsSection('jira') },
      { id: 'settings-global', label: 'Settings: Global defaults', hint: 'Settings', icon: Globe, run: () => onOpenSettingsSection('global') },
      { id: 'settings-verification', label: 'Settings: Verification', hint: 'Settings · Project', icon: CheckCircle2, run: () => onOpenSettingsSection('verification') },
      { id: 'settings-permissions', label: 'Settings: Permissions', hint: 'Settings · Project', icon: ShieldCheck, run: () => onOpenSettingsSection('permissions') },
      { id: 'settings-memory', label: 'Settings: Memory', hint: 'Settings · Project', icon: BookOpen, run: () => onOpenSettingsSection('memory') },
      { id: 'settings-automation', label: 'Settings: Automation', hint: 'Settings · Project', icon: Blocks, run: () => onOpenSettingsSection('automation') },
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
  request: { ticketId: string; targetColumn?: Column; defaultOpenTerminal: boolean }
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
      <LazyStartTicketModal
        open
        projectId={projectId}
        ticketId={ticket.id}
        ticketKey={ticket.issueKey}
        ticketTitle={ticket.title}
        jiraConnected={jiraConnected}
        targetColumn={request.targetColumn}
        defaultOpenTerminal={request.defaultOpenTerminal}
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

interface Props {
  connection: ConnectionStatus
  system?: SystemStatus | null
  initialView?: View
  initialSettingsSection?: SettingsSection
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
  initialView = 'board',
  initialSettingsSection = 'general',
  projects = [],
  currentProject = null,
  onSelectProject,
  onAddProject,
  onRemoveProject,
  onLogout,
  realtime = null,
}: Props) {
  const [view, setView] = useState<View>(initialView)
  const [settingsSection, setSettingsSection] = useState<SettingsSection>(initialSettingsSection)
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
  } | null>(null)
  const [workflowRefreshKey, setWorkflowRefreshKey] = useState(0)
  const [launchDialog, setLaunchDialog] = useState<{ ticketId: string; previous?: TerminalDescriptor } | null>(null)
  const [boardError, setBoardError] = useState<string | null>(null)
  const [memoryPending, setMemoryPending] = useState<{ projectId: string | null; count: number }>({
    projectId: null,
    count: 0,
  })
  const [selection, setSelection] = useState<{ projectId: string; ticketId: string } | null>(null)
  const [workspaceOverlay, setWorkspaceOverlay] = useState<{ projectId: string; ticketId: string } | null>(null)
  const [autoLaunchNotice, setAutoLaunchNotice] = useState<{ projectId: string; ticketId: string; message: string } | null>(null)
  const [autoLaunchPendingKey, setAutoLaunchPendingKey] = useState<string | null>(null)
  const [paletteOpen, setPaletteOpen] = useState(false)
  const startingDefaultsRef = useRef<Set<string>>(new Set())
  const autoLaunchInFlightRef = useRef<Set<string>>(new Set())

  const projectId = currentProject?.id ?? null
  const projectIdRef = useRef<string | null>(projectId)

  useEffect(() => {
    projectIdRef.current = projectId
  }, [projectId])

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
  const isAutoLaunchPending = Boolean(
    workspaceTicketId && projectId && autoLaunchPendingKey === `${projectId}:${workspaceTicketId}`,
  )

  const setRightPanelOpen = useCallback((open: boolean) => {
    setPanelOpen(open)
    savePanelOpen(open)
  }, [])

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
    setView('board')
    setWorkspaceOverlay(null)
    setMainTab('board')
  }, [])

  const openManageProjects = useCallback(() => {
    openSettingsSection('general', true)
  }, [openSettingsSection])

  const openProvidersSettings = useCallback(() => {
    openSettingsSection('providers')
  }, [openSettingsSection])

  const openJiraSettings = useCallback(() => {
    openSettingsSection('jira')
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
    (ticketId: string, opts?: { targetColumn?: Column; defaultOpenTerminal?: boolean }) => {
      if (!projectId) {
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      setStartModalRequest({
        ticketId,
        targetColumn: opts?.targetColumn,
        defaultOpenTerminal: opts?.defaultOpenTerminal ?? true,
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
          setRightPanelOpen(true)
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
            setBoardError(message)
            openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: false })
            return
          }

          setBoardError(message)
        })
    },
    [projectId, setRightPanelOpen, expandDock, openSetupModal],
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

  const launchReadOnlyTerminal = useCallback(
    async (ticketId: string, automatic: boolean) => {
      if (!projectId) {
        return
      }

      const key = `${projectId}:${ticketId}`

      if (autoLaunchInFlightRef.current.has(key)) {
        return
      }

      const existing = findProjectTicketTerminal(projectId, ticketId)

      if (existing && isTerminalActive(existing.status)) {
        expandDock()
        focusProjectTab(projectId, existing.terminalId, true)
        return
      }

      const card = getWorkflowCardSnapshot(projectId, ticketId)
      const provider = card?.codeProvider

      if (!card || !card.branch || (provider !== 'claudeCode' && provider !== 'codex')) {
        return
      }

      if (automatic) {
        if (card.substate === 'running' || Boolean(card.waiting)) {
          setAutoLaunchNotice({
            projectId,
            ticketId,
            message: 'Workflow is active — showing live Logs so it is not interrupted.',
          })
          return
        }

        if (card.substate !== 'idle') {
          setAutoLaunchNotice({
            projectId,
            ticketId,
            message: 'Ticket needs workflow attention — showing live workflow and Logs.',
          })
          return
        }
      }

      autoLaunchInFlightRef.current.add(key)
      setAutoLaunchPendingKey(key)

      try {
        if (automatic) {
          const [activeTerminals, limits, providers] = await Promise.all([
            listProjectTerminals(projectId, false),
            getConcurrencyLimits(),
            listProviders(),
          ])

          if (projectIdRef.current !== projectId) {
            return
          }

          const current = getWorkflowCardSnapshot(projectId, ticketId)

          if (!current || current.substate !== 'idle' || current.waiting) {
            return
          }

          const concurrent = findProjectTicketTerminal(projectId, ticketId)

          if (concurrent && isTerminalActive(concurrent.status)) {
            expandDock()
            focusProjectTab(projectId, concurrent.terminalId, true)
            setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? null : prev))
            return
          }

          const providerStatus = providers.find((p) => p.kind === provider)

          if (!providerStatus || !isProviderReady(providerStatus)) {
            if (providers.length > 0) {
              setAutoLaunchNotice({
                projectId,
                ticketId,
                message: 'Provider is not ready — showing live Logs.',
              })
            }

            return
          }

          const activeTerms = activeTerminals.filter((t) => isTerminalActive(t.status))
          const activeWorkflows = Array.from(getWorkflowCardsSnapshot(projectId).values()).filter(
            (c) => c.substate === 'running' || Boolean(c.waiting),
          )
          const usedGlobal = activeTerms.length + activeWorkflows.length
          const usedSub =
            activeTerms.filter((t) => t.provider === provider).length +
            activeWorkflows.filter((c) => {
              const activeProvider =
                c.substate === 'running' && (c.column === 'planReview' || c.column === 'codeReview')
                  ? (c.reviewProvider ?? c.codeProvider)
                  : c.codeProvider
              return activeProvider === provider
            }).length

          // Leave at least one spare shared slot so a read-only terminal never blocks Plan or another step.
          if (limits.maxConcurrentAgents - usedGlobal < 2 || limits.maxPerSubscription - usedSub < 2) {
            setAutoLaunchNotice({
              projectId,
              ticketId,
              message: 'Shared agent slots are nearly full — showing live Logs so workflows are not blocked.',
            })
            return
          }
        }

        await openNewProjectTerminal(projectId, ticketId, {
          provider,
          model: card.codeModel ?? undefined,
          effort: card.codeEffort ?? undefined,
          permissionMode: 'readOnly',
          role: 'code',
        })
        setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? null : prev))
      } catch (e: unknown) {
        const conflictId = extractConflictTerminalId(e)

        if (conflictId) {
          expandDock()
          focusProjectTab(projectId, conflictId, true)
          setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? null : prev))
          return
        }

        setAutoLaunchNotice({
          projectId,
          ticketId,
          message: automatic
            ? 'Could not auto-start read-only terminal — showing live Logs.'
            : apiErrorMessage(e, 'Could not open read-only terminal.'),
        })
        expandDock()
        focusProjectTab(projectId, LOGS_TAB_ID)
      } finally {
        autoLaunchInFlightRef.current.delete(key)
        setAutoLaunchPendingKey((prev) => (prev === key ? null : prev))
      }
    },
    [projectId, expandDock],
  )

  const handleOpenReadOnlyTerminal = useCallback(
    (ticketId: string) => {
      void launchReadOnlyTerminal(ticketId, false)
    },
    [launchReadOnlyTerminal],
  )

  const openTicketWorkspace = useCallback(
    (ticketId: string, opts?: { keyboardEnter?: boolean }) => {
      if (!projectId) {
        return
      }

      if (opts?.keyboardEnter && isBacklogTicket(ticketId) && !isConfiguredTicket(ticketId)) {
        openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: true })
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      setRightPanelOpen(true)
      setWorkspaceOverlay({ projectId, ticketId })
      setAutoLaunchNotice((prev) => (prev?.projectId === projectId && prev?.ticketId === ticketId ? prev : null))

      const existingTerminal = findProjectTicketTerminal(projectId, ticketId)

      if (existingTerminal) {
        expandDock()
        focusProjectTab(projectId, existingTerminal.terminalId, true)
        return
      }

      if (!isBacklogTicket(ticketId) || isConfiguredTicket(ticketId)) {
        expandDock()
        focusProjectTab(projectId, LOGS_TAB_ID)
        void launchReadOnlyTerminal(ticketId, true)
      }
    },
    [projectId, isBacklogTicket, isConfiguredTicket, openSetupModal, setRightPanelOpen, expandDock, launchReadOnlyTerminal],
  )

  const selectTicket = useCallback(
    (ticketId: string) => {
      openTicketWorkspace(ticketId)
    },
    [openTicketWorkspace],
  )

  const openTicketWorkspaceFromKeyboard = useCallback(
    (ticketId: string) => {
      openTicketWorkspace(ticketId, { keyboardEnter: true })
    },
    [openTicketWorkspace],
  )

  const openExplicitTerminalDialog = useCallback(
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
      setRightPanelOpen(true)

      const existingTerminal = findProjectTicketTerminal(projectId, ticketId)

      if (!previous && existingTerminal && isTerminalActive(existingTerminal.status)) {
        expandDock()
        focusProjectTab(projectId, existingTerminal.terminalId)
        return
      }

      setLaunchDialog({ ticketId, previous: previous ?? existingTerminal })
    },
    [projectId, isBacklogTicket, isConfiguredTicket, openSetupModal, setRightPanelOpen, expandDock],
  )

  const [conflict, setConflict] = useState<(BusyConflict & { ticketId: string; projectId: string }) | null>(null)
  const [replacing, setReplacing] = useState(false)
  const [replaceError, setReplaceError] = useState<string | null>(null)

  const showLaunchedTerminal = useCallback((ticketId: string, terminalId?: string) => {
    if (projectId) {
      setView('board')
      setSelection({ projectId, ticketId })
      setRightPanelOpen(true)
      expandDock()
      if (terminalId) {
        focusProjectTab(projectId, terminalId, true)
      }
    }
  }, [projectId, setRightPanelOpen, expandDock])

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
      setRightPanelOpen(true)
      setWorkflowRefreshKey((n) => n + 1)
      refreshWorkflowCards(projectId)
      refreshTickets(projectId)
      expandDock()

      if (startedWith.openTerminal && (startedWith.codeProvider === 'claudeCode' || startedWith.codeProvider === 'codex')) {
        const permissionMode = startedWith.permissionMode ?? (startedWith.codeProvider === 'claudeCode' ? 'acceptEdits' : 'default')
        void launchTerminal(ticketId, {
          provider: startedWith.codeProvider,
          profileId: startedWith.codeProfileId,
          model: startedWith.codeModel,
          effort: startedWith.codeEffort,
          permissionMode,
          role: 'code',
        }).catch((e: unknown) => {
          setBoardError(apiErrorMessage(e, 'Could not launch the interactive terminal.'))
          const existingTerminal = findProjectTicketTerminal(projectId, ticketId)
          focusProjectTab(projectId, existingTerminal ? existingTerminal.terminalId : LOGS_TAB_ID)
        })
        return
      }

      const existingTerminal = findProjectTicketTerminal(projectId, ticketId)
      focusProjectTab(projectId, existingTerminal ? existingTerminal.terminalId : LOGS_TAB_ID)
    },
    [projectId, setRightPanelOpen, expandDock, launchTerminal],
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

  const handleMemoryPendingCountChange = useCallback(
    (count: number) => {
      setMemoryPending({ projectId, count })
    },
    [projectId],
  )

  const memoryPendingCount = memoryPending.projectId === projectId ? memoryPending.count : null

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

  const startWithProjectDefaults = useCallback(
    (ticketId: string) => {
      if (!projectId || startingDefaultsRef.current.has(ticketId)) {
        return
      }

      startingDefaultsRef.current.add(ticketId)
      setBoardError(null)

      void getProjectWorkflowDefaults(projectId)
        .catch(() => null)
        .then(async (defaults) => {
          if (!defaults) {
            openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: false })
            return
          }

          // Safe defaults for subsequent unconfigured tickets: isolated worktree on project default base,
          // generated branch name, no branch reuse, no auto writable terminal, and no copied custom models.
          const body: StartTicketBody = {
            workspaceMode: 'worktree',
            reuseExisting: false,
            codeProvider: defaults.codeProvider,
            codeProfileId: defaults.codeProfileId ?? undefined,
            reviewProvider: defaults.reviewProvider ?? undefined,
            reviewProfileId: defaults.reviewProfileId ?? undefined,
          }

          try {
            const wf = await startTicket(ticketId, body)
            handleTicketStarted(ticketId, wf, body)
          } catch (e: unknown) {
            const code = e instanceof ApiError ? e.code : null

            if (code === 'already_started') {
              refreshWorkflowCards(projectId)
              refreshTickets(projectId)
              setSelection({ projectId, ticketId })
              return
            }

            setBoardError(apiErrorMessage(e, 'Could not start the ticket with project defaults.'))
            openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: false })
          }
        })
        .finally(() => {
          startingDefaultsRef.current.delete(ticketId)
        })
    },
    [projectId, openSetupModal, handleTicketStarted],
  )

  const requestStartFromPanel = useCallback(
    (ticketId: string) => {
      if (isConfiguredTicket(ticketId)) {
        reenterExplain(ticketId)
        return
      }

      startWithProjectDefaults(ticketId)
    },
    [isConfiguredTicket, reenterExplain, startWithProjectDefaults],
  )

  // Drag-and-drop and "Move to…" both go through the workflow engine; Backlog uses saved project defaults after first setup.
  const moveTicket = useCallback(
    (ticketId: string, target: Column) => {
      if (isBacklogTicket(ticketId)) {
        if (target !== 'explain') {
          setBoardError('Start the ticket in Explain first; Testing and Code Review are never skipped.')
          return
        }

        if (isConfiguredTicket(ticketId)) {
          reenterExplain(ticketId)
          return
        }

        setBoardError(null)
        startWithProjectDefaults(ticketId)
        return
      }

      setBoardError(null)
      dragTicket(ticketId, target).catch((e: unknown) => setBoardError(apiErrorMessage(e, 'Could not move the ticket.')))
    },
    [isBacklogTicket, isConfiguredTicket, reenterExplain, startWithProjectDefaults],
  )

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

  // UI guidelines: Ctrl+K opens the command palette from anywhere, including text fields.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if ((e.ctrlKey || e.metaKey) && !e.altKey && e.key.toLowerCase() === 'k') {
        e.preventDefault()
        setPaletteOpen((o) => !o)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const current = ALL_NAV.find((n) => n.id === view) ?? TOP_NAV[0]!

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
        <TerminalConflictDialog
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
      )}
      <BoardLiveAnnouncer projectId={projectId} />
      <div className="grid h-full grid-cols-[minmax(0,1fr)] grid-rows-[var(--layout-topbar)_minmax(0,1fr)]">
        <TopBar
          connection={connection}
          theme={theme}
          onThemeChange={setTheme}
          isBoardView={isBoardView}
          panelOpen={panelOpen}
          onTogglePanel={toggleRightPanel}
          projects={projects}
          currentProject={currentProject}
          onGoHome={goHome}
          onManageProjects={openManageProjects}
          onSelectProject={onSelectProject}
          onAddProject={onAddProject}
          onOpenPalette={openPalette}
          onLogout={onLogout}
        />

        <div className="flex min-h-0">
          <IconRail
            view={view}
            projectId={projectId}
            realtime={realtime}
            memoryPendingCount={memoryPendingCount}
            onSelectView={handleSelectView}
          />

          <main className="flex min-h-0 min-w-0 flex-1 flex-col" aria-label={current.label}>
            <SetupNotice realtime={realtime} jiraStatus={jiraLoaded ? (jira.connection?.status ?? null) : undefined} onOpenProviders={openProvidersSettings} onOpenJira={openJiraSettings} />
            <div className="min-h-0 flex-1">
              {view === 'board' ? (
                <div data-dock-workspace className="flex h-full min-h-0 flex-col">
                  <div className="flex min-h-0 flex-1 flex-col">
                    <BoardWorkspace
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
                      onSelectTicket={selectTicket}
                      onOpenTerminal={openTicketWorkspaceFromKeyboard}
                      onMoveTicket={moveTicket}
                      onLoadFromJira={openJiraBoardSource}
                      onConnectJira={openJiraSettings}
                      onAddProject={onAddProject}
                    />
                  </div>
                  <TicketWorkspaceOverlay
                    open={workspaceOpen}
                    projectId={projectId}
                    ticketId={workspaceTicketId}
                    autoLaunchNotice={currentAutoLaunchNotice}
                    autoLaunchPending={isAutoLaunchPending}
                    onDismissAutoLaunchNotice={dismissAutoLaunchNotice}
                    onOpenReadOnlyTerminal={handleOpenReadOnlyTerminal}
                    onOpenTerminalDialog={openExplicitTerminalDialog}
                    nestedOverlayOpen={Boolean(startModalRequest || launchDialog || conflict || paletteOpen)}
                    onClose={closeWorkspaceOverlay}
                    ticketPanel={
                      workspaceOpen ? (
                        <TicketPanelContainer
                          projectId={projectId}
                          selectedTicketId={workspaceTicketId}
                          realtime={realtime}
                          jiraConnected={jiraConnected}
                          workflowRefreshKey={workflowRefreshKey}
                          embedded
                          onRemoved={clearSelection}
                          onTicketRefreshed={refreshCurrentTickets}
                          onRequestStart={requestStartFromPanel}
                          onStepStarted={handleStepStarted}
                          onOpenTerminal={openTicketTerminal}
                          onResumeSessionInTerminal={handleResumeSessionInTerminal}
                          onHandBackTerminal={handleHandBackTerminal}
                        />
                      ) : null
                    }
                    changesPanel={
                      workspaceOpen ? (
                        <Suspense fallback={<div className="flex flex-1 items-center justify-center text-[13px] text-muted-foreground">Loading changes…</div>}>
                          <LazyChangesWorkspace
                            currentProject={currentProject}
                            selectedTicketId={workspaceTicketId}
                            ticketOnly
                          />
                        </Suspense>
                      ) : null
                    }
                    dock={
                      <DockContainer
                        projectId={projectId}
                        realtime={realtime}
                        selectedTicketId={selectedTicketId}
                        expandRequest={dockExpandRequest}
                        fillHeight={workspaceOpen}
                        onSelectTicket={selectTicket}
                        onOpenTerminal={openTicketTerminal}
                        onResumeSessionInTerminal={handleResumeSessionInTerminal}
                        onRestartTerminal={handleRestartTerminal}
                        onHandBackTerminal={handleHandBackTerminal}
                        onStopTerminal={handleStopTerminal}
                      />
                    }
                  />
                </div>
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
                    onPendingCountChange={handleMemoryPendingCountChange}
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
              onResumeSessionInTerminal={handleResumeSessionInTerminal}
              onHandBackTerminal={handleHandBackTerminal}
            />
          )}
        </div>
      </div>
    </>
  )
}
