import { lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Filter, PanelRightClose, PanelRightOpen } from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { CalmError } from '../shared/ui/CalmError'
import { InlineCodeText } from '../shared/ui/InlineCodeText'
import { Tabs, type TabItem } from '../shared/ui/Tabs'
import { Board } from '../features/board/Board'
import { getAgentSummariesSnapshot, getAgentSummariesStore } from '../features/board/useAgentSummaries'
import { getWorkflowCardsSnapshot, getWorkflowCardsStore } from '../features/board/useWorkflowCards'
import { BranchMenu } from '../features/git/BranchMenu'
import { useGitChangedFileCount, useGitStatusState } from '../features/git/useGitStatus'
import { getTicketsSnapshot, getTicketsStore, refreshTickets, useTicketsError } from '../features/tickets/useTickets'
import type { TicketCard } from '../features/jira/jiraApi'
import { shallowEqual, useMultiStore, type ReadonlyStore } from '../lib/store'
import type { Project } from '../lib/types'
import type { Column } from '../features/workflow/workflowApi'

export type MainTab = 'board' | 'changes'
type BoardFilter = 'all' | 'needsAttention' | 'running' | 'blocked'

const FILTER_OPTIONS: readonly { id: BoardFilter; label: string }[] = [
  { id: 'all', label: 'All tickets' },
  { id: 'needsAttention', label: 'Needs attention' },
  { id: 'running', label: 'Running' },
  { id: 'blocked', label: 'Blocked' },
]

const LazyChangesWorkspace = lazy(() => import('./ChangesWorkspace').then((m) => ({ default: m.ChangesWorkspace })))

function useFilteredTickets(projectId: string | null, filter: BoardFilter): TicketCard[] {
  const ticketsStore = getTicketsStore(projectId)
  const workflowsStore = getWorkflowCardsStore(projectId)
  const summariesStore = getAgentSummariesStore(projectId)
  const stores = useMemo<readonly ReadonlyStore[]>(
    () => (filter === 'all' ? [ticketsStore] : [ticketsStore, workflowsStore, summariesStore]),
    [filter, ticketsStore, workflowsStore, summariesStore],
  )

  const select = useCallback(() => {
    const tickets = getTicketsSnapshot(projectId).tickets

    if (filter === 'all') {
      return tickets
    }

    const workflows = getWorkflowCardsSnapshot(projectId)
    const summaries = getAgentSummariesSnapshot(projectId)

    return tickets.filter((t) => {
      const substate = workflows.get(t.id)?.substate ?? t.substate
      const summary = summaries.get(t.id)

      if (filter === 'needsAttention') {
        return (
          substate === 'awaitingUser' ||
          substate === 'blocked' ||
          substate === 'interrupted' ||
          Boolean(summary?.needsUser || summary?.status === 'needs_user')
        )
      }

      if (filter === 'running') {
        return substate === 'running' || summary?.status === 'running'
      }

      return substate === 'blocked'
    })
  }, [projectId, filter])

  return useMultiStore(stores, select, shallowEqual)
}

