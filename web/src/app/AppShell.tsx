import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Activity,
  BarChart3,
  Blocks,
  BookOpen,
  Bot,
  CheckCircle2,
  Filter,
  FolderGit2,
  GitCompare,
  Globe,
  KanbanSquare,
  LogOut,
  Monitor,
  Moon,
  PanelRightClose,
  PanelRightOpen,
  Plug,
  Search,
  Settings,
  ShieldCheck,
  SlidersHorizontal,
  Sun,
  Terminal,
  Ticket,
  WifiOff,
  Workflow as WorkflowIcon,
  X,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../components/Button'
import { CommandPalette, type Command } from '../components/CommandPalette'
import { InlineCodeText } from '../components/InlineCodeText'
import { ResizeHandle } from '../components/ResizeHandle'
import { Tabs, type TabItem } from '../components/Tabs'
import { ACTIVITY_TAB_ID, AgentDock, DOCK } from '../features/agents/AgentDock'
import { TerminalLaunchDialog } from '../features/agents/TerminalLaunchDialog'
import { useProjectTerminals } from '../features/agents/useProjectTerminals'
import { announcement } from '../features/board/announce'
import { Board } from '../features/board/Board'
import { useAgentSummaries } from '../features/board/useAgentSummaries'
import { useWorkflowCards } from '../features/board/useWorkflowCards'
import { BranchMenu } from '../features/git/BranchMenu'
import { ChangesPanel, TicketChanges } from '../features/git/ChangesPanel'
import { useGitStatus } from '../features/git/useGitStatus'
import { JiraView, useJiraConnection } from '../features/jira/JiraView'
import { SetupNotice } from '../features/onboarding/SetupNotice'
import { SettingsView, type SettingsSection } from '../features/settings/SettingsView'
import { TicketPanel } from '../features/tickets/TicketPanel'
import { useTickets } from '../features/tickets/useTickets'
import { UsageView } from '../features/usage/UsageView'
import { StartTicketModal } from '../features/workflow/StartTicketModal'
import { apiErrorMessage } from '../lib/api'
import type { ConnectionStatus, Realtime, SystemStatus } from '../lib/realtime'
import { isTerminalActive, type StartTerminalRequest, type TerminalDescriptor } from '../lib/terminals'
import { applyTheme, loadTheme, subscribeSystemTheme, type Theme } from '../lib/theme'
import type { Project } from '../lib/types'
import { dragTicket, type Column, type StartTicketBody, type Workflow } from '../lib/workflow'

export const PANEL = { min: 360, max: 760, initial: 480 } as const
export const RIGHT_PANEL_OPEN_KEY = 'kanbanshift.rightPanelOpen'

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

export type View = 'board' | 'jira' | 'usage' | 'settings'
type BoardFilter = 'all' | 'needsAttention' | 'running' | 'blocked'

const TOP_NAV: { id: View; label: string; icon: LucideIcon }[] = [
  { id: 'board', label: 'Board', icon: KanbanSquare },
  { id: 'jira', label: 'Jira', icon: Ticket },
  { id: 'usage', label: 'Usage', icon: BarChart3 },
]

const SETTINGS_NAV: { id: View; label: string; icon: LucideIcon } = {
  id: 'settings',
  label: 'Settings',
  icon: Settings,
}

const ALL_NAV: { id: View; label: string; icon: LucideIcon }[] = [...TOP_NAV, SETTINGS_NAV]

const NEXT_THEME: Record<Theme, { next: Theme; label: string; icon: LucideIcon }> = {
  light: { next: 'dark', label: 'Switch to dark theme', icon: Sun },
  dark: { next: 'system', label: 'Use system theme', icon: Moon },
  system: { next: 'light', label: 'Switch to light theme', icon: Monitor },
}

const FILTER_OPTIONS: { id: BoardFilter; label: string }[] = [
  { id: 'all', label: 'All tickets' },
  { id: 'needsAttention', label: 'Needs attention' },
  { id: 'running', label: 'Running' },
  { id: 'blocked', label: 'Blocked' },
]

