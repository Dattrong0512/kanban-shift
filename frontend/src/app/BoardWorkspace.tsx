import { LoadingState } from '../shared/ui/LoadingState'
import { lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Download, Filter, PanelRightClose, PanelRightOpen, Plug } from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { CalmError } from '../shared/ui/CalmError'
import { InlineCodeText } from '../shared/ui/InlineCodeText'
import { Tabs, type TabItem } from '../shared/ui/Tabs'
import { Board } from '../features/board/Board'
import { BoardNeedsYou, type NeedsYouItem } from '../features/board/BoardNeedsYou'
import { BoardQuickView } from '../features/board/BoardQuickView'
import { isNeedsYou, resolvePreferredTab, type PreferredTab } from '../features/board/cardMeta'
import { getAgentSummariesSnapshot, getAgentSummariesStore } from '../features/board/useAgentSummaries'
import { useDragToPan } from '../features/board/useDragToPan'
import { getWorkflowCardsSnapshot, getWorkflowCardsStore } from '../features/board/useWorkflowCards'
import { BranchMenu } from '../features/git/BranchMenu'
import { useGitChangedFileCount, useGitStatusState } from '../features/git/useGitStatus'
import { getTicketsSnapshot, getTicketsStore, refreshTickets, useTicketsError } from '../features/tickets/useTickets'
import type { TicketCard } from '../features/jira/jiraApi'
import { normalizeColumn, type Column, type Substate } from '../features/workflow/workflowApi'
import { setRightMainMode } from '../features/workspace/workspaceLayoutStore'
import { structuralEqual, useMultiStore, type ReadonlyStore } from '../lib/store'
import type { Project } from '../lib/types'
import { useT } from '../lib/useLanguage'
import type { TranslationKey } from '../lib/i18n'

export type MainTab = 'board' | 'changes'
type BoardFilter = 'all' | 'needsAttention' | 'running' | 'done' | 'blocked'
type FilterTabId = 'all' | 'needsAttention' | 'running' | 'done'

const FILTER_OPTIONS: readonly { id: BoardFilter; labelKey: TranslationKey }[] = [
  { id: 'all', labelKey: 'board.filters.allTickets' },
  { id: 'needsAttention', labelKey: 'board.filters.needsYou' },
  { id: 'running', labelKey: 'board.filters.running' },
  { id: 'blocked', labelKey: 'board.filters.blocked' },
  { id: 'done', labelKey: 'board.filters.done' },
]

const LazyChangesWorkspace = lazy(() => import('./ChangesWorkspace').then((m) => ({ default: m.ChangesWorkspace })))

interface BoardFilterCounts {
  all: number
  needsAttention: number
  running: number
  done: number
  blocked: number
}

interface BoardViewModel {
  filteredTickets: TicketCard[]
  totalTicketCount: number
  counts: BoardFilterCounts
  needsYouItems: NeedsYouItem[]
}