interface BoardToolbarProps {
  projectId: string | null
  mainTab: MainTab
  onMainTabChange: (tab: MainTab) => void
  boardFilter: BoardFilter
  onBoardFilterChange: (filter: BoardFilter) => void
  onResetFilters: () => void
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
  onBoardFilterChange,
  onResetFilters,
  panelOpen,
  onTogglePanel,
}: BoardToolbarProps) {
  const [filterMenuOpen, setFilterMenuOpen] = useState(false)
  const filterMenuRef = useRef<HTMLDivElement>(null)
  const filterTriggerRef = useRef<HTMLButtonElement>(null)

  const changedFileCount = useGitChangedFileCount(projectId)
  const projectChangesBadge = changedFileCount > 0 ? changedFileCount : undefined

  const mainTabItems = useMemo<readonly [TabItem<MainTab>, TabItem<MainTab>]>(
    () => [
      { id: 'board', label: 'Board' },
      { id: 'changes', label: 'Changes', badge: projectChangesBadge },
    ],
    [projectChangesBadge],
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

  return (
    <div className="flex h-10 shrink-0 items-center gap-3 border-b border-border px-3">
      <Tabs label="Board view" idPrefix="main" items={mainTabItems} value={mainTab} onChange={onMainTabChange} className="shrink-0 border-b-0" />

      <div ref={filterMenuRef} className="relative shrink-0">
        <Button
          ref={filterTriggerRef}
          variant="ghost"
          aria-haspopup="menu"
          aria-expanded={filterMenuOpen}
          onClick={() => setFilterMenuOpen((o) => !o)}
          className="h-7"
        >
          <Filter aria-hidden="true" className="size-3.5" />
          <span>Filter</span>
          {activeFilterCount > 0 && (
            <span className="rounded-pill bg-primary px-1.5 font-mono text-code text-primary-foreground">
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
                  onBoardFilterChange(opt.id)
                  setFilterMenuOpen(false)
                  onMainTabChange('board')
                }}
                className={`flex w-full cursor-pointer items-center justify-between rounded-input px-2.5 py-1.5 text-left text-ui transition-colors duration-150 hover:bg-muted ${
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
                    onResetFilters()
                    setFilterMenuOpen(false)
                  }}
                  className="flex w-full cursor-pointer items-center rounded-input px-2.5 py-1.5 text-left text-meta text-muted-foreground hover:bg-muted hover:text-foreground"
                >
                  Reset filters
                </button>
              </div>
            )}
          </div>
        )}
      </div>
      <div className="ml-auto flex items-center gap-1">
        {projectId && <ProjectBranchMenu projectId={projectId} />}
        <Button variant="icon" aria-label={panelOpen ? 'Close right panel' : 'Open right panel'} onClick={onTogglePanel} className="size-7">
          {panelOpen ? <PanelRightClose aria-hidden="true" className="size-4" /> : <PanelRightOpen aria-hidden="true" className="size-4" />}
        </Button>
      </div>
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

/** Board view canvas: clean toolbar (Board · Changes, Filter) + Kanban Board or lazy Changes workspace. */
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
  const [boardFilter, setBoardFilter] = useState<BoardFilter>('all')

  const filteredTickets = useFilteredTickets(projectId, boardFilter)
  const ticketsError = useTicketsError(projectId)

  const handleResetFilters = useCallback(() => {
    setBoardFilter('all')
  }, [])

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <BoardToolbar
        projectId={projectId}
        mainTab={mainTab}
        onMainTabChange={onMainTabChange}
        boardFilter={boardFilter}
        onBoardFilterChange={setBoardFilter}
        onResetFilters={handleResetFilters}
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
                  Dismiss
                </button>
              </p>
            )}
            {ticketsError && (
              <div className="px-4 pt-3">
                <CalmError message={ticketsError} actionLabel="Try again" onAction={() => refreshTickets(projectId)} />
              </div>
            )}
            <div className="min-h-0 flex-1">
              <Board
                projectId={projectId}
                tickets={filteredTickets}
                selectedId={selectedTicketId}
                onSelect={onSelectTicket}
                onOpenTerminal={onOpenTerminal}
                onMove={onMoveTicket}
                jiraConnected={jiraConnected}
                onLoadFromJira={onLoadFromJira}
                onConnectJira={jiraDisconnected ? onConnectJira : undefined}
              />
            </div>
          </div>
        )}
      </div>
      <div id="main-panel-changes" role="tabpanel" aria-labelledby="main-tab-changes" hidden={mainTab !== 'changes'}
        className={mainTab === 'changes' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}>
        {mainTab === 'changes' && !overlayOpen && (
          <div className="flex min-h-0 flex-1 flex-col">
            <Suspense fallback={<div className="flex flex-1 items-center justify-center text-ui text-muted-foreground">Loading changes…</div>}>
              <LazyChangesWorkspace currentProject={currentProject} onAddProject={onAddProject} />
            </Suspense>
          </div>
        )}
      </div>
    </div>
  )
})
