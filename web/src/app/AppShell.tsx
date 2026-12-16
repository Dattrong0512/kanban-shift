import { useCallback, useEffect, useMemo, useRef, useState } from 'react'
import {
  ChevronsLeft,
  BookOpen,
  Blocks,
  GitCompare,
  MessageSquare,
  Workflow as WorkflowIcon,
  ChevronsRight,
  FolderGit2,
  KanbanSquare,
  LogOut,
  Moon,
  PanelRightClose,
  PanelRightOpen,
  Settings,
  Sun,
  Ticket,
  Wifi,
  WifiOff,
  type LucideIcon,
} from 'lucide-react'
import { Board } from '../features/board/Board'
import { AutomationView } from '../features/automation/AutomationView'
import { MemoryView } from '../features/memory/MemoryView'
import { useWorkflowCards } from '../features/board/useWorkflowCards'
import { announcement } from '../features/board/announce'
import { ApiError } from '../lib/api'
import { dragTicket, type Column } from '../lib/workflow'
import { ProjectsView } from '../features/projects/ProjectsView'
import { JiraView } from '../features/jira/JiraView'
import { ProvidersSettings } from '../features/providers/ProvidersSettings'
import { TicketPanel } from '../features/tickets/TicketPanel'
import { ChatPanel } from '../features/chat/ChatPanel'
import { WorkflowPanel } from '../features/workflow/WorkflowPanel'
import { useTickets } from '../features/tickets/useTickets'
import type { Project } from '../lib/types'
import type { Realtime } from '../lib/realtime'
import { BranchMenu } from '../features/git/BranchMenu'
import { ChangesPanel, TicketChanges } from '../features/git/ChangesPanel'
import { useGitStatus } from '../features/git/useGitStatus'
import { ResizeHandle } from '../components/ResizeHandle'
import { CommandPalette, type Command } from '../components/CommandPalette'
import type { ConnectionStatus, SystemStatus } from '../lib/realtime'
import { applyTheme, loadTheme, type Theme } from '../lib/theme'

export const PANEL = { min: 320, max: 760, initial: 440 } as const

export type View = 'board' | 'tickets' | 'projects' | 'settings' | 'memory' | 'automation'
const NAV: { id: View; label: string; icon: LucideIcon }[] = [
  { id: 'board', label: 'Board', icon: KanbanSquare },
  { id: 'tickets', label: 'Jira tickets', icon: Ticket },
  { id: 'memory', label: 'Memory', icon: BookOpen },
  { id: 'automation', label: 'Automation', icon: Blocks },
  { id: 'projects', label: 'Projects', icon: FolderGit2 },
  { id: 'settings', label: 'Settings', icon: Settings },
]