interface Props {
  connection: ConnectionStatus
  system: SystemStatus | null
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

/** Board view: Board or Changes above the bottom terminal dock; right panel holds ticket Overview only. */
type MainTab = 'board' | 'changes'

export function AppShell({
  connection,
  system,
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
  const [panelWidth, setPanelWidth] = useState<number>(PANEL.initial)
  const [dockHeight, setDockHeight] = useState<number>(DOCK.initial)
  const [dockCollapsed, setDockCollapsed] = useState<boolean>(false)
  const [theme, setTheme] = useState<Theme>(loadTheme)
  const [mainTab, setMainTab] = useState<MainTab>('board')
  const [boardQuery, setBoardQuery] = useState('')
  const [boardFilter, setBoardFilter] = useState<BoardFilter>('all')
  const [focusedColumn, setFocusedColumn] = useState<Column | null>(null)
  const [filterMenuOpen, setFilterMenuOpen] = useState(false)
  const [startModalRequest, setStartModalRequest] = useState<{
    ticketId: string
    targetColumn?: Column
    defaultOpenTerminal: boolean
  } | null>(null)
  const [workflowRefreshKey, setWorkflowRefreshKey] = useState(0)
  const [launchDialogTicketId, setLaunchDialogTicketId] = useState<string | null>(null)

  const filterMenuRef = useRef<HTMLDivElement>(null)
  const filterTriggerRef = useRef<HTMLButtonElement>(null)

  const projectId = currentProject?.id ?? null
  const git = useGitStatus(projectId, realtime)
  const board = useTickets(projectId, realtime)
  const workflows = useWorkflowCards(projectId, realtime, workflowRefreshKey)
  const agentSummaries = useAgentSummaries(projectId, realtime)
  const terminals = useProjectTerminals(projectId, board.tickets, realtime)
  const jira = useJiraConnection(realtime)
  const jiraConnected = jira.connection?.status === 'connected' && Boolean(jira.connection.cloudId)
  const jiraLoaded = jira.connection !== null || jira.error !== null
  const jiraDisconnected = jiraLoaded && !jiraConnected
  const isBoardView = view === 'board'

  const setRightPanelOpen = useCallback((open: boolean) => {
    setPanelOpen(open)
    savePanelOpen(open)
  }, [])

  const [boardError, setBoardError] = useState<string | null>(null)
  const [announced, setAnnounced] = useState('')
  const previousCards = useRef(workflows)

  useEffect(() => {
    const text = announcement(previousCards.current, workflows, board.tickets)
    previousCards.current = workflows

    if (text) {
      setAnnounced(text)
    }
  }, [workflows, board.tickets])

  useEffect(() => {
    if (!filterMenuOpen) {
      return undefined
    }

    const onMouseDown = (e: MouseEvent) => {
      if (!filterMenuRef.current?.contains(e.target as Node)) {
        setFilterMenuOpen(false)
      }
    }

    window.addEventListener('mousedown', onMouseDown)
    return () => window.removeEventListener('mousedown', onMouseDown)
  }, [filterMenuOpen])

  const [selection, setSelection] = useState<{ projectId: string; ticketId: string } | null>(null)
  const selectedTicketId = selection && selection.projectId === projectId ? selection.ticketId : null
  const selectedWorkflow = selectedTicketId ? workflows.get(selectedTicketId) : undefined
  const ticketBranch = selectedWorkflow?.column !== 'backlog' ? selectedWorkflow?.branch : null
  const importedKeys = useMemo(() => new Set(board.tickets.map((t) => t.issueKey)), [board.tickets])

  const selectedTicket = selectedTicketId ? board.tickets.find((t) => t.id === selectedTicketId) : undefined
  const selectedTicketTerminal = selectedTicketId ? (terminals.findTicketTerminal(selectedTicketId) ?? null) : null
  const startModalTicket = startModalRequest ? board.tickets.find((t) => t.id === startModalRequest.ticketId) : undefined
  const launchTicket = launchDialogTicketId ? board.tickets.find((t) => t.id === launchDialogTicketId) : undefined
  const launchWorkflow = launchDialogTicketId ? workflows.get(launchDialogTicketId) : undefined

  const attentionCount = useMemo(() => {
    let count = 0

    for (const ticket of board.tickets) {
      const substate = workflows.get(ticket.id)?.substate ?? ticket.substate
      const summary = agentSummaries.get(ticket.id)

      if (substate === 'awaitingUser' || substate === 'blocked' || substate === 'interrupted' || summary?.needsUser || summary?.status === 'needs_user') {
        count += 1
      }
    }

    return count
  }, [board.tickets, workflows, agentSummaries])

  const filteredTickets = useMemo(() => {
    const q = boardQuery.trim().toLowerCase()
    return board.tickets.filter((t) => {
      if (q.length > 0 && !`${t.issueKey} ${t.title}`.toLowerCase().includes(q)) {
        return false
      }

      if (boardFilter === 'all') {
        return true
      }

      const substate = workflows.get(t.id)?.substate ?? t.substate
      const summary = agentSummaries.get(t.id)

      if (boardFilter === 'needsAttention') {
        return substate === 'awaitingUser' || substate === 'blocked' || substate === 'interrupted' || Boolean(summary?.needsUser || summary?.status === 'needs_user')
      }

      if (boardFilter === 'running') {
        return substate === 'running' || summary?.status === 'running'
      }

      return substate === 'blocked'
    })
  }, [board.tickets, boardQuery, boardFilter, workflows, agentSummaries])

  const projectChangesBadge = !ticketBranch && git.status && git.status.files.length > 0 ? new Set(git.status.files.map((f) => f.path)).size : undefined

  const mainTabItems = useMemo<readonly [TabItem<MainTab>, TabItem<MainTab>]>(
    () => [
      { id: 'board', label: 'Board' },
      { id: 'changes', label: 'Changes', badge: projectChangesBadge },
    ],
    [projectChangesBadge],
  )

  const openSettingsSection = useCallback((section: SettingsSection, focusProjects = false) => {
    setView('settings')
    setSettingsSection(section)

    if (focusProjects) {
      setFocusProjectsToken((n) => n + 1)
    }
  }, [])

  const goHome = useCallback(() => {
    setView('board')
    setMainTab('board')
  }, [])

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

  const isBacklogTicket = useCallback(
    (ticketId: string): boolean => {
      const column = workflows.get(ticketId)?.column ?? board.tickets.find((t) => t.id === ticketId)?.column ?? 'backlog'
      return column === 'backlog'
    },
    [workflows, board.tickets],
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

  const selectTicket = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      setRightPanelOpen(true)

      const existingTerminal = terminals.findTicketTerminal(ticketId)

      if (existingTerminal) {
        setDockCollapsed(false)
        terminals.focusTab(existingTerminal.terminalId)
      }
    },
    [projectId, setRightPanelOpen, terminals],
  )

  const openTicketTerminal = useCallback(
    (ticketId: string) => {
      if (!projectId) {
        return
      }

      if (isBacklogTicket(ticketId)) {
        openSetupModal(ticketId, { targetColumn: 'explain', defaultOpenTerminal: true })
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })
      setRightPanelOpen(true)

      const existingTerminal = terminals.findTicketTerminal(ticketId)

      if (existingTerminal && isTerminalActive(existingTerminal.status)) {
        setDockCollapsed(false)
        terminals.focusTab(existingTerminal.terminalId)
        return
      }

      setLaunchDialogTicketId(ticketId)
    },
    [projectId, isBacklogTicket, openSetupModal, setRightPanelOpen, terminals],
  )

