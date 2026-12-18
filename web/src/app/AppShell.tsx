import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Activity,
  Blocks,
  BookOpen,
  Bot,
  CheckCircle2,
  ChevronsLeft,
  ChevronsRight,
  FolderGit2,
  GitCompare,
  Globe,
  KanbanSquare,
  LogOut,
  MessageSquare,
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
  Ticket,
  WifiOff,
  Workflow as WorkflowIcon,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../components/Button'
import { CommandPalette, type Command } from '../components/CommandPalette'
import { InlineCodeText } from '../components/InlineCodeText'
import { ResizeHandle } from '../components/ResizeHandle'
import { Tabs, type TabItem } from '../components/Tabs'
import { announcement } from '../features/board/announce'
import { Board } from '../features/board/Board'
import { useWorkflowCards } from '../features/board/useWorkflowCards'
import { ChatPanel } from '../features/chat/ChatPanel'
import { BranchMenu } from '../features/git/BranchMenu'
import { ChangesPanel, TicketChanges } from '../features/git/ChangesPanel'
import { useGitStatus } from '../features/git/useGitStatus'
import { JiraView, useJiraConnection } from '../features/jira/JiraView'
import { SetupNotice } from '../features/onboarding/SetupNotice'
import { SettingsView, type SettingsSection } from '../features/settings/SettingsView'
import { TicketPanel, type TicketPanelTab } from '../features/tickets/TicketPanel'
import { useTickets } from '../features/tickets/useTickets'
import { apiErrorMessage } from '../lib/api'
import type { ConnectionStatus, Realtime, SystemStatus } from '../lib/realtime'
import { applyTheme, loadTheme, subscribeSystemTheme, type Theme } from '../lib/theme'
import type { Project } from '../lib/types'
import { dragTicket, type Column } from '../lib/workflow'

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

export type View = 'board' | 'jira' | 'settings'

const NAV: { id: View; label: string; icon: LucideIcon }[] = [
  { id: 'board', label: 'Board', icon: KanbanSquare },
  { id: 'jira', label: 'Jira', icon: Ticket },
  { id: 'settings', label: 'Settings', icon: Settings },
]

const NEXT_THEME: Record<Theme, { next: Theme; label: string; icon: LucideIcon }> = {
  light: { next: 'dark', label: 'Switch to dark theme', icon: Sun },
  dark: { next: 'system', label: 'Use system theme', icon: Moon },
  system: { next: 'light', label: 'Switch to light theme', icon: Monitor },
}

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

function isTyping(target: EventTarget | null) {
  const el = target as HTMLElement | null
  return !!el && (el.isContentEditable || ['INPUT', 'TEXTAREA', 'SELECT'].includes(el.tagName))
}

/** Board view: the board, or the selected ticket's Chat and Changes in the wide main area (the right panel shows Overview and Logs). */
type MainTab = 'board' | 'chat' | 'changes'

