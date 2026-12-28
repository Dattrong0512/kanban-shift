import { memo } from 'react'
import { Brain, Command, FolderGit2, PanelLeft } from 'lucide-react'
import type { TranslationKey } from '../lib/i18n'
import { shortcut } from '../lib/platform'
import { useT } from '../lib/useLanguage'
import type { Project } from '../lib/types'
import { navItemFor, type View } from './shellNavigation'

const VIEW_LABEL_KEY: Record<View, TranslationKey> = {
  chat: 'nav.chat',
  jira: 'nav.jira',
  board: 'nav.board',
  agents: 'nav.agents',
  usage: 'nav.usage',
  settings: 'nav.settings',
  memory: 'nav.memory',
}

export interface TopBarProps {
  view: View
  project: Project | null
  sidebarOpen: boolean
  onOpenSidebar: () => void
  onOpenPalette: () => void
  onSelectView: (view: View) => void
}

/** Compact warm-white desktop top bar showing the active view, workspace context, and keyboard-first actions. */
export const TopBar = memo(function TopBar({
  view,
  project,
  sidebarOpen,
  onOpenSidebar,
  onOpenPalette,
  onSelectView,
}: TopBarProps) {
  const t = useT()
  const current = navItemFor(view)
  const Icon = current.icon

  return (
    <header
      aria-label={t('nav.topBarAria')}
      className="flex h-[38px] shrink-0 items-center justify-between gap-2 border-b border-shell-divider bg-shell-topbar px-2.5 text-ui text-shell-text"
    >
      <div className="flex min-w-0 items-center gap-2">
        {!sidebarOpen && (
          <button
            type="button"
            onClick={onOpenSidebar}
            aria-label={t('nav.openSidebar')}
            title={t('nav.openSidebarTitle', { shortcut: shortcut('Ctrl+Shift+B') })}
            className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-control text-shell-muted transition-colors duration-150 hover:bg-shell-hover hover:text-shell-text"
          >
            <PanelLeft aria-hidden="true" className="size-4" strokeWidth={1.65} />
          </button>
        )}

        <div className="flex min-w-0 items-center gap-1.5">
          <Icon aria-hidden="true" className="size-4 shrink-0 text-shell-active-fg" strokeWidth={1.65} />
          <span className="truncate font-semibold text-shell-text">{t(VIEW_LABEL_KEY[current.id])}</span>
        </div>

        {project && (
          <>
            <span aria-hidden="true" className="h-3.5 w-px shrink-0 bg-shell-divider" />
            <span className="inline-flex min-w-0 items-center gap-1 truncate text-meta text-shell-muted">
              <FolderGit2 aria-hidden="true" className="size-3.5 shrink-0" strokeWidth={1.65} />
              <span className="truncate">{project.name}</span>
            </span>
          </>
        )}
      </div>

      <div className="flex shrink-0 items-center gap-1">
        {view === 'chat' && (
          <button
            type="button"
            onClick={() => onSelectView('memory')}
            className="inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-control px-2 text-meta font-medium text-shell-muted transition-colors duration-150 hover:bg-shell-hover hover:text-shell-text"
          >
            <Brain aria-hidden="true" className="size-3.5 shrink-0" strokeWidth={1.65} />
            <span>{t('nav.memory')}</span>
          </button>
        )}

        <button
          type="button"
          onClick={onOpenPalette}
          aria-label={t('nav.openCommandPaletteAria', { shortcut: shortcut('Ctrl+K') })}
          title={t('nav.commandPaletteTitle', { shortcut: shortcut('Ctrl+K') })}
          className="inline-flex h-7 cursor-pointer items-center gap-1.5 rounded-control border border-shell-divider bg-transparent px-2 text-meta text-shell-muted transition-colors duration-150 hover:bg-shell-hover hover:text-shell-text"
        >
          <Command aria-hidden="true" className="size-3.5 shrink-0" strokeWidth={1.65} />
          <kbd className="font-mono text-code text-shell-muted">{shortcut('Ctrl+K')}</kbd>
        </button>
      </div>
    </header>
  )
})