  const handleTicketStarted = useCallback(
    (ticketId: string, _workflow: Workflow, startedWith: StartTicketBody) => {
      if (!projectId) {
        return
      }

      setStartModalRequest(null)
      setSelection({ projectId, ticketId })
      setRightPanelOpen(true)
      setWorkflowRefreshKey((n) => n + 1)
      board.refresh()
      setDockCollapsed(false)

      if (startedWith.openTerminal && (startedWith.codeProvider === 'claudeCode' || startedWith.codeProvider === 'codex')) {
        const permissionMode = startedWith.codeProvider === 'claudeCode' ? 'acceptEdits' : 'default'
        void terminals
          .openNewTerminal(ticketId, {
            provider: startedWith.codeProvider,
            profileId: startedWith.codeProfileId,
            model: startedWith.codeModel,
            effort: startedWith.codeEffort,
            permissionMode,
            role: 'code',
          })
          .catch((e: unknown) => {
            setBoardError(apiErrorMessage(e, 'Could not launch the interactive terminal.'))
            const existingTerminal = terminals.findTicketTerminal(ticketId)
            terminals.focusTab(existingTerminal ? existingTerminal.terminalId : ACTIVITY_TAB_ID)
          })
        return
      }

      const existingTerminal = terminals.findTicketTerminal(ticketId)
      terminals.focusTab(existingTerminal ? existingTerminal.terminalId : ACTIVITY_TAB_ID)
    },
    [projectId, setRightPanelOpen, board, terminals],
  )

  const handleResumeSessionInTerminal = useCallback(
    async (ticketId: string, request: StartTerminalRequest) => {
      await terminals.openNewTerminal(ticketId, request)
      setDockCollapsed(false)
    },
    [terminals],
  )

  const handleLaunchTerminal = useCallback(
    async (ticketId: string, request: StartTerminalRequest) => {
      await terminals.openNewTerminal(ticketId, request)
      setDockCollapsed(false)
    },
    [terminals],
  )

  const handleHandBackTerminal = useCallback(
    async (terminalId: string) => {
      await terminals.handBack(terminalId)
    },
    [terminals],
  )

  const handleStopTerminal = useCallback(
    (terminalId: string) => {
      void terminals.stop(terminalId).catch((e: unknown) => {
        setBoardError(apiErrorMessage(e, 'Could not stop the terminal.'))
      })
    },
    [terminals],
  )