interface Props {
  connection: ConnectionStatus
  system: SystemStatus | null
  initialView?: View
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
  initialView = 'board',
  projects = [],
  currentProject = null,
  onSelectProject,
  onAddProject,
  onRemoveProject,
  onLogout,
  realtime = null,
}: Props) {
  const [view, setView] = useState<View>(initialView)
  const [collapsed, setCollapsed] = useState(false)
  const [panelOpen, setPanelOpen] = useState(true)
  const [panelWidth, setPanelWidth] = useState<number>(PANEL.initial)
  const [theme, setTheme] = useState<Theme>(loadTheme)
  const [panelTab, setPanelTab] = useState<'changes' | 'ticket' | 'workflow' | 'chat'>('changes')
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
    (ticketId: string, tab: 'ticket' | 'workflow' | 'chat') => {
      if (!projectId) {
        return
      }

      setSelection({ projectId, ticketId })
      setPanelTab(tab)
      setPanelOpen(true)
    },
    [projectId],
  )

  const openTicket = useCallback((ticketId: string) => openTicketTab(ticketId, 'ticket'), [openTicketTab])
  const openChat = useCallback((ticketId: string) => openTicketTab(ticketId, 'chat'), [openTicketTab])

  // Drag-and-drop and "Move to…" both go through the workflow engine; it refuses forward moves (Testing/Code Review are never skipped).
  const moveTicket = useCallback(
    (ticketId: string, target: Column) => {
      const from = workflows.get(ticketId)?.column ?? 'backlog'

      if (from === 'backlog') {
        // Starting needs the workspace and agent choices (BeforeTicketStart).
        openTicketTab(ticketId, 'workflow')
        return
      }

      setBoardError(null)
      dragTicket(ticketId, target).catch((e: unknown) => setBoardError(e instanceof ApiError ? e.message : 'Could not move the ticket.'))
    },
    [workflows, openTicketTab],
  )

  useEffect(() => applyTheme(theme), [theme])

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
      id: 'theme',
      label: theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme',
      icon: theme === 'dark' ? Sun : Moon,
      run: () => setTheme(theme === 'dark' ? 'light' : 'dark'),
    })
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
      list.push({ id: 'chat', label: 'Open chat of selected ticket', icon: MessageSquare, run: () => openTicketTab(selectedTicketId, 'chat') })
      list.push({ id: 'workflow', label: 'Open workflow of selected ticket', icon: WorkflowIcon, run: () => openTicketTab(selectedTicketId, 'workflow') })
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
      if (e.ctrlKey || e.metaKey || e.altKey || isTyping(e.target)) return
      if (e.key === '[') setCollapsed(true)
      else if (e.key === ']') setCollapsed(false)
    }
    window.addEventListener('keydown', onKey)
    return () => window.removeEventListener('keydown', onKey)
  }, [])

  const current = NAV.find((n) => n.id === view)!

  return (
    <>
      <CommandPalette open={paletteOpen} commands={commands} onClose={() => setPaletteOpen(false)} />
      <p role="status" aria-label="Ticket updates" className="sr-only">
        {announced}
      </p>
      <div className="grid h-full grid-cols-[minmax(0,1fr)] grid-rows-[var(--layout-topbar)_minmax(0,1fr)_var(--layout-statusbar)]">
        {/* Top bar */}
        <header className="flex items-center gap-3 border-b border-border bg-surface px-3">
          <img src="/favicon.svg" alt="" className="size-5" />
          <span className="text-[14px] font-semibold">KanbanShift</span>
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
                  if (e.target.value === '__add') onAddProject?.()
                  else onSelectProject?.(e.target.value)
                }}
                className="h-7 max-w-[240px] rounded-card border border-border bg-background px-2 text-[13px]"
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
            <span className="text-muted-foreground">No project selected</span>
          )}
          <div className="ml-auto flex items-center gap-1">
            <IconButton
              label={theme === 'dark' ? 'Switch to light theme' : 'Switch to dark theme'}
              icon={theme === 'dark' ? Sun : Moon}
              onClick={() => setTheme(theme === 'dark' ? 'light' : 'dark')}
            />
            <IconButton
              label={panelOpen ? 'Close right panel' : 'Open right panel'}
              icon={panelOpen ? PanelRightClose : PanelRightOpen}
              onClick={() => setPanelOpen(!panelOpen)}
            />
            {onLogout && <IconButton label="Sign out" icon={LogOut} onClick={onLogout} />}
          </div>
        </header>

        <div className="flex min-h-0">
          {/* Left sidebar */}
          <nav
            aria-label="Main"
            className={`flex shrink-0 flex-col border-r border-border bg-surface py-2 transition-[width] duration-150 ${
              collapsed ? 'w-[var(--layout-sidebar-collapsed)]' : 'w-[var(--layout-sidebar)]'
            }`}
          >
            <ul className="flex flex-1 flex-col gap-0.5 px-2">
              {NAV.map(({ id, label, icon: Icon }) => (
                <li key={id}>
                  <button
                    type="button"
                    onClick={() => setView(id)}
                    aria-current={view === id ? 'page' : undefined}
                    title={collapsed ? label : undefined}
                    aria-label={collapsed ? label : undefined}
                    className={`flex h-8 w-full items-center gap-2 rounded-card px-2 text-left transition-colors duration-150 ${
                      view === id ? 'bg-muted text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
                    } ${collapsed ? 'justify-center' : ''}`}
                  >
                    <Icon aria-hidden="true" className="size-4 shrink-0" />
                    {!collapsed && <span className="truncate">{label}</span>}
                  </button>
                </li>
              ))}
            </ul>
            <div className="px-2">
              <IconButton
                label={collapsed ? 'Expand sidebar ( ] )' : 'Collapse sidebar ( [ )'}
                icon={collapsed ? ChevronsRight : ChevronsLeft}
                onClick={() => setCollapsed(!collapsed)}
              />
            </div>
          </nav>

          {/* Main */}
          <main className="min-w-0 flex-1" aria-label={current.label}>
            {view === 'board' ? (
              <div className="flex h-full min-h-0 flex-col">
                {boardError && (
                  <p role="alert" className="flex items-center gap-2 border-b border-border px-3 py-1.5 text-[12px] text-danger">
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
              projectId ? <AutomationView projectId={projectId} key={projectId} /> : <p className="p-4">Select a project to configure automation.</p>
            ) : view === 'memory' ? (
              projectId ? <MemoryView key={projectId} projectId={projectId} /> : <p className="p-4">Select a project to see its memory.</p>
            ) : view === 'projects' ? (
              <ProjectsView
                projects={projects}
                currentId={currentProject?.id ?? null}
                onAdd={() => onAddProject?.()}
                onRemove={(id) => onRemoveProject?.(id) ?? Promise.resolve()}
              />
            ) : (
              <ProvidersSettings realtime={realtime} />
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
                  if (el) el.style.width = `${panelWidth}px`
                }}
                className="flex min-h-0 shrink-0 flex-col border-l border-border bg-surface"
              >
                <div role="tablist" aria-label="Panel" className="flex h-9 shrink-0 items-end gap-1 border-b border-border px-2">
                  {(['changes', 'ticket', 'workflow', 'chat'] as const).map((t) => (
                    <button
                      key={t}
                      type="button"
                      role="tab"
                      aria-selected={panelTab === t}
                      onClick={() => setPanelTab(t)}
                      className={`h-8 border-b-2 px-2 text-[13px] ${
                        panelTab === t ? 'border-primary font-semibold text-foreground' : 'border-transparent text-muted-foreground'
                      }`}
                    >
                      {t === 'changes' ? `Changes${!ticketBranch && git.status && git.status.files.length > 0 ? ` (${new Set(git.status.files.map((f) => f.path)).size})` : ''}` : t === 'ticket' ? 'Ticket' : t === 'workflow' ? 'Workflow' : 'Chat'}
                    </button>
                  ))}
                </div>
                {panelTab === 'changes' && currentProject ? (
                  selectedTicketId && ticketBranch ? (
                    <TicketChanges key={selectedTicketId} projectId={currentProject.id} ticketId={selectedTicketId}
                      branch={ticketBranch} running={selectedWorkflow?.substate === 'running'} />
                  ) : (
                    <ChangesPanel key={currentProject.id} projectId={currentProject.id} git={git} />
                  )
                ) : panelTab === 'ticket' && currentProject && selectedTicketId ? (
                  <TicketPanel
                    key={selectedTicketId}
                    ticketId={selectedTicketId}
                    projectId={currentProject.id}
                    realtime={realtime}
                    onRemoved={() => setSelection(null)}
                  />
                ) : panelTab === 'workflow' && currentProject && selectedTicketId ? (
                  <WorkflowPanel key={selectedTicketId} ticketId={selectedTicketId} projectId={currentProject.id} realtime={realtime ?? null} />
                ) : panelTab === 'chat' && currentProject && selectedTicketId ? (
                  <ChatPanel key={selectedTicketId} ticketId={selectedTicketId} projectId={currentProject.id} realtime={realtime ?? null} />
                ) : (
                  <div className="flex flex-1 items-center justify-center p-6 text-center text-muted-foreground">
                    {panelTab === 'changes' ? 'Add a project to see its changes.' : 'Select a ticket to see its chat, plan and results.'}
                  </div>
                )}
              </aside>
            </>
          )}
        </div>

        {/* Status bar */}
        <footer className="flex items-center gap-4 border-t border-border bg-surface px-3 text-[12px] text-muted-foreground">
          <ConnectionIndicator status={connection} />
          {system && (
            <>
              <span>Agents: {system.activeAgents}</span>
              <span>Queue: {system.queueLength}</span>
              <span className="font-mono">RAM {system.workingSetMb.toFixed(0)} MB</span>
              <span className="ml-auto font-mono">v{system.version}</span>
            </>
          )}
        </footer>
      </div>
    </>
  )
}

function ConnectionIndicator({ status }: { status: ConnectionStatus }) {
  const ok = status === 'connected'
  const Icon = ok ? Wifi : WifiOff
  const text = { connected: 'Connected', connecting: 'Connecting…', reconnecting: 'Reconnecting…', disconnected: 'Disconnected', unauthorized: 'Signed out' }[status]
  return (
    <span role="status" aria-label="Connection" className={`inline-flex items-center gap-1 ${ok ? 'text-success' : 'text-warning'}`}>
      <Icon aria-hidden="true" className="size-3.5" />
      {text}
    </span>
  )
}

function IconButton({ label, icon: Icon, onClick }: { label: string; icon: LucideIcon; onClick: () => void }) {
  return (
    <button
      type="button"
      aria-label={label}
      title={label}
      onClick={onClick}
      className="inline-flex size-8 items-center justify-center rounded-card text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
    >
      <Icon aria-hidden="true" className="size-4" />
    </button>
  )
}
