import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  Activity,
  Blocks,
  BookOpen,
  ChevronsLeft,
  ChevronsRight,
  FolderGit2,
  GitCompare,
  KanbanSquare,
  LogOut,
  MessageSquare,
  Monitor,
  Moon,
  PanelRightClose,
  PanelRightOpen,
  Settings,
  Sun,
  Ticket,
  WifiOff,
  Workflow as WorkflowIcon,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../components/Button'
import { CommandPalette, type Command } from '../components/CommandPalette'
import { ResizeHandle } from '../components/ResizeHandle'
import { Tabs, type TabItem } from '../components/Tabs'
import { AutomationView } from '../features/automation/AutomationView'
import { announcement } from '../features/board/announce'
import { Board } from '../features/board/Board'
import { useWorkflowCards } from '../features/board/useWorkflowCards'
import { ChatPanel } from '../features/chat/ChatPanel'
import { BranchMenu } from '../features/git/BranchMenu'
import { ChangesPanel, TicketChanges } from '../features/git/ChangesPanel'
import { useGitStatus } from '../features/git/useGitStatus'
import { JiraView } from '../features/jira/JiraView'
import { MemoryView } from '../features/memory/MemoryView'
import { ProjectsView } from '../features/projects/ProjectsView'
import { SettingsView, type SettingsTab } from '../features/settings/SettingsView'
import { TicketPanel, type TicketPanelTab } from '../features/tickets/TicketPanel'
import { useTickets } from '../features/tickets/useTickets'
import { ApiError } from '../lib/api'
import type { ConnectionStatus, Realtime, SystemStatus } from '../lib/realtime'
import { applyTheme, loadTheme, subscribeSystemTheme, type Theme } from '../lib/theme'
import type { Project } from '../lib/types'
import { dragTicket, type Column } from '../lib/workflow'

export const PANEL = { min: 360, max: 760, initial: 480 } as const

type View = 'board' | 'tickets' | 'projects' | 'settings' | 'memory' | 'automation'