function useBoardViewModel(projectId: string | null, filter: BoardFilter): BoardViewModel {
  const ticketsStore = getTicketsStore(projectId)
  const workflowsStore = getWorkflowCardsStore(projectId)
  const summariesStore = getAgentSummariesStore(projectId)
  const stores = useMemo<readonly ReadonlyStore[]>(
    () => [ticketsStore, workflowsStore, summariesStore],
    [ticketsStore, workflowsStore, summariesStore],
  )

  const select = useCallback((): BoardViewModel => {
    const rawTickets = getTicketsSnapshot(projectId).tickets
    const workflows = getWorkflowCardsSnapshot(projectId)
    const summaries = getAgentSummariesSnapshot(projectId)

    // Deduplicate tickets by id so reconnect races never inflate counts or duplicate cards.
    const seen = new Set<string>()
    const tickets: TicketCard[] = []

    for (const t of rawTickets) {
      if (!seen.has(t.id)) {
        seen.add(t.id)
        tickets.push(t)
      }
    }

    let needsAttention = 0
    let running = 0
    let done = 0
    let blocked = 0
    const filteredTickets: TicketCard[] = []

    for (const t of tickets) {
      const wf = workflows.get(t.id)
      const summary = summaries.get(t.id)
      const column = normalizeColumn(wf?.column ?? t.column)
      const substate = (wf?.substate ?? t.substate ?? 'idle') as Substate

      const ticketNeedsYou = isNeedsYou(substate, summary)
      const ticketRunning = substate === 'running' || summary?.status === 'running'
      const ticketDone = column === 'done'
      const ticketBlocked = substate === 'blocked'

      if (ticketNeedsYou) {
        needsAttention += 1
      }

      if (ticketRunning) {
        running += 1
      }

      if (ticketDone) {
        done += 1
      }

      if (ticketBlocked) {
        blocked += 1
      }

      const include =
        filter === 'all'
          ? true
          : filter === 'needsAttention'
            ? ticketNeedsYou
            : filter === 'running'
              ? ticketRunning
              : filter === 'done'
                ? ticketDone
                : ticketBlocked

      if (include) {
        filteredTickets.push(t)
      }
    }

    // Show the Needs you action tray only when 1-5 visible tickets include >= 1 pending action.
    const needsYouItems: NeedsYouItem[] = []
    if (filteredTickets.length >= 1 && filteredTickets.length <= 5) {
      for (const t of filteredTickets) {
        const wf = workflows.get(t.id)
        const summary = summaries.get(t.id)
        const column = normalizeColumn(wf?.column ?? t.column)
        const substate = (wf?.substate ?? t.substate ?? 'idle') as Substate

        if (!isNeedsYou(substate, summary)) {
          continue
        }

        const reason = wf?.reason ?? null
        needsYouItems.push({
          id: t.id,
          issueKey: t.issueKey,
          title: t.title,
          column,
          substate,
          reason,
          signInRestored: Boolean(wf?.signInRestored),
          needsUser: Boolean(summary?.needsUser || summary?.status === 'needs_user'),
          needsUserReason: summary?.needsUserReason ?? null,
          agentStatus: summary?.needsUser || summary?.status === 'needs_user' ? (summary?.status ?? 'needs_user') : null,
          provider: wf?.codeProvider ?? summary?.provider ?? null,
          preferredTab: resolvePreferredTab(column, substate, reason),
        })
      }
    }

    return {
      filteredTickets,
      totalTicketCount: tickets.length,
      counts: {
        all: tickets.length,
        needsAttention,
        running,
        done,
        blocked,
      },
      needsYouItems,
    }
  }, [projectId, filter])

  return useMultiStore(stores, select, structuralEqual)
}

interface BoardToolbarProps {
  projectId: string | null
  mainTab: MainTab
  onMainTabChange: (tab: MainTab) => void
  boardFilter: BoardFilter
  counts: BoardFilterCounts
  onBoardFilterChange: (filter: BoardFilter) => void
  onResetFilters: () => void
  jiraConnected: boolean
  jiraDisconnected: boolean
  onLoadFromJira: () => void
  onConnectJira: () => void
  panelOpen: boolean
  onTogglePanel: () => void
}

const ProjectBranchMenu = memo(function ProjectBranchMenu({ projectId }: { projectId: string }) {
  return <BranchMenu projectId={projectId} git={useGitStatusState(projectId)} />
})

