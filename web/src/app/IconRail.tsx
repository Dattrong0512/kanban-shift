import { memo, useCallback, useEffect, useState } from 'react'
import { BarChart3, Brain, KanbanSquare, Settings, Ticket, type LucideIcon } from 'lucide-react'
import { useAttentionCount } from '../features/board/useAgentSummaries'
import { api } from '../lib/api'
import { useRealtimeEvents, type Realtime } from '../lib/realtime'

export type View = 'board' | 'jira' | 'memory' | 'usage' | 'settings'

export interface NavItem {
  id: View
  label: string
  icon: LucideIcon
}

/** Primary left-rail navigation items (D3 + PR8 Memory tab between Jira and Usage). */
export const TOP_NAV: readonly NavItem[] = [
  { id: 'board', label: 'Board', icon: KanbanSquare },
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
  realtime?: Realtime | null
  memoryPendingCount?: number | null
  onSelectView: (view: View) => void
}

const MEMORY_BADGE_EVENTS = ['LearningProposed'] as const

const MemoryNavButton = memo(function MemoryNavButton({
  item,
  active,
  projectId,
  realtime,
  overridePendingCount,
  onSelectView,
}: {
  item: NavItem
  active: boolean
  projectId: string | null
  realtime: Realtime | null
  overridePendingCount: number | null
  onSelectView: (view: View) => void
}) {
  const [fetched, setFetched] = useState<{ projectId: string | null; count: number }>({
    projectId: null,
    count: 0,
  })

  const refreshPending = useCallback(() => {
    if (!projectId) {
      return
    }

    const targetProject = projectId
    void api<{ pendingCount?: number }>(`/api/projects/${encodeURIComponent(targetProject)}/memory?limit=1`)
      .then((res) => {
        if (res && typeof res.pendingCount === 'number') {
          setFetched({ projectId: targetProject, count: res.pendingCount })
        }
      })
      .catch(() => undefined)
  }, [projectId])

  useEffect(() => {
    refreshPending()
  }, [refreshPending])

  useRealtimeEvents(realtime, MEMORY_BADGE_EVENTS, projectId, refreshPending)

  const fetchedCount = fetched.projectId === projectId ? fetched.count : 0
  const pendingCount = overridePendingCount !== null ? overridePendingCount : fetchedCount
  const showBadge = pendingCount > 0
  const Icon = item.icon

  return (
    <button
      type="button"
      onClick={() => onSelectView(item.id)}
      aria-current={active ? 'page' : undefined}
      aria-label={showBadge ? `${item.label} (${pendingCount} pending review)` : undefined}
      className={`relative flex cursor-pointer flex-col items-center gap-0.5 rounded-[12px] py-2 text-[12px] leading-tight transition-colors duration-150 ease-out ${
        active ? 'bg-muted font-semibold text-foreground' : 'font-medium text-muted-foreground hover:bg-muted/70 hover:text-foreground'
      }`}
    >
      <Icon aria-hidden="true" className={`size-5 shrink-0 ${active ? 'text-primary' : ''}`} />
      <span>{item.label}</span>
      {showBadge && (
        <span
          aria-hidden="true"
          data-testid="memory-pending-badge"
          className="absolute right-1.5 top-1 flex h-4 min-w-4 items-center justify-center rounded-pill bg-primary px-1 font-mono text-[12px] font-semibold leading-none text-primary-foreground"
        >
          {pendingCount}
        </span>
      )}
    </button>
  )
})

const BoardNavButton = memo(function BoardNavButton({
  item,
  active,
  projectId,
  onSelectView,
}: {
  item: NavItem
  active: boolean
  projectId: string | null
  onSelectView: (view: View) => void
}) {
  const attentionCount = useAttentionCount(projectId)
  const showBadge = attentionCount > 0
  const Icon = item.icon

  return (
    <button
      type="button"
      onClick={() => onSelectView(item.id)}
      aria-current={active ? 'page' : undefined}
      aria-label={showBadge ? `${item.label} (${attentionCount} needing attention)` : undefined}
      className={`relative flex cursor-pointer flex-col items-center gap-0.5 rounded-[12px] py-2 text-[12px] leading-tight transition-colors duration-150 ease-out ${
        active ? 'bg-muted font-semibold text-foreground' : 'font-medium text-muted-foreground hover:bg-muted/70 hover:text-foreground'
      }`}
    >
      <Icon aria-hidden="true" className={`size-5 shrink-0 ${active ? 'text-primary' : ''}`} />
      <span>{item.label}</span>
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
})

/** Fixed 64px left icon rail (D3): Board, Jira, Memory, Usage, spacer, Settings. */
export const IconRail = memo(function IconRail({
  view,
  projectId,
  realtime = null,
  memoryPendingCount = null,
  onSelectView,
}: IconRailProps) {
  return (
    <nav
      aria-label="Main"
      className="flex w-[var(--layout-rail)] shrink-0 flex-col items-stretch gap-1 border-r border-border bg-surface px-1.5 py-2.5"
    >
      {TOP_NAV.map((item) => {
        const active = view === item.id

        if (item.id === 'board') {
          return <BoardNavButton key={item.id} item={item} active={active} projectId={projectId} onSelectView={onSelectView} />
        }

        if (item.id === 'memory') {
          return (
            <MemoryNavButton
              key={item.id}
              item={item}
              active={active}
              projectId={projectId}
              realtime={realtime}
              overridePendingCount={memoryPendingCount}
              onSelectView={onSelectView}
            />
          )
        }

        const Icon = item.icon

        return (
          <button
            key={item.id}
            type="button"
            onClick={() => onSelectView(item.id)}
            aria-current={active ? 'page' : undefined}
            className={`relative flex cursor-pointer flex-col items-center gap-0.5 rounded-[12px] py-2 text-[12px] leading-tight transition-colors duration-150 ease-out ${
              active ? 'bg-muted font-semibold text-foreground' : 'font-medium text-muted-foreground hover:bg-muted/70 hover:text-foreground'
            }`}
          >
            <Icon aria-hidden="true" className={`size-5 shrink-0 ${active ? 'text-primary' : ''}`} />
            <span>{item.label}</span>
          </button>
        )
      })}

      <div className="flex-1" />

      <button
        type="button"
        onClick={() => onSelectView(SETTINGS_NAV.id)}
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
  )
})
