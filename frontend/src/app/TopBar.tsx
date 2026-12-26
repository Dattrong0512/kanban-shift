import { memo } from 'react'
import { LogOut, Monitor, Moon, PanelRightClose, PanelRightOpen, Search, Sun, WifiOff, type LucideIcon } from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { BranchMenu } from '../features/git/BranchMenu'
import { useGitStatusState } from '../features/git/useGitStatus'
import { UpdateButton } from '../features/system/UpdateButton'
import type { ConnectionStatus } from '../lib/realtime'
import type { Theme } from '../lib/theme'
import type { Project } from '../lib/types'
import { shortcut } from '../lib/platform'

const NEXT_THEME: Record<Theme, { next: Theme; label: string; icon: LucideIcon }> = {
  light: { next: 'dark', label: 'Switch to dark theme', icon: Sun },
  dark: { next: 'system', label: 'Use system theme', icon: Moon },
  system: { next: 'light', label: 'Switch to light theme', icon: Monitor },
}

export interface TopBarProps {
  connection: ConnectionStatus
  theme: Theme
  onThemeChange: (theme: Theme) => void
  isBoardView: boolean
  panelOpen: boolean
  onTogglePanel: () => void
  projects: readonly Project[]
  currentProject: Project | null
  onGoHome: () => void
  onManageProjects: () => void
  onSelectProject?: (id: string) => void
  onAddProject?: () => void
  onOpenPalette: () => void
  onLogout?: () => void
}

const TopBarBranchMenu = memo(function TopBarBranchMenu({ projectId }: { projectId: string }) {
  const git = useGitStatusState(projectId)
  return <BranchMenu projectId={projectId} git={git} />
})

const ConnectionIndicator = memo(function ConnectionIndicator({ status }: { status: ConnectionStatus }) {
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
        className="inline-flex h-8 items-center justify-center rounded-control px-2 text-ui text-muted-foreground"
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
      className="inline-flex h-8 items-center gap-1.5 rounded-control border border-border bg-muted px-2.5 text-ui font-medium text-foreground"
    >
      <WifiOff aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
      <span>{text}</span>
    </span>
  )
})

/** Top bar (52px): brand home button, project switcher, Git branch menu, Ctrl+K search trigger, connection indicator, and shell controls. */
export const TopBar = memo(function TopBar({
  connection,
  theme,
  onThemeChange,
  isBoardView,
  panelOpen,
  onTogglePanel,
  projects,
  currentProject,
  onGoHome,
  onManageProjects,
  onSelectProject,
  onAddProject,
  onOpenPalette,
  onLogout,
}: TopBarProps) {
  const themeAction = NEXT_THEME[theme]
  const ThemeIcon = themeAction.icon

  return (
    <header aria-label="Top bar" className="flex items-center gap-3 border-b border-border bg-surface px-4">
      <button
        type="button"
        onClick={onGoHome}
        title="Back to the board"
        className="flex shrink-0 cursor-pointer items-center gap-3 rounded-pill focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-primary"
      >
        <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="size-5 shrink-0" />
        <span className="font-serif text-title font-medium text-foreground">KanbanShift</span>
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
            onManageProjects()
          } else if (e.target.value === '__add') {
            onAddProject?.()
          } else if (e.target.value) {
            onSelectProject?.(e.target.value)
          }
        }}
        className="h-9 max-w-[240px] cursor-pointer rounded-full border border-input bg-card px-3.5 text-ui text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted"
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

      {currentProject && <TopBarBranchMenu projectId={currentProject.id} />}

      <div className="ml-auto flex items-center gap-1.5">
        <button
          type="button"
          onClick={onOpenPalette}
          aria-label={`Open command palette (${shortcut('Ctrl+K')})`}
          title={`Search or run command (${shortcut('Ctrl+K')})`}
          className="inline-flex h-9 cursor-pointer items-center gap-2 rounded-full border border-input bg-card px-3 text-ui text-muted-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
        >
          <Search aria-hidden="true" className="size-3.5 shrink-0" />
          <span className="hidden sm:inline">Search…</span>
          <kbd className="rounded-pill border border-border bg-muted px-1.5 py-0.5 font-mono text-code text-muted-foreground">{shortcut('Ctrl+K')}</kbd>
        </button>
        <ConnectionIndicator status={connection} />
        <UpdateButton variant="topbar" />
        <Button variant="icon" aria-label={themeAction.label} onClick={() => onThemeChange(themeAction.next)}>
          <ThemeIcon aria-hidden="true" className="size-4" />
        </Button>
        {isBoardView && (
          <Button
            variant="icon"
            aria-label={panelOpen ? 'Close right panel' : 'Open right panel'}
            onClick={onTogglePanel}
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
  )
})
