import { lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState } from 'react'
import { Filter } from 'lucide-react'
import { Button } from '../shared/ui/Button'
import { InlineCodeText } from '../shared/ui/InlineCodeText'
import { Tabs, type TabItem } from '../shared/ui/Tabs'
import { Board } from '../features/board/Board'
import { getAgentSummariesSnapshot, getAgentSummariesStore } from '../features/board/useAgentSummaries'
import { getWorkflowCardsSnapshot, getWorkflowCardsStore, useWorkflowCard } from '../features/board/useWorkflowCards'
import { useGitChangedFileCount } from '../features/git/useGitStatus'
import { getTicketsSnapshot, getTicketsStore, useTicket } from '../features/tickets/useTickets'
import { TicketModelControl } from '../features/workflow/TicketModelControl'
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
  selectedTicketId: string | null
  boardFilter: BoardFilter
  onBoardFilterChange: (filter: BoardFilter) => void
  focusedColumn: Column | null
  onResetFilters: () => void
}

const BoardToolbar = memo(function BoardToolbar({
  projectId,
  mainTab,
  onMainTabChange,
  selectedTicketId,
  boardFilter,
  onBoardFilterChange,
  focusedColumn,
  onResetFilters,
}: BoardToolbarProps) {
  const [filterMenuOpen, setFilterMenuOpen] = useState(false)
  const filterMenuRef = useRef<HTMLDivElement>(null)
  const filterTriggerRef = useRef<HTMLButtonElement>(null)

  const selectedWorkflow = useWorkflowCard(projectId, selectedTicketId)
  const ticketBranch = selectedWorkflow?.column !== 'backlog' ? selectedWorkflow?.branch : null
  const changedFileCount = useGitChangedFileCount(ticketBranch ? null : projectId)
  const projectChangesBadge = !ticketBranch && changedFileCount > 0 ? changedFileCount : undefined
  const selectedTicket = useTicket(mainTab === 'changes' ? projectId : null, selectedTicketId)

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

  const activeFilterCount = (boardFilter !== 'all' ? 1 : 0) + (focusedColumn !== null ? 1 : 0)

  return (
    <div className="flex h-12 shrink-0 items-center gap-2 border-b border-border bg-surface px-3">
      <Tabs label="Board view" idPrefix="main" items={mainTabItems} value={mainTab} onChange={onMainTabChange} className="shrink-0 border-b-0" />

      <div ref={filterMenuRef} className="relative shrink-0">
        <Button
          ref={filterTriggerRef}
          variant="secondary"
          aria-haspopup="menu"
          aria-expanded={filterMenuOpen}
          onClick={() => setFilterMenuOpen((o) => !o)}
          className="h-8 px-3 text-[13px]"
        >
          <Filter aria-hidden="true" className="size-3.5" />
          <span>Filter</span>
          {activeFilterCount > 0 && (
            <span className="rounded-pill bg-primary px-1.5 font-mono text-[12px] text-primary-foreground">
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
                className={`flex w-full cursor-pointer items-center justify-between rounded-input px-2.5 py-1.5 text-left text-[13px] transition-colors duration-150 hover:bg-muted ${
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
                  className="flex w-full cursor-pointer items-center rounded-input px-2.5 py-1.5 text-left text-[12.5px] text-muted-foreground hover:bg-muted hover:text-foreground"
                >
                  Reset filters
                </button>
              </div>
            )}
          </div>
        )}
      </div>

      {selectedTicketId && (
        <TicketModelControl
          projectId={projectId}
          ticketId={selectedTicketId}
          workflow={selectedWorkflow}
        />
      )}

      {selectedTicket && mainTab === 'changes' && (
        <span className="ml-auto min-w-0 truncate font-mono text-[12.5px] text-muted-foreground" title={selectedTicket.title}>
          {selectedTicket.issueKey}
        </span>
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
  onSelectTicket: (ticketId: string) => void
  onOpenTerminal: (ticketId: string) => void
  onMoveTicket: (ticketId: string, target: Column) => void
  onLoadFromJira: () => void
  onConnectJira: () => void
  onAddProject?: () => void
}

/** Board view canvas above the terminal dock: toolbar (Board · Changes, filter, selected ticket model control) + Kanban Board or lazy Changes workspace. */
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
}: BoardWorkspaceProps) {
  const [boardFilter, setBoardFilter] = useState<BoardFilter>('all')
  const [focusedColumn, setFocusedColumn] = useState<Column | null>(null)

  const filteredTickets = useFilteredTickets(projectId, boardFilter)

  const handleResetFilters = useCallback(() => {
    setBoardFilter('all')
    setFocusedColumn(null)
  }, [])

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <BoardToolbar
        projectId={projectId}
        mainTab={mainTab}
        onMainTabChange={onMainTabChange}
        selectedTicketId={selectedTicketId}
        boardFilter={boardFilter}
        onBoardFilterChange={setBoardFilter}
        focusedColumn={focusedColumn}
        onResetFilters={handleResetFilters}
      />

      <div id="main-panel-board" role="tabpanel" aria-labelledby="main-tab-board" hidden={mainTab !== 'board'}
        className={mainTab === 'board' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}>
        {mainTab === 'board' && (
          <div className="flex min-h-0 flex-1 flex-col">
            {boardError && (
              <p role="alert" className="flex items-center gap-2 border-b border-border px-4 py-2 text-[13px] text-danger">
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
                focusedColumn={focusedColumn}
                onFocusColumn={setFocusedColumn}
              />
            </div>
          </div>
        )}
      </div>
      <div id="main-panel-changes" role="tabpanel" aria-labelledby="main-tab-changes" hidden={mainTab !== 'changes'}
        className={mainTab === 'changes' ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}>
        {mainTab === 'changes' && !overlayOpen && (
          <div className="flex min-h-0 flex-1 flex-col">
            <Suspense fallback={<div className="flex flex-1 items-center justify-center text-[13px] text-muted-foreground">Loading changes…</div>}>
              <LazyChangesWorkspace currentProject={currentProject} selectedTicketId={selectedTicketId} onAddProject={onAddProject} />
            </Suspense>
          </div>
        )}
      </div>
    </div>
  )
})