  const handleRestartTerminal = useCallback(
    (terminal: TerminalDescriptor) => {
      void terminals.restartTerminal(terminal).catch((e: unknown) => {
        setBoardError(apiErrorMessage(e, 'Could not restart the terminal.'))
      })
    },
    [terminals],
  )

  // Drag-and-drop and "Move to…" both go through the workflow engine; Backlog cards must complete setup in StartTicketModal first.
  const moveTicket = useCallback(
    (ticketId: string, target: Column) => {
      if (isBacklogTicket(ticketId)) {
        openSetupModal(ticketId, { targetColumn: target, defaultOpenTerminal: true })
        return
      }

      setBoardError(null)
      dragTicket(ticketId, target).catch((e: unknown) => setBoardError(apiErrorMessage(e, 'Could not move the ticket.')))
    },
    [isBacklogTicket, openSetupModal],
  )

  useEffect(() => {
    applyTheme(theme)

    if (theme !== 'system') {
      return undefined
    }

    return subscribeSystemTheme(() => {
      applyTheme('system')
    })
  }, [theme])

  const [paletteOpen, setPaletteOpen] = useState(false)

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

  const commands = useMemo<Command[]>(() => {
    const list: Command[] = ALL_NAV.map((n) => ({
      id: `nav-${n.id}`,
      label: `Go to ${n.label}`,
      icon: n.icon,
      run: () => setView(n.id),
    }))

    list.push(
      { id: 'settings-general', label: 'Settings: General', hint: 'Settings', icon: SlidersHorizontal, run: () => openSettingsSection('general') },
      { id: 'settings-projects', label: 'Manage projects', hint: 'Settings · General', icon: FolderGit2, run: () => openSettingsSection('general', true) },
      { id: 'settings-providers', label: 'Settings: Providers', hint: 'Settings', icon: Bot, run: () => openSettingsSection('providers') },
      { id: 'settings-jira', label: 'Settings: Jira', hint: 'Settings', icon: Plug, run: () => openSettingsSection('jira') },
      { id: 'settings-global', label: 'Settings: Global defaults', hint: 'Settings', icon: Globe, run: () => openSettingsSection('global') },
      { id: 'settings-verification', label: 'Settings: Verification', hint: 'Settings · Project', icon: CheckCircle2, run: () => openSettingsSection('verification') },
      { id: 'settings-permissions', label: 'Settings: Permissions', hint: 'Settings · Project', icon: ShieldCheck, run: () => openSettingsSection('permissions') },
      { id: 'settings-memory', label: 'Settings: Memory', hint: 'Settings · Project', icon: BookOpen, run: () => openSettingsSection('memory') },
      { id: 'settings-automation', label: 'Settings: Automation', hint: 'Settings · Project', icon: Blocks, run: () => openSettingsSection('automation') },
      { id: 'settings-diagnostics', label: 'Settings: Diagnostics', hint: 'Settings', icon: Activity, run: () => openSettingsSection('diagnostics') },
    )

    if (theme !== 'light') {
      list.push({ id: 'theme-light', label: 'Switch to light theme', icon: Sun, run: () => setTheme('light') })
    }

    if (theme !== 'dark') {
      list.push({ id: 'theme-dark', label: 'Switch to dark theme', icon: Moon, run: () => setTheme('dark') })
    }

    if (theme !== 'system') {
      list.push({ id: 'theme-system', label: 'Use system theme', icon: Monitor, run: () => setTheme('system') })
    }

    if (isBoardView) {
      list.push({
        id: 'panel',
        label: panelOpen ? 'Hide side panel' : 'Show side panel',
        icon: panelOpen ? PanelRightClose : PanelRightOpen,
        run: () => setRightPanelOpen(!panelOpen),
      })
    }

    list.push({
      id: 'changes',
      label: 'Show changes',
      icon: GitCompare,
      run: () => {
        setView('board')
        setMainTab('changes')
      },
    })

    if (selectedTicketId) {
      list.push({ id: 'overview', label: 'Open overview of selected ticket', icon: WorkflowIcon, run: () => selectTicket(selectedTicketId) })
      list.push({ id: 'terminal', label: 'Open terminal for selected ticket', icon: Terminal, run: () => openTicketTerminal(selectedTicketId) })
    }

    for (const t of board.tickets) {
      list.push({
        id: `ticket-${t.id}`,
        label: `${t.issueKey} ${t.title}`,
        hint: 'Ticket',
        icon: Ticket,
        run: () => {
          setView('board')
          selectTicket(t.id)
        },
      })
    }

    return list
  }, [theme, isBoardView, panelOpen, selectedTicketId, board.tickets, openSettingsSection, selectTicket, openTicketTerminal, setRightPanelOpen])