const isMainTab = (tab: TicketPanelTab): tab is MainTab => tab === 'chat' || tab === 'changes'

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
  const [collapsed, setCollapsed] = useState(false)
  const [panelOpen, setPanelOpen] = useState<boolean>(loadPanelOpen)
  const [panelWidth, setPanelWidth] = useState<number>(PANEL.initial)
  const [theme, setTheme] = useState<Theme>(loadTheme)
  const [mainTab, setMainTab] = useState<MainTab>('board')
  const [startRequest, setStartRequest] = useState<{ ticketId: string; nonce: number } | null>(null)
  const git = useGitStatus(currentProject?.id ?? null, realtime)
  const board = useTickets(currentProject?.id ?? null, realtime)
  const workflows = useWorkflowCards(currentProject?.id ?? null, realtime)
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

  const [selection, setSelection] = useState<{ projectId: string; ticketId: string } | null>(null)
  const selectedTicketId = selection && selection.projectId === currentProject?.id ? selection.ticketId : null
  const selectedWorkflow = selectedTicketId ? workflows.get(selectedTicketId) : undefined
  const ticketBranch = selectedWorkflow?.column !== 'backlog' ? selectedWorkflow?.branch : null
  const importedKeys = useMemo(() => new Set(board.tickets.map((t) => t.issueKey)), [board.tickets])

  const projectId = currentProject?.id ?? null
  const selectedTicket = selectedTicketId ? board.tickets.find((t) => t.id === selectedTicketId) : undefined
  const projectChangesBadge = !ticketBranch && git.status && git.status.files.length > 0 ? new Set(git.status.files.map((f) => f.path)).size : undefined

  const mainTabItems = useMemo<readonly [TabItem<MainTab>, TabItem<MainTab>, TabItem<MainTab>]>(
    () => [
      { id: 'board', label: 'Board' },
      { id: 'chat', label: 'Chat' },
      { id: 'changes', label: 'Changes', badge: projectChangesBadge },
    ],
    [projectChangesBadge],
  )

  const renderMainTab = () => {
    if (mainTab === 'changes') {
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

    if (!currentProject || !selectedTicketId) {
      return (
        <div className="flex flex-1 items-center justify-center p-6 text-center text-[14px] text-muted-foreground">
          Select a ticket on the Board to chat with its agent.
        </div>
      )
    }

    return <ChatPanel key={selectedTicketId} ticketId={selectedTicketId} projectId={currentProject.id} realtime={realtime ?? null} />
  }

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

  const openTicketTab = useCallback(
    (ticketId: string, tab: TicketPanelTab) => {
      if (!projectId) {
        return
      }

      setView('board')
      setSelection({ projectId, ticketId })

      if (isMainTab(tab)) {
        setMainTab(tab)
      }

      setRightPanelOpen(true)
    },
    [projectId, setRightPanelOpen],
  )

  const openTicket = useCallback((ticketId: string) => openTicketTab(ticketId, 'overview'), [openTicketTab])
  const openChat = useCallback((ticketId: string) => openTicketTab(ticketId, 'chat'), [openTicketTab])

  // Drag-and-drop and "Move to…" both go through the workflow engine; it refuses forward moves (Testing/Code Review are never skipped).
  const moveTicket = useCallback(
    (ticketId: string, target: Column) => {
      const from = workflows.get(ticketId)?.column ?? 'backlog'

      if (from === 'backlog') {
        // Starting needs the workspace and agent choices (BeforeTicketStart).
        openTicketTab(ticketId, 'overview')
        setStartRequest((prev) => ({ ticketId, nonce: (prev?.nonce ?? 0) + 1 }))
        return
      }

      setBoardError(null)
      dragTicket(ticketId, target).catch((e: unknown) => setBoardError(apiErrorMessage(e, 'Could not move the ticket.')))
    },
    [workflows, openTicketTab],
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
    const list: Command[] = NAV.map((n) => ({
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
      list.push({ id: 'overview', label: 'Open overview of selected ticket', icon: WorkflowIcon, run: () => openTicketTab(selectedTicketId, 'overview') })
      list.push({ id: 'chat', label: 'Open chat of selected ticket', icon: MessageSquare, run: () => openTicketTab(selectedTicketId, 'chat') })
    }

    for (const t of board.tickets) {
      list.push({
        id: `ticket-${t.id}`,
        label: `${t.issueKey} ${t.title}`,
        hint: 'Ticket',
        icon: Ticket,
        run: () => {
          setView('board')
          openTicket(t.id)
        },
      })
    }

    return list
  }, [theme, isBoardView, panelOpen, selectedTicketId, board.tickets, openSettingsSection, openTicketTab, openTicket, setRightPanelOpen])

  // UI guidelines: `[` collapses, `]` expands the sidebar.
  useEffect(() => {
    const onKey = (e: KeyboardEvent) => {
      if (e.ctrlKey || e.metaKey || e.altKey || isTyping(e.target)) {
        return
      }

      if (e.key === '[') {
        setCollapsed(true)
      } else if (e.key === ']') {
        setCollapsed(false)
      }
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const current = NAV.find((n) => n.id === view) ?? NAV[0]!
  const themeAction = NEXT_THEME[theme]
  const ThemeIcon = themeAction.icon

  return (
    <>
      <CommandPalette open={paletteOpen} commands={commands} onClose={() => setPaletteOpen(false)} />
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
          {/* Left sidebar: 3 items (Board, Jira, Settings) */}
          <nav
            aria-label="Main"
            className={`flex shrink-0 flex-col border-r border-border bg-surface py-3 transition-[width] duration-150 ease-out ${
              collapsed ? 'w-[var(--layout-sidebar-collapsed)]' : 'w-[var(--layout-sidebar)]'
            }`}
          >
            <ul className="flex flex-1 flex-col gap-1 px-2">
              {NAV.map(({ id, label, icon: Icon }) => {
                const active = view === id

                return (
                  <li key={id}>
                    <button
                      type="button"
                      onClick={() => setView(id)}
                      aria-current={active ? 'page' : undefined}
                      title={collapsed ? label : undefined}
                      aria-label={collapsed ? label : undefined}
                      className={`flex h-9 w-full cursor-pointer items-center gap-2.5 rounded-pill px-3 text-left text-[14px] transition-colors duration-150 ease-out ${
                        active ? 'bg-muted font-semibold text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
                      } ${collapsed ? 'justify-center px-0' : ''}`}
                    >
                      <Icon aria-hidden="true" className={`size-4 shrink-0 ${active ? 'text-primary' : ''}`} />
                      {!collapsed && <span className="truncate">{label}</span>}
                    </button>
                  </li>
                )
              })}
            </ul>
            <div className="flex justify-center px-2">
              <Button
                variant="icon"
                aria-label={collapsed ? 'Expand sidebar ( ] )' : 'Collapse sidebar ( [ )'}
                onClick={() => setCollapsed(!collapsed)}
              >
                {collapsed ? <ChevronsRight aria-hidden="true" className="size-4" /> : <ChevronsLeft aria-hidden="true" className="size-4" />}
              </Button>
            </div>
          </nav>

          {/* Main */}
          <main className="flex min-h-0 min-w-0 flex-1 flex-col" aria-label={current.label}>
            <SetupNotice realtime={realtime} onOpenProviders={openProvidersSettings} onOpenJira={openJiraSettings} />
            <div className="min-h-0 flex-1">
              {view === 'board' ? (
                <div className="flex h-full min-h-0 flex-col">
                  <div className="flex shrink-0 items-center gap-3 border-b border-border px-4">
                    <Tabs label="Board view" idPrefix="main" items={mainTabItems} value={mainTab} onChange={setMainTab} className="border-b-0" />
                    {selectedTicket && mainTab !== 'board' && (
                      <span className="truncate font-mono text-[12.5px] text-muted-foreground" title={selectedTicket.title}>
                        {selectedTicket.issueKey}
                      </span>
                    )}
                  </div>
                  {mainTab === 'board' ? (
                    <>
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
                          tickets={board.tickets}
                          workflows={workflows}
                          selectedId={selectedTicketId}
                          onSelect={openTicket}
                          onOpenChat={openChat}
                          onMove={moveTicket}
                          jiraConnected={jiraConnected}
                          onLoadFromJira={openJiraBoardSource}
                          onConnectJira={jiraDisconnected ? openJiraSettings : undefined}
                        />
                      </div>
                    </>
                  ) : (
                    <div className="flex min-h-0 flex-1 flex-col">{renderMainTab()}</div>
                  )}
                </div>
              ) : view === 'jira' ? (
                <JiraView
                  project={currentProject}
                  realtime={realtime}
                  importedKeys={importedKeys}
                  onOpenTicket={openTicket}
                  focusBoardSourceToken={focusBoardSourceToken}
                  onOpenJiraSettings={openJiraSettings}
                />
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
                    sideTabsOnly
                    onTabChange={(tab) => {
                      if (isMainTab(tab)) {
                        setMainTab(tab)
                      }
                    }}
                    initialStartOpen={startRequest?.ticketId === selectedTicketId}
                    startRequestKey={startRequest?.ticketId === selectedTicketId ? startRequest.nonce : 0}
                    onRemoved={() => setSelection(null)}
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
