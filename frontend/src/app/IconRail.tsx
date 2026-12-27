import { memo } from 'react'
import { Activity, BarChart3, Brain, KanbanSquare, PanelLeft, Settings, Ticket, type LucideIcon } from 'lucide-react'
import { useAttentionCount } from '../features/board/useAgentSummaries'
import { useNeedsYouCount } from '../features/feed/NeedsYou'
import { shortcut } from '../lib/platform'

export type View = 'board' | 'agents' | 'jira' | 'memory' | 'usage' | 'settings'

export interface NavItem {
  id: View
  label: string
  icon: LucideIcon
}

/** Primary left-rail navigation items (D3). */
export const TOP_NAV: readonly NavItem[] = [
  { id: 'board', label: 'Board', icon: KanbanSquare },
  { id: 'agents', label: 'Agents', icon: Activity },
  { id: 'jira', label: 'Jira', icon: Ticket },
  { id: 'memory', label: 'Memory', icon: Brain },
  { id: 'usage', label: 'Usage', icon: BarChart3 },
]

export const SETTINGS_NAV: NavItem = {
  id: 'settings',
  label: 'Settings',
  icon: Settings,
}

export const ALL_NAV: readonly NavItem[] = [...TOP_NAV, SETTINGS_NAV]

export interface IconRailProps {
  view: View
  projectId: string | null
  sidebarOpen: boolean
  onSelectView: (view: View) => void
  onGoHome: () => void
  onOpenSidebar: () => void
}

function RailButton({ item, active, count = 0, onSelectView }: { item: NavItem; active: boolean; count?: number; onSelectView: (view: View) => void }) {
  const Icon = item.icon
  const label = count > 0 ? `${item.label} (${count} needing attention)` : item.label
  return (
    <button
      type="button"
      onClick={() => onSelectView(item.id)}
      aria-current={active ? 'page' : undefined}
      aria-label={label}
      title={label}
      className={`relative inline-flex size-9 cursor-pointer items-center justify-center rounded-card transition-colors duration-150 ${
        active ? 'bg-primary/15 text-brand-text' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
      }`}
    >
      <Icon aria-hidden="true" className="size-[18px]" />
      {count > 0 && (
        <span
          aria-hidden="true"
          data-testid={`${item.id}-attention-badge`}
          className="absolute -right-0.5 -top-0.5 flex h-4 min-w-4 items-center justify-center rounded-pill border border-surface bg-warning px-1 text-code font-semibold leading-none text-background"
        >
          {count}
        </span>
      )}
    </button>
  )
}

const BoardButton = memo(function BoardButton({ projectId, ...rest }: { projectId: string | null; item: NavItem; active: boolean; onSelectView: (view: View) => void }) {
  return <RailButton {...rest} count={useAttentionCount(projectId)} />
})

const AgentsButton = memo(function AgentsButton({ projectId, ...rest }: { projectId: string | null; item: NavItem; active: boolean; onSelectView: (view: View) => void }) {
  return <RailButton {...rest} count={useNeedsYouCount(projectId)} />
})

/** Fixed icon rail (D3): logo, Board, Agents, Jira, Memory, Usage, spacer, Settings. */
export const IconRail = memo(function IconRail({ view, projectId, sidebarOpen, onSelectView, onGoHome, onOpenSidebar }: IconRailProps) {
  return (
    <nav aria-label="Main" className="flex w-[var(--layout-rail)] shrink-0 flex-col items-center gap-1 bg-surface pb-2">
      <button type="button" onClick={onGoHome} title="Back to the board" aria-label="KanbanShift" className="inline-flex size-10 cursor-pointer items-center justify-center rounded-card">
        <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="size-5" />
      </button>
      {!sidebarOpen && (
        <button
          type="button"
          onClick={onOpenSidebar}
          aria-label="Open sidebar"
          title={`Open sidebar (${shortcut('Ctrl+Shift+B')})`}
          className="inline-flex size-9 cursor-pointer items-center justify-center rounded-card text-muted-foreground hover:bg-muted/60 hover:text-foreground"
        >
          <PanelLeft aria-hidden="true" className="size-[18px]" />
        </button>
      )}
      {TOP_NAV.map((item) => {
        const common = { item, active: view === item.id, onSelectView }
        return item.id === 'board' ? (
          <BoardButton key={item.id} projectId={projectId} {...common} />
        ) : item.id === 'agents' ? (
          <AgentsButton key={item.id} projectId={projectId} {...common} />
        ) : (
          <RailButton key={item.id} {...common} />
        )
      })}
      <div className="flex-1" />
      <RailButton item={SETTINGS_NAV} active={view === SETTINGS_NAV.id} onSelectView={onSelectView} />
    </nav>
  )
})