  const current = ALL_NAV.find((n) => n.id === view) ?? TOP_NAV[0]!
  const themeAction = NEXT_THEME[theme]
  const ThemeIcon = themeAction.icon
  const activeFilterCount = (boardFilter !== 'all' ? 1 : 0) + (focusedColumn !== null ? 1 : 0)

  const renderChangesView = () => {
    if (!currentProject) {
      return (
        <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground">
          <h2 className="font-serif text-[24px] font-medium leading-tight text-foreground">No project selected</h2>
          <p className="max-w-xs text-[13px]">Add a local Git repository to inspect diffs and working tree changes.</p>
          {onAddProject && (
            <Button variant="primary" onClick={onAddProject} className="mt-1">
              Add project
            </Button>
          )}
        </div>
      )
    }

    return selectedTicketId && ticketBranch ? (
      <TicketChanges
        key={selectedTicketId}
        projectId={currentProject.id}
        ticketId={selectedTicketId}
        branch={ticketBranch}
        running={selectedWorkflow?.substate === 'running'}
      />
    ) : (
      <ChangesPanel key={currentProject.id} projectId={currentProject.id} git={git} />
    )
  }

  return (
    <>
      <CommandPalette open={paletteOpen} commands={commands} onClose={() => setPaletteOpen(false)} />
      {currentProject && startModalRequest && startModalTicket && (
        <StartTicketModal
          open
          projectId={currentProject.id}
          ticketId={startModalTicket.id}
          ticketKey={startModalTicket.issueKey}
          ticketTitle={startModalTicket.title}
          jiraConnected={jiraConnected}
          targetColumn={startModalRequest.targetColumn}
          defaultOpenTerminal={startModalRequest.defaultOpenTerminal}
          onClose={() => setStartModalRequest(null)}
          onTicketRefreshed={board.refresh}
          onStarted={(wf, body) => handleTicketStarted(startModalTicket.id, wf, body)}
        />
      )}
      {launchTicket && (
        <TerminalLaunchDialog
          open
          ticketKey={launchTicket.issueKey}
          defaultProvider={launchWorkflow?.codeProvider ?? null}
          onCancel={() => setLaunchDialogTicketId(null)}
          onLaunch={(req) => handleLaunchTerminal(launchTicket.id, req)}
        />
      )}
      <p role="status" aria-label="Ticket updates" className="sr-only">
        {announced}
      </p>
      <div className="grid h-full grid-cols-[minmax(0,1fr)] grid-rows-[var(--layout-topbar)_minmax(0,1fr)]">
        {/* Top bar (52px) */}
        <header aria-label="Top bar" className="flex items-center gap-3 border-b border-border bg-surface px-4">
          <button
            type="button"
            onClick={goHome}
            title="Back to the board"
            className="flex shrink-0 cursor-pointer items-center gap-3 rounded-pill focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
          >
            <img src="/favicon.svg" alt="" className="size-5 shrink-0" />
            <span className="font-serif text-[17px] font-medium text-foreground">KanbanShift</span>
          </button>
          <span className="text-muted-foreground" aria-hidden="true">
            /
          </span>

          <label htmlFor="project-select" className="sr-only">
            Project
          </label>
          <select
            id="project-select"
            value={currentProject?.id ?? ''}
            onChange={(e) => {
              if (e.target.value === '__manage') {
                openSettingsSection('general', true)
              } else if (e.target.value === '__add') {
                onAddProject?.()
              } else if (e.target.value) {
                onSelectProject?.(e.target.value)
              }
            }}
            className="h-9 max-w-[240px] cursor-pointer rounded-full border border-input bg-card px-3.5 text-[13px] text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted"
          >
            {projects.length === 0 && <option value="">No project selected</option>}
            {projects.map((p) => (
              <option key={p.id} value={p.id}>
                {p.name}
              </option>
            ))}
            <option value="__manage">Manage projects…</option>
            {onAddProject && <option value="__add">+ Add project…</option>}
          </select>

          {currentProject && <BranchMenu projectId={currentProject.id} git={git} />}

          <div className="ml-auto flex items-center gap-1.5">
            <button
              type="button"
              onClick={() => setPaletteOpen(true)}
              aria-label="Open command palette (Ctrl+K)"
              title="Search or run command (Ctrl+K)"
              className="inline-flex h-9 cursor-pointer items-center gap-2 rounded-full border border-input bg-card px-3 text-[13px] text-muted-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
            >
              <Search aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="hidden sm:inline">Search…</span>
              <kbd className="rounded-pill border border-border bg-muted px-1.5 py-0.5 font-mono text-[12px] text-muted-foreground">Ctrl+K</kbd>
            </button>
            <ConnectionIndicator status={connection} />
            <Button variant="icon" aria-label={themeAction.label} onClick={() => setTheme(themeAction.next)}>
              <ThemeIcon aria-hidden="true" className="size-4" />
            </Button>
            {isBoardView && (
              <Button
                variant="icon"
                aria-label={panelOpen ? 'Close right panel' : 'Open right panel'}
                onClick={() => setRightPanelOpen(!panelOpen)}
              >
                {panelOpen ? <PanelRightClose aria-hidden="true" className="size-4" /> : <PanelRightOpen aria-hidden="true" className="size-4" />}
              </Button>
            )}
            {onLogout && (
              <Button variant="icon" aria-label="Sign out" onClick={onLogout}>
                <LogOut aria-hidden="true" className="size-4" />
              </Button>
            )}
          </div>
        </header>

        <div className="flex min-h-0">
          {/* Fixed 64px left icon rail: Board, Jira, Usage, spacer, Settings */}
          <nav
            aria-label="Main"
            className="flex w-[var(--layout-rail)] shrink-0 flex-col items-stretch gap-1 border-r border-border bg-surface px-1.5 py-2.5"
          >
            {TOP_NAV.map(({ id, label, icon: Icon }) => {
              const active = view === id
              const showBadge = id === 'board' && attentionCount > 0

              return (
                <button
                  key={id}
                  type="button"
                  onClick={() => setView(id)}
                  aria-current={active ? 'page' : undefined}
                  aria-label={showBadge ? `${label} (${attentionCount} needing attention)` : undefined}
                  className={`relative flex cursor-pointer flex-col items-center gap-0.5 rounded-[12px] py-2 text-[12px] leading-tight transition-colors duration-150 ease-out ${
                    active ? 'bg-muted font-semibold text-foreground' : 'font-medium text-muted-foreground hover:bg-muted/70 hover:text-foreground'
                  }`}
                >
                  <Icon aria-hidden="true" className={`size-5 shrink-0 ${active ? 'text-primary' : ''}`} />
                  <span>{label}</span>
                  {showBadge && (
                    <span
                      aria-hidden="true"
                      data-testid="board-attention-badge"
                      className="absolute right-1.5 top-1 flex h-4 min-w-4 items-center justify-center rounded-pill bg-warning px-1 font-mono text-[12px] font-semibold leading-none text-primary-foreground"
                    >
                      {attentionCount}
                    </span>
                  )}
                </button>
              )
            })}

            <div className="flex-1" />

            <button
              type="button"
              onClick={() => setView(SETTINGS_NAV.id)}
              aria-current={view === SETTINGS_NAV.id ? 'page' : undefined}
              className={`relative flex cursor-pointer flex-col items-center gap-0.5 rounded-[12px] py-2 text-[12px] leading-tight transition-colors duration-150 ease-out ${
                view === SETTINGS_NAV.id
                  ? 'bg-muted font-semibold text-foreground'
                  : 'font-medium text-muted-foreground hover:bg-muted/70 hover:text-foreground'
              }`}
            >
              <SETTINGS_NAV.icon aria-hidden="true" className={`size-5 shrink-0 ${view === SETTINGS_NAV.id ? 'text-primary' : ''}`} />
              <span>{SETTINGS_NAV.label}</span>
            </button>
          </nav>

          {/* Main */}
          <main className="flex min-h-0 min-w-0 flex-1 flex-col" aria-label={current.label}>
            <SetupNotice realtime={realtime} onOpenProviders={openProvidersSettings} onOpenJira={openJiraSettings} />
            <div className="min-h-0 flex-1">
              {view === 'board' ? (
                <div className="flex h-full min-h-0 flex-col">
                  {/* Board toolbar: Board · Changes tabs, Search board… pill, Filter button */}
                  <div className="flex h-12 shrink-0 items-center gap-2.5 border-b border-border bg-surface px-4">
                    <Tabs label="Board view" idPrefix="main" items={mainTabItems} value={mainTab} onChange={setMainTab} className="border-b-0" />

                    <label className="ml-2 flex h-8 w-56 items-center gap-1.5 rounded-pill border border-input bg-card px-2.5 text-muted-foreground focus-within:ring-2 focus-within:ring-ring/40">
                      <Search aria-hidden="true" className="size-3.5 shrink-0" />
                      <input
                        type="search"
                        value={boardQuery}
                        onChange={(e) => {
                          setBoardQuery(e.target.value)

                          if (mainTab !== 'board') {
                            setMainTab('board')
                          }
                        }}
                        placeholder="Search board…"
                        aria-label="Search board"
                        className="w-full min-w-0 border-0 bg-transparent text-[13px] text-foreground placeholder:text-muted-foreground focus:outline-none"
                      />
                      {boardQuery.length > 0 && (
                        <button
                          type="button"
                          aria-label="Clear board search"
                          onClick={() => setBoardQuery('')}
                          className="inline-flex size-4 shrink-0 cursor-pointer items-center justify-center rounded-pill text-muted-foreground hover:text-foreground"
                        >
                          <X aria-hidden="true" className="size-3" />
                        </button>
                      )}
                    </label>

                    <div ref={filterMenuRef} className="relative">
                      <Button
                        ref={filterTriggerRef}
                        variant="secondary"
                        aria-haspopup="menu"
                        aria-expanded={filterMenuOpen}
                        onClick={() => setFilterMenuOpen((o) => !o)}
                        className="h-8 px-3 text-[13px]"
                      >
                        <Filter aria-hidden="true" className="size-3.5" />
                        <span>Filter</span>
                        {activeFilterCount > 0 && (
                          <span className="rounded-pill bg-primary px-1.5 font-mono text-[12px] text-primary-foreground">
                            {activeFilterCount}
                          </span>
                        )}
                      </Button>

                      {filterMenuOpen && (
                        <div
                          role="menu"
                          aria-label="Board filters"
                          onKeyDown={(e) => {
                            if (e.key === 'Escape') {
                              setFilterMenuOpen(false)
                              filterTriggerRef.current?.focus()
                            }
                          }}
                          className="absolute left-0 z-30 mt-1.5 w-48 rounded-card border border-border bg-card p-1.5 shadow-card-drag"
                        >
                          {FILTER_OPTIONS.map((opt) => (
                            <button
                              key={opt.id}
                              type="button"
                              role="menuitemradio"
                              aria-checked={boardFilter === opt.id}
                              onClick={() => {
                                setBoardFilter(opt.id)
                                setFilterMenuOpen(false)
                                setMainTab('board')
                              }}
                              className={`flex w-full cursor-pointer items-center justify-between rounded-input px-2.5 py-1.5 text-left text-[13px] transition-colors duration-150 hover:bg-muted ${
                                boardFilter === opt.id ? 'bg-muted font-semibold text-foreground' : 'text-foreground'
                              }`}
                            >
                              <span>{opt.label}</span>
                            </button>
                          ))}
                          {activeFilterCount > 0 && (
                            <div className="mt-1 border-t border-border pt-1">
                              <button
                                type="button"
                                role="menuitem"
                                onClick={() => {
                                  setBoardFilter('all')
                                  setFocusedColumn(null)
                                  setFilterMenuOpen(false)
                                }}
                                className="flex w-full cursor-pointer items-center rounded-input px-2.5 py-1.5 text-left text-[12.5px] text-muted-foreground hover:bg-muted hover:text-foreground"
                              >
                                Reset filters
                              </button>
                            </div>
                          )}
                        </div>
                      )}
                    </div>

                    {selectedTicket && mainTab === 'changes' && (
                      <span className="ml-auto truncate font-mono text-[12.5px] text-muted-foreground" title={selectedTicket.title}>
                        {selectedTicket.issueKey}
                      </span>
                    )}
                  </div>
                  {/* Workarea: Board/Changes canvas above the resizable/collapsible terminal dock */}
                  <div className="flex min-h-0 flex-1 flex-col">
                    {mainTab === 'board' ? (
                      <div className="flex min-h-0 flex-1 flex-col">
                        {boardError && (
                          <p role="alert" className="flex items-center gap-2 border-b border-border px-4 py-2 text-[13px] text-danger">
                            <span>
                              <InlineCodeText text={boardError} />
                            </span>
                            <button
                              type="button"
                              onClick={() => setBoardError(null)}
                              className="ml-auto cursor-pointer text-muted-foreground hover:text-foreground"
                            >
                              Dismiss
                            </button>
                          </p>
                        )}
                        <div className="min-h-0 flex-1">
                          <Board
                            tickets={filteredTickets}
                            workflows={workflows}
                            agentSummaries={agentSummaries}
                            selectedId={selectedTicketId}
                            onSelect={selectTicket}
                            onOpenTerminal={openTicketTerminal}
                            onMove={moveTicket}
                            jiraConnected={jiraConnected}
                            onLoadFromJira={openJiraBoardSource}
                            onConnectJira={jiraDisconnected ? openJiraSettings : undefined}
                            focusedColumn={focusedColumn}
                            onFocusColumn={setFocusedColumn}
                          />
                        </div>
                      </div>
                    ) : (
                      <div className="flex min-h-0 flex-1 flex-col">{renderChangesView()}</div>
                    )}

                    <AgentDock
                      terminals={terminals.terminals}
                      activeTab={terminals.activeTab}
                      onSelectTab={terminals.focusTab}
                      collapsed={dockCollapsed}
                      onCollapsedChange={setDockCollapsed}
                      height={dockHeight}
                      onHeightChange={setDockHeight}
                      activities={terminals.activities}
                      realtime={realtime}
                      projectId={projectId}
                      selectedTicketId={selectedTicketId}
                      selectedTicketKey={selectedTicket?.issueKey ?? null}
                      workflows={workflows}
                      agentSummaries={agentSummaries}
                      focusRequest={terminals.focusRequest}
                      onSelectTicket={selectTicket}
                      onOpenTerminalForSelected={() => {
                        if (selectedTicketId) {
                          openTicketTerminal(selectedTicketId)
                        }
                      }}
                      onResumeSessionInTerminal={handleResumeSessionInTerminal}
                      onRestartTerminal={handleRestartTerminal}
                      onTerminalInput={terminals.sendInput}
                      onTerminalResize={terminals.resize}
                      onHandBack={(id) => void handleHandBackTerminal(id)}
                      onStopTerminal={handleStopTerminal}
                      onDismissTerminal={terminals.dismiss}
                    />
                  </div>
                </div>
              ) : view === 'jira' ? (
                <JiraView
                  project={currentProject}
                  realtime={realtime}
                  importedKeys={importedKeys}
                  onOpenTicket={selectTicket}
                  focusBoardSourceToken={focusBoardSourceToken}
                  onOpenJiraSettings={openJiraSettings}
                />
              ) : view === 'usage' ? (
                <UsageView realtime={realtime} onOpenTicket={selectTicket} />
              ) : (
                <SettingsView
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
              )}
            </div>
          </main>

          {/* Right panel (Board view only) */}
          {isBoardView && panelOpen && (
            <>
              <ResizeHandle label="Resize right panel" value={panelWidth} min={PANEL.min} max={PANEL.max} onChange={setPanelWidth} />
              <aside
                aria-label="Ticket panel"
                ref={(el) => {
                  // Width via CSSOM (allowed by CSP style-src 'self'; inline style attributes are not needed).
                  if (el) {
                    el.style.width = `${panelWidth}px`
                  }
                }}
                className="flex min-h-0 shrink-0 flex-col border-l border-border bg-surface"
              >
                {currentProject && selectedTicketId ? (
                  <TicketPanel
                    key={selectedTicketId}
                    ticketId={selectedTicketId}
                    projectId={currentProject.id}
                    realtime={realtime}
                    jiraConnected={jiraConnected}
                    workflowRefreshKey={workflowRefreshKey}
                    onRemoved={() => setSelection(null)}
                    onTicketRefreshed={board.refresh}
                    onRequestStart={() => openSetupModal(selectedTicketId, { targetColumn: 'explain', defaultOpenTerminal: true })}
                    activeTerminal={selectedTicketTerminal}
                    onOpenTerminal={() => openTicketTerminal(selectedTicketId)}
                    onResumeSessionInTerminal={(req) => handleResumeSessionInTerminal(selectedTicketId, req)}
                    onHandBackTerminal={handleHandBackTerminal}
                  />
                ) : (
                  <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground">
                    <p className="max-w-xs text-[14px]">Select a ticket to see its overview.</p>
                  </div>
                )}
              </aside>
            </>
          )}
        </div>
      </div>
    </>
  )
}

function ConnectionIndicator({ status }: { status: ConnectionStatus }) {
  const ok = status === 'connected'
  const text = {
    connected: 'Connected',
    connecting: 'Connecting…',
    reconnecting: 'Reconnecting…',
    disconnected: 'Disconnected',
    unauthorized: 'Signed out',
  }[status]

  if (ok) {
    return (
      <span
        role="status"
        aria-label="Connection"
        title={text}
        className="inline-flex h-8 items-center justify-center rounded-pill px-2 text-[13px] text-muted-foreground"
      >
        <span aria-hidden="true" className="size-2.5 rounded-full bg-success" />
        <span className="sr-only">{text}</span>
      </span>
    )
  }

  return (
    <span
      role="status"
      aria-label="Connection"
      title={text}
      className="inline-flex h-8 items-center gap-1.5 rounded-pill border border-border bg-muted px-2.5 text-[13px] font-medium text-foreground"
    >
      <WifiOff aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
      <span>{text}</span>
    </span>
  )
}
