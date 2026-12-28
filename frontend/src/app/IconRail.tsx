import { memo } from 'react'
import { useAttentionCount } from '../features/board/useAgentSummaries'
import { useNeedsYouCount } from '../features/feed/NeedsYou'
import type { TranslationKey } from '../lib/i18n'
import { useT } from '../lib/useLanguage'
import {
  ALL_NAV,
  BOTTOM_NAV,
  MEMORY_NAV,
  SETTINGS_NAV,
  TOP_NAV,
  handlePrimaryNavKeyDown,
  type NavItem,
  type PrimaryView,
  type View,
} from './shellNavigation'

export { ALL_NAV, BOTTOM_NAV, MEMORY_NAV, SETTINGS_NAV, TOP_NAV, type NavItem, type PrimaryView, type View }

const NAV_LABEL_KEY: Record<PrimaryView, TranslationKey> = {
  chat: 'nav.chat',
  jira: 'nav.jira',
  board: 'nav.board',
  agents: 'nav.agents',
  usage: 'nav.usage',
  settings: 'nav.settings',
}

export interface IconRailProps {
  view: View
  projectId: string | null
  sidebarOpen?: boolean
  onSelectView: (view: View) => void
  onGoHome: () => void
  onOpenSidebar?: () => void
}

function RailButton({
  item,
  active,
  count = 0,
  onSelectView,
}: {
  item: NavItem<PrimaryView>
  active: boolean
  count?: number
  onSelectView: (view: View) => void
}) {
  const t = useT()
  const Icon = item.icon
  const itemLabel = t(NAV_LABEL_KEY[item.id])
  const label = count > 0 ? t('nav.attentionLabel', { label: itemLabel, count }) : itemLabel

  return (
    <button
      type="button"
      data-primary-nav="true"
      onClick={() => onSelectView(item.id)}
      onKeyDown={handlePrimaryNavKeyDown}
      aria-current={active ? 'page' : undefined}
      aria-label={label}
      title={label}
      className={`relative inline-flex size-8 cursor-pointer items-center justify-center rounded-control transition-colors duration-150 ${
        active
          ? 'bg-shell-active text-shell-active-fg'
          : 'text-shell-muted hover:bg-shell-hover hover:text-shell-text'
      }`}
    >
      <Icon aria-hidden="true" className="size-4 shrink-0" strokeWidth={1.65} />
      {count > 0 && (
        <span
          aria-hidden="true"
          data-testid={`${item.id}-attention-badge`}
          className="absolute -right-0.5 -top-0.5 flex h-4 min-w-4 items-center justify-center rounded-pill border border-shell-sidebar bg-warning px-1 text-code font-semibold leading-none text-background"
        >
          {count}
        </span>
      )}
    </button>
  )
}

export const BoardNavBadgeButton = memo(function BoardNavBadgeButton({
  projectId,
  ...rest
}: {
  projectId: string | null
  item: NavItem<PrimaryView>
  active: boolean
  onSelectView: (view: View) => void
}) {
  return <RailButton {...rest} count={useAttentionCount(projectId)} />
})

export const AgentsNavBadgeButton = memo(function AgentsNavBadgeButton({
  projectId,
  ...rest
}: {
  projectId: string | null
  item: NavItem<PrimaryView>
  active: boolean
  onSelectView: (view: View) => void
}) {
  return <RailButton {...rest} count={useNeedsYouCount(projectId)} />
})

/** Collapsed warm-white icon rail: brand mark above, strictly the 6 primary destinations inside nav[aria-label="Main"]. */
export const IconRail = memo(function IconRail({ view, projectId, onSelectView, onGoHome }: IconRailProps) {
  const t = useT()

  return (
    <div
      data-shell-nav-root="true"
      className="flex w-[var(--layout-rail)] shrink-0 flex-col items-center border-r border-shell-divider bg-shell-sidebar pb-2"
    >
      <div className="flex h-[38px] w-full shrink-0 items-center justify-center border-b border-shell-divider">
        <button
          type="button"
          onClick={onGoHome}
          title="KanbanShift"
          aria-label="KanbanShift"
          className="inline-flex size-8 cursor-pointer items-center justify-center rounded-control transition-colors duration-150 hover:bg-shell-hover"
        >
          <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="size-4" />
        </button>
      </div>

      <nav aria-label={t('nav.mainAria')} className="flex flex-1 flex-col items-center gap-1 pt-2">
        {TOP_NAV.map((item) => {
          const common = { item, active: view === item.id, onSelectView }

          if (item.id === 'board') {
            return <BoardNavBadgeButton key={item.id} projectId={projectId} {...common} />
          }

          if (item.id === 'agents') {
            return <AgentsNavBadgeButton key={item.id} projectId={projectId} {...common} />
          }

          return <RailButton key={item.id} {...common} />
        })}

        <div className="flex-1" />
        <span aria-hidden="true" className="my-1 w-5 border-t border-shell-divider" />

        {BOTTOM_NAV.map((item) => (
          <RailButton key={item.id} item={item} active={view === item.id} onSelectView={onSelectView} />
        ))}
      </nav>
    </div>
  )
})