const NAV: { id: View; label: string; icon: LucideIcon }[] = [
  { id: 'board', label: 'Board', icon: KanbanSquare },
  { id: 'tickets', label: 'Jira tickets', icon: Ticket },
  { id: 'memory', label: 'Memory', icon: BookOpen },
  { id: 'automation', label: 'Automation', icon: Blocks },
  { id: 'projects', label: 'Projects', icon: FolderGit2 },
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

export function AppShell({
  connection,
  system,
  projects = [],
  currentProject = null,
  onSelectProject,
  onAddProject,
  onRemoveProject,
  onLogout,
  realtime = null,
}: Props) {
  const [view, setView] = useState<View>('board')
  const [settingsTab, setSettingsTab] = useState<SettingsTab>('providers')
  const [collapsed, setCollapsed] = useState(false)
  const [panelOpen, setPanelOpen] = useState(true)
  const [panelWidth, setPanelWidth] = useState<number>(PANEL.initial)
  const [theme, setTheme] = useState<Theme>(loadTheme)
  const [panelTab, setPanelTab] = useState<TicketPanelTab>('changes')
  const [startRequest, setStartRequest] = useState<{ ticketId: string; nonce: number } | null>(null)
  const git = useGitStatus(currentProject?.id ?? null, realtime)
  const board = useTickets(currentProject?.id ?? null, realtime)
  const workflows = useWorkflowCards(currentProject?.id ?? null, realtime)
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

  const openTicketTab = useCallback(
    (ticketId: string, tab: TicketPanelTab) => {
      if (!projectId) {
        return
      }

      setSelection({ projectId, ticketId })
      setPanelTab(tab)
      setPanelOpen(true)
    },
    [projectId],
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
      dragTicket(ticketId, target).catch((e: unknown) => setBoardError(e instanceof ApiError ? e.message : 'Could not move the ticket.'))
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

  // §17.4: Ctrl+K opens the command palette from anywhere, including text fields.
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
    const list: Command[] = NAV.map((n) => ({ id: `nav-${n.id}`, label: `Go to ${n.label}`, icon: n.icon, run: () => setView(n.id) }))
    list.push({
      id: 'nav-diagnostics',
      label: 'Go to Diagnostics',
      hint: 'Settings',
      icon: Activity,
      run: () => {
        setView('settings')
        setSettingsTab('diagnostics')
      },
    })

    if (theme !== 'light') {
      list.push({ id: 'theme-light', label: 'Switch to light theme', icon: Sun, run: () => setTheme('light') })
    }

    if (theme !== 'dark') {
      list.push({ id: 'theme-dark', label: 'Switch to dark theme', icon: Moon, run: () => setTheme('dark') })
    }

    if (theme !== 'system') {
      list.push({ id: 'theme-system', label: 'Use system theme', icon: Monitor, run: () => setTheme('system') })
    }

    list.push({
      id: 'panel',
      label: panelOpen ? 'Hide side panel' : 'Show side panel',
      icon: panelOpen ? PanelRightClose : PanelRightOpen,
      run: () => setPanelOpen(!panelOpen),
    })
    list.push({
      id: 'changes',
      label: 'Show changes',
      icon: GitCompare,
      run: () => {
        setPanelTab('changes')
        setPanelOpen(true)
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
  }, [theme, panelOpen, selectedTicketId, board.tickets, openTicketTab, openTicket])

  // §17.4: `[` collapses, `]` expands the sidebar.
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

  const current = NAV.find((n) => n.id === view)!
  const themeAction = NEXT_THEME[theme]
  const ThemeIcon = themeAction.icon

  return (
    <>
      <CommandPalette open={paletteOpen} commands={commands} onClose={() => setPaletteOpen(false)} />
      <p role="status" aria-label="Ticket updates" className="sr-only">
        {announced}
      </p>
      <div className="grid h-full grid-cols-[minmax(0,1fr)] grid-rows-[var(--layout-topbar)_minmax(0,1fr)]">
        {/* Top bar */}
        <header aria-label="Top bar" className="flex items-center gap-3 border-b border-border bg-surface px-4">
          <img src="/favicon.svg" alt="" className="size-5" />
          <span className="font-serif text-[17px] font-medium text-foreground">KanbanShift</span>
          <span className="text-muted-foreground" aria-hidden="true">
            /
          </span>
          {projects.length > 0 ? (
            <>
              <label htmlFor="project-select" className="sr-only">
                Project
              </label>
              <select
                id="project-select"
                value={currentProject?.id ?? ''}
                onChange={(e) => {
                  if (e.target.value === '__add') {
                    onAddProject?.()
                  } else {
                    onSelectProject?.(e.target.value)
                  }
                }}
                className="h-9 max-w-[240px] rounded-input border border-input bg-card px-3 text-[13px] text-foreground"
              >
                {projects.map((p) => (
                  <option key={p.id} value={p.id}>
                    {p.name}
                  </option>
                ))}
                <option value="__add">+ Add project…</option>
              </select>
              {currentProject && <BranchMenu projectId={currentProject.id} git={git} />}
            </>
          ) : (
            <span className="text-[13px] text-muted-foreground">No project selected</span>
          )}
          <div className="ml-auto flex items-center gap-1.5">
            <ConnectionIndicator status={connection} />
            <Button variant="icon" aria-label={themeAction.label} onClick={() => setTheme(themeAction.next)}>
              <ThemeIcon aria-hidden="true" className="size-4" />
            </Button>
            <Button
              variant="icon"
              aria-label={panelOpen ? 'Close right panel' : 'Open right panel'}
              onClick={() => setPanelOpen(!panelOpen)}
            >
              {panelOpen ? <PanelRightClose aria-hidden="true" className="size-4" /> : <PanelRightOpen aria-hidden="true" className="size-4" />}
            </Button>
            {onLogout && (
              <Button variant="icon" aria-label="Sign out" onClick={onLogout}>
                <LogOut aria-hidden="true" className="size-4" />
              </Button>
            )}
          </div>
        </header>

        <div className="flex min-h-0">
          {/* Left sidebar */}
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
          <main className="min-w-0 flex-1" aria-label={current.label}>
            {view === 'board' ? (
              <div className="flex h-full min-h-0 flex-col">
                {boardError && (
                  <p role="alert" className="flex items-center gap-2 border-b border-border px-4 py-2 text-[13px] text-danger">
                    {boardError}
                    <button type="button" onClick={() => setBoardError(null)} className="ml-auto text-muted-foreground hover:text-foreground">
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
                  />
                </div>
              </div>
            ) : view === 'tickets' ? (
              <JiraView project={currentProject} realtime={realtime} importedKeys={importedKeys} onOpenTicket={openTicket} />
            ) : view === 'automation' ? (
              projectId ? (
                <AutomationView projectId={projectId} key={projectId} />
              ) : (
                <p className="p-6 text-muted-foreground">Select a project to configure automation.</p>
              )
            ) : view === 'memory' ? (
              projectId ? (
                <MemoryView key={projectId} projectId={projectId} />
              ) : (
                <p className="p-6 text-muted-foreground">Select a project to see its memory.</p>
              )
            ) : view === 'projects' ? (
              <ProjectsView
                projects={projects}
                currentId={currentProject?.id ?? null}
                onAdd={() => onAddProject?.()}
                onRemove={(id) => onRemoveProject?.(id) ?? Promise.resolve()}
              />
            ) : (
              <SettingsView
                realtime={realtime}
                connection={connection}
                system={system}
                theme={theme}
                onThemeChange={setTheme}
                tab={settingsTab}
                onTabChange={setSettingsTab}
              />
            )}
          </main>

          {/* Right panel */}
          {panelOpen && (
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
                    activeTab={panelTab}
                    onTabChange={setPanelTab}
                    initialStartOpen={startRequest?.ticketId === selectedTicketId}
                    startRequestKey={startRequest?.ticketId === selectedTicketId ? startRequest.nonce : 0}
                    changesBadge={
                      !ticketBranch && git.status && git.status.files.length > 0
                        ? new Set(git.status.files.map((f) => f.path)).size
                        : undefined
                    }
                    onRemoved={() => setSelection(null)}
                    renderChat={() => (
                      <ChatPanel key={selectedTicketId} ticketId={selectedTicketId} projectId={currentProject.id} realtime={realtime ?? null} />
                    )}
                    renderChanges={() =>
                      ticketBranch ? (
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
                  />
                ) : (
                  <>
                    <Tabs
                      label="Panel"
                      idPrefix="ticket-panel"
                      items={
                        [
                          { id: 'overview', label: 'Overview' },
                          { id: 'chat', label: 'Chat' },
                          {
                            id: 'changes',
                            label: 'Changes',
                            badge:
                              git.status && git.status.files.length > 0 ? new Set(git.status.files.map((f) => f.path)).size : undefined,
                          },
                        ] as readonly [TabItem<TicketPanelTab>, TabItem<TicketPanelTab>, TabItem<TicketPanelTab>]
                      }
                      value={panelTab}
                      onChange={setPanelTab}
                      className="px-4"
                    />
                    {panelTab === 'changes' && currentProject ? (
                      <ChangesPanel key={currentProject.id} projectId={currentProject.id} git={git} />
                    ) : (
                      <div className="flex flex-1 items-center justify-center p-6 text-center text-[13px] text-muted-foreground">
                        {panelTab === 'changes' ? 'Add a project to see its changes.' : 'Select a ticket to see its overview, chat, and changes.'}
                      </div>
                    )}
                  </>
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