const BoardToolbar = memo(function BoardToolbar({
  projectId,
  mainTab,
  onMainTabChange,
  boardFilter,
  counts,
  onBoardFilterChange,
  onResetFilters,
  jiraConnected,
  jiraDisconnected,
  onLoadFromJira,
  onConnectJira,
  panelOpen,
  onTogglePanel,
}: BoardToolbarProps) {
  const t = useT()
  const [filterMenuOpen, setFilterMenuOpen] = useState(false)
  const filterMenuRef = useRef<HTMLDivElement>(null)
  const filterTriggerRef = useRef<HTMLButtonElement>(null)

  const changedFileCount = useGitChangedFileCount(projectId)
  const projectChangesBadge = changedFileCount > 0 ? changedFileCount : undefined

  const mainTabItems = useMemo<readonly [TabItem<MainTab>, TabItem<MainTab>]>(
    () => [
      { id: 'board', label: t('board.tab.board') },
      { id: 'changes', label: t('board.tab.changes'), badge: projectChangesBadge },
    ],
    [projectChangesBadge, t],
  )

  const filterTabItems = useMemo<readonly [TabItem<FilterTabId>, TabItem<FilterTabId>, TabItem<FilterTabId>, TabItem<FilterTabId>]>(
    () => [
      { id: 'all', label: t('board.filters.all'), badge: counts.all },
      { id: 'needsAttention', label: t('board.filters.needsYou'), badge: counts.needsAttention },
      { id: 'running', label: t('board.filters.running'), badge: counts.running },
      { id: 'done', label: t('board.filters.done'), badge: counts.done },
    ],
    [counts.all, counts.needsAttention, counts.running, counts.done, t],
  )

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

  const activeFilterCount = boardFilter !== 'all' ? 1 : 0
  const selectedFilterTab: FilterTabId = boardFilter === 'blocked' ? 'all' : boardFilter

  return (
    <div className="shrink-0">
      <div className="ks-board-header">
        <div className="flex items-center gap-4">
          <h1 className="sr-only">{t('board.title')}</h1>
          <Tabs
            label={t('board.viewTabsAria')}
            idPrefix="main"
            items={mainTabItems}
            value={mainTab}
            onChange={onMainTabChange}
            className="ks-board-header-tabs shrink-0 border-b-0"
          />
        </div>

        <div className="ml-auto flex flex-wrap items-center gap-1.5">
          {jiraConnected && (
            <Button variant="secondary" onClick={onLoadFromJira} className="h-7 px-2.5 text-meta">
              <Download aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{t('board.action.importFromJira')}</span>
            </Button>
          )}
          {!jiraConnected && jiraDisconnected && (
            <Button variant="secondary" onClick={onConnectJira} className="h-7 px-2.5 text-meta">
              <Plug aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{t('board.action.connectJira')}</span>
            </Button>
          )}
          {projectId && <ProjectBranchMenu projectId={projectId} />}
          <Button
            variant="icon"
            aria-label={panelOpen ? t('board.action.closeRightPanel') : t('board.action.openRightPanel')}
            onClick={onTogglePanel}
            className="size-7"
          >
            {panelOpen ? <PanelRightClose aria-hidden="true" className="size-4" /> : <PanelRightOpen aria-hidden="true" className="size-4" />}
          </Button>
        </div>
      </div>

      {mainTab === 'board' && (
        <div className="ks-board-subbar">
          <Tabs
            label={t('board.filters.aria')}
            idPrefix="board-filter"
            items={filterTabItems}
            value={selectedFilterTab}
            onChange={(next) => {
              onBoardFilterChange(next)
              onMainTabChange('board')
            }}
            className="shrink-0 border-b-0"
          />

          {boardFilter === 'blocked' && (
            <button
              type="button"
              onClick={onResetFilters}
              className="inline-flex cursor-pointer items-center gap-1 rounded-pill bg-danger/12 px-2 py-0.5 text-meta font-medium text-foreground hover:bg-muted"
            >
              <span>{t('board.filters.blockedCount', { count: counts.blocked })}</span>
              <span aria-hidden="true">×</span>
            </button>
          )}

          <div ref={filterMenuRef} className="relative ml-auto shrink-0">
            <Button
              ref={filterTriggerRef}
              variant="ghost"
              aria-haspopup="menu"
              aria-expanded={filterMenuOpen}
              onClick={() => setFilterMenuOpen((o) => !o)}
              className="h-7"
            >
              <Filter aria-hidden="true" className="size-3.5" />
              <span>{t('board.action.filter')}</span>
              {activeFilterCount > 0 && (
                <span className="rounded-pill bg-primary px-1.5 font-mono text-code text-primary-foreground">
                  {activeFilterCount}
                </span>
              )}
            </Button>

            {filterMenuOpen && (
              <div
                role="menu"
                aria-label={t('board.filters.menuAria')}
                onKeyDown={(e) => {
                  if (e.key === 'Escape') {
                    e.preventDefault()
                    e.stopPropagation()
                    setFilterMenuOpen(false)
                    filterTriggerRef.current?.focus()
                  }
                }}
                className="absolute right-0 z-30 mt-1.5 w-48 rounded-card border border-border bg-card p-1.5 shadow-card-drag"
              >
                {FILTER_OPTIONS.map((opt) => (
                  <button
                    key={opt.id}
                    type="button"
                    role="menuitemradio"
                    aria-checked={boardFilter === opt.id}
                    onClick={() => {
                      onBoardFilterChange(opt.id)
                      setFilterMenuOpen(false)
                      onMainTabChange('board')
                    }}
                    className={`flex w-full cursor-pointer items-center justify-between rounded-input px-2.5 py-1.5 text-left text-ui transition-colors duration-150 hover:bg-muted ${
                      boardFilter === opt.id ? 'bg-muted font-semibold text-foreground' : 'text-foreground'
                    }`}
                  >
                    <span>{t(opt.labelKey)}</span>
                    <span className="font-mono text-code text-muted-foreground tabular-nums">{counts[opt.id]}</span>
                  </button>
                ))}
                {activeFilterCount > 0 && (
                  <div className="mt-1 border-t border-border pt-1">
                    <button
                      type="button"
                      role="menuitem"
                      onClick={() => {
                        onResetFilters()
                        setFilterMenuOpen(false)
                      }}
                      className="flex w-full cursor-pointer items-center rounded-input px-2.5 py-1.5 text-left text-meta text-muted-foreground hover:bg-muted hover:text-foreground"
                    >
                      {t('board.action.resetFilters')}
                    </button>
                  </div>
                )}
              </div>
            )}
          </div>
        </div>
      )}
    </div>
  )
})

export interface BoardWorkspaceProps {
  projectId: string | null
  currentProject: Project | null
  mainTab: MainTab
  onMainTabChange: (tab: MainTab) => void
  selectedTicketId: string | null
  boardError: string | null
  onDismissBoardError: () => void
  jiraConnected: boolean
  jiraDisconnected: boolean
  /** True while the ticket workspace overlay is open on top of the board, avoiding a duplicate Changes workspace. */
  overlayOpen?: boolean
  onSelectTicket: (ticketId: string, open?: boolean) => void
  onOpenTerminal: (ticketId: string) => void
  onMoveTicket: (ticketId: string, target: Column) => void
  onLoadFromJira: () => void
  onConnectJira: () => void
  onAddProject?: () => void
  panelOpen: boolean
  onTogglePanel: () => void
}

/** Board view canvas: header with actions, simple filter tabs, 7-lane Kanban board, Needs you queue, and Quick view. */
export const BoardWorkspace = memo(function BoardWorkspace({
  projectId,
  currentProject,
  mainTab,
  onMainTabChange,
  selectedTicketId,
  boardError,
  onDismissBoardError,
  jiraConnected,
  jiraDisconnected,
  overlayOpen = false,
  onSelectTicket,
  onOpenTerminal,
  onMoveTicket,
  onLoadFromJira,
  onConnectJira,
  onAddProject,
  panelOpen,
  onTogglePanel,
}: BoardWorkspaceProps) {
  const t = useT()
  const [boardFilter, setBoardFilter] = useState<BoardFilter>('all')
  const [quickViewTicketId, setQuickViewTicketId] = useState<string | null>(null)
  const containerRef = useRef<HTMLDivElement>(null)
  // A sparse board is shorter than its stage, so the empty space below the columns scrolls them too.
  const onStagePan = useDragToPan('.ks-board-scroll')

  const { filteredTickets, totalTicketCount, counts, needsYouItems } = useBoardViewModel(projectId, boardFilter)
  const ticketsError = useTicketsError(projectId)
  const boardDensity = filteredTickets.length <= 5 ? 'sparse' : 'dense'

  const handleResetFilters = useCallback(() => {
    setBoardFilter('all')
  }, [])

  const handleOpenQuickView = useCallback((ticketId: string) => {
    setQuickViewTicketId(ticketId)
  }, [])

  const handleCloseQuickView = useCallback(() => {
    const previousId = quickViewTicketId
    setQuickViewTicketId(null)

    if (previousId) {
      const escaped = typeof CSS !== 'undefined' && typeof CSS.escape === 'function' ? CSS.escape(previousId) : previousId.replace(/"/g, '\\"')
      const cardButton = containerRef.current?.querySelector<HTMLElement>(`[data-card="${escaped}"]`)
      cardButton?.focus()
    }
  }, [quickViewTicketId])

  const handleOpenWorkspaceTab = useCallback(
    (ticketId: string, tab?: PreferredTab) => {
      if (tab) {
        setRightMainMode(ticketId, tab)
      }

      onSelectTicket(ticketId, true)
    },
    [onSelectTicket],
  )

  return (
    <div ref={containerRef} className="ks-board-shell">
      <BoardToolbar
        projectId={projectId}
        mainTab={mainTab}
        onMainTabChange={onMainTabChange}
        boardFilter={boardFilter}
        counts={counts}
        onBoardFilterChange={setBoardFilter}
        onResetFilters={handleResetFilters}
        jiraConnected={jiraConnected}
        jiraDisconnected={jiraDisconnected}
        onLoadFromJira={onLoadFromJira}
        onConnectJira={onConnectJira}
        panelOpen={panelOpen}
        onTogglePanel={onTogglePanel}
      />

      <div id="main-panel-board" role="tabpanel" aria-labelledby="main-tab-board" hidden={mainTab !== 'board'}
        className={mainTab === 'board' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}>
        {mainTab === 'board' && (
          <div className="flex min-h-0 flex-1 flex-col">
            {boardError && (
              <p role="alert" className="flex items-center gap-2 border-b border-border px-4 py-2 text-ui text-danger">
                <span>
                  <InlineCodeText text={boardError} />
                </span>
                <button
                  type="button"
                  onClick={onDismissBoardError}
                  className="ml-auto cursor-pointer text-muted-foreground hover:text-foreground"
                >
                  {t('board.action.dismiss')}
                </button>
              </p>
            )}
            {ticketsError && (
              <div className="px-4 pt-3">
                <CalmError message={ticketsError} actionLabel={t('board.action.tryAgain')} onAction={() => refreshTickets(projectId)} />
              </div>
            )}
            <div className="ks-board-stage" data-board-density={boardDensity} onPointerDown={onStagePan}>
              <div className="ks-board-grid-slot">
                <Board
                  projectId={projectId}
                  tickets={filteredTickets}
                  selectedId={selectedTicketId}
                  totalTicketCount={totalTicketCount}
                  isFiltered={boardFilter !== 'all'}
                  onResetFilters={handleResetFilters}
                  onSelect={onSelectTicket}
                  onOpenTerminal={onOpenTerminal}
                  onQuickView={handleOpenQuickView}
                  onMove={onMoveTicket}
                  jiraConnected={jiraConnected}
                  onLoadFromJira={onLoadFromJira}
                  onConnectJira={jiraDisconnected ? onConnectJira : undefined}
                />
              </div>
              <BoardNeedsYou
                items={needsYouItems}
                onQuickView={handleOpenQuickView}
                onOpenTab={handleOpenWorkspaceTab}
              />
              {quickViewTicketId && (
                <BoardQuickView
                  projectId={projectId}
                  ticketId={quickViewTicketId}
                  onClose={handleCloseQuickView}
                  onOpenWorkspace={handleOpenWorkspaceTab}
                />
              )}
            </div>
          </div>
        )}
      </div>
      <div id="main-panel-changes" role="tabpanel" aria-labelledby="main-tab-changes" hidden={mainTab !== 'changes'}
        className={mainTab === 'changes' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}>
        {mainTab === 'changes' && !overlayOpen && (
          <div className="flex min-h-0 flex-1 flex-col">
            <Suspense fallback={<LoadingState label={t('board.loadingChanges')} />}>
              <LazyChangesWorkspace currentProject={currentProject} onAddProject={onAddProject} />
            </Suspense>
          </div>
        )}
      </div>
    </div>
  )
})
