import { memo, useMemo, type ReactNode } from 'react'
import {
  Bot,
  ChevronDown,
  ChevronRight,
  FileText,
  GitBranch,
  GitCompare,
  Maximize2,
  Minimize2,
  Plus,
  Terminal,
} from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { isTerminalActive } from '../agents/terminalApi'
import { useTicketTerminals } from '../agents/useProjectTerminals'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { FileTree } from '../git/FileTree'
import { useActiveFileInView, useWorkspaceChanges } from '../git/diffStore'
import type { TicketDiffStats, WorkspaceFileChangeDto } from '../git/gitApi'
import { RightSidebarGitCard } from './RightSidebarGitCard'
import { WorkspaceTerminalPanel } from './WorkspaceTerminalPanel'
import { promoteTerminal, type RightSectionKey } from './workspaceLayoutStore'

const EMPTY_FILES: readonly WorkspaceFileChangeDto[] = []

export interface RightSidebarFileTreeContext {
  projectId: string
  ticketId: string
  selectedPath: string | null
  onSelectFile: (path: string) => void
}

export interface WorkspaceRightSidebarProps {
  projectId: string
  projectName?: string | null
  ticketId: string
  realtime: Realtime | null
  diffStats: TicketDiffStats
  selectedFilePath: string | null
  expandedSections: Record<RightSectionKey, boolean>
  terminalPromoted: boolean
  launchingShell: boolean
  shellError: string | null
  onToggleSection: (section: RightSectionKey) => void
  onSelectFile: (path: string) => void
  onLaunchShell: () => void
  onOpenAgentCli: () => void
  onPromoteTerminal: () => void
  onDemoteTerminal: () => void
  /** Optional FileTree override for custom test harnesses; defaults to folder-first `FileTree` backed by `diffStore`. */
  renderFileTree?: (ctx: RightSidebarFileTreeContext) => ReactNode
  /** Lazy TicketPanelContainer mounted only while the `Ticket` accordion is expanded. */
  ticketInfoPanel?: ReactNode
}

/**
 * Zone 4 — Collapsible `w-[300px]` Right Sidebar (`divide-y` vertical accordion stack):
 * 1. `Changes` (expanded default): Folder-first `FileTree` synced with `MultiFileDiffFeed` via `diffStore` & `useScrollSync`
 * 2. `Git` (expanded default): crisp white Repo card + separate white Working Branch card
 * 3. `Terminal` (collapsed default): strictly per-ticket shell/CLI with `+`, `Open in CLI`, and `⤢` Expand
 * 4. `Ticket` (collapsed default): Step progress, summary rows, Jira Requirements/AC, Advanced disclosure
 */
export const WorkspaceRightSidebar = memo(function WorkspaceRightSidebar({
  projectId,
  projectName = null,
  ticketId,
  realtime,
  diffStats,
  selectedFilePath,
  expandedSections,
  terminalPromoted,
  launchingShell,
  shellError,
  onToggleSection,
  onSelectFile,
  onLaunchShell,
  onOpenAgentCli,
  onPromoteTerminal,
  onDemoteTerminal,
  renderFileTree,
  ticketInfoPanel,
}: WorkspaceRightSidebarProps) {
  const workflow = useWorkflowCard(projectId, ticketId)
  const ticketTerminals = useTicketTerminals(projectId, ticketId)
  const activeTerminalCount = useMemo(
    () => ticketTerminals.filter((t) => isTerminalActive(t.status)).length,
    [ticketTerminals],
  )
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const canLaunchShell = hasWorkspace
  const workspaceChanges = useWorkspaceChanges(hasWorkspace ? ticketId : null)
  const activeFileInView = useActiveFileInView(hasWorkspace ? ticketId : null)
  const effectiveActiveFile = activeFileInView ?? selectedFilePath
  const treeFiles = hasWorkspace ? workspaceChanges.files : EMPTY_FILES

  const headerButtonClass =
    'flex h-9 w-full cursor-pointer items-center justify-between gap-2 px-3 text-left text-[13px] font-semibold text-foreground transition-colors duration-150 hover:bg-muted/60'

  return (
    <aside
      aria-label="Workspace sidebar"
      data-testid="workspace-right-sidebar"
      className="flex min-h-0 w-[300px] shrink-0 flex-col divide-y divide-border overflow-y-auto border-l border-border bg-surface"
    >
      {/* Accordion 1: Changes (expanded by default) */}
      <section aria-label="Changes section" className="flex flex-col">
        <button
          type="button"
          aria-expanded={expandedSections.changes}
          onClick={() => onToggleSection('changes')}
          className={headerButtonClass}
        >
          <span className="flex items-center gap-1.5">
            <GitCompare aria-hidden="true" className="size-3.5 text-muted-foreground" />
            <span>Changes</span>
            {diffStats.filesChanged > 0 && (
              <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[12px] font-medium text-muted-foreground">
                {diffStats.filesChanged}
              </span>
            )}
          </span>
          {expandedSections.changes ? (
            <ChevronDown aria-hidden="true" className="size-3.5 text-muted-foreground" />
          ) : (
            <ChevronRight aria-hidden="true" className="size-3.5 text-muted-foreground" />
          )}
        </button>

        {expandedSections.changes && (
          <div className="border-t border-border/60">
            {renderFileTree ? (
              renderFileTree({
                projectId,
                ticketId,
                selectedPath: effectiveActiveFile,
                onSelectFile,
              })
            ) : (
              <FileTree
                key={ticketId}
                files={treeFiles}
                activeFilePath={effectiveActiveFile}
                onSelectFile={onSelectFile}
                className="max-h-[280px]"
              />
            )}
          </div>
        )}
      </section>

      {/* Accordion 2: Git (expanded by default) */}
      <section aria-label="Git section" className="flex flex-col">
        <button
          type="button"
          aria-expanded={expandedSections.git}
          onClick={() => onToggleSection('git')}
          className={headerButtonClass}
        >
          <span className="flex items-center gap-1.5">
            <GitBranch aria-hidden="true" className="size-3.5 text-muted-foreground" />
            <span>Git</span>
          </span>
          {expandedSections.git ? (
            <ChevronDown aria-hidden="true" className="size-3.5 text-muted-foreground" />
          ) : (
            <ChevronRight aria-hidden="true" className="size-3.5 text-muted-foreground" />
          )}
        </button>

        {expandedSections.git && (
          <div className="border-t border-border/60">
            <RightSidebarGitCard
              key={ticketId}
              projectId={projectId}
              projectName={projectName}
              ticketId={ticketId}
              realtime={realtime}
            />
          </div>
        )}
      </section>

      {/* Accordion 3: Terminal (collapsed by default, strictly scoped to ticketId) */}
      <section aria-label="Terminal section" className="flex flex-col">
        <div className="flex h-9 items-center justify-between gap-1 pr-2">
          <button
            type="button"
            aria-expanded={expandedSections.terminal}
            onClick={() => {
              if (!terminalPromoted) {
                onPromoteTerminal()
                return
              }

              onToggleSection('terminal')
            }}
            className="flex h-full min-w-0 flex-1 cursor-pointer items-center gap-1.5 pl-3 text-left text-[13px] font-semibold text-foreground transition-colors duration-150 hover:bg-muted/60"
          >
            <Terminal aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
            <span>Terminal</span>
            {activeTerminalCount > 0 && (
              <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[12px] font-medium text-muted-foreground">
                {activeTerminalCount}
              </span>
            )}
          </button>

          <div className="flex shrink-0 items-center gap-0.5">
            <button
              type="button"
              disabled={!canLaunchShell || launchingShell}
              onClick={(e) => {
                e.stopPropagation()

                if (!terminalPromoted) {
                  onPromoteTerminal()
                }

                onLaunchShell()
              }}
              aria-label="New workspace shell"
              title="New workspace shell"
              className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
            >
              <Plus aria-hidden="true" className="size-3.5" />
            </button>

            <button
              type="button"
              onClick={(e) => {
                e.stopPropagation()

                if (canLaunchShell && !terminalPromoted) {
                  promoteTerminal(ticketId)
                }

                onOpenAgentCli()
              }}
              aria-label="Open in CLI"
              title="Open interactive agent CLI"
              className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              <Bot aria-hidden="true" className="size-3.5" />
            </button>

            <button
              type="button"
              onClick={(e) => {
                e.stopPropagation()

                if (terminalPromoted) {
                  onDemoteTerminal()
                } else {
                  onPromoteTerminal()
                }
              }}
              aria-label={terminalPromoted ? 'Collapse terminal to sidebar' : 'Expand terminal to main pane'}
              title={terminalPromoted ? 'Collapse terminal to sidebar' : 'Expand terminal to main pane'}
              className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              {terminalPromoted ? (
                <Minimize2 aria-hidden="true" className="size-3.5" />
              ) : (
                <Maximize2 aria-hidden="true" className="size-3.5" />
              )}
            </button>

            <button
              type="button"
              aria-label={expandedSections.terminal ? 'Collapse terminal section' : 'Expand terminal section'}
              onClick={() => onToggleSection('terminal')}
              className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              {expandedSections.terminal ? (
                <ChevronDown aria-hidden="true" className="size-3.5" />
              ) : (
                <ChevronRight aria-hidden="true" className="size-3.5" />
              )}
            </button>
          </div>
        </div>

        {expandedSections.terminal && (
          <div className="w-full min-w-0 border-t border-border/60">
            {terminalPromoted ? (
              <div className="flex items-center justify-between gap-2 px-3 py-2.5 text-[12px] text-muted-foreground">
                <span>Terminal expanded in workspace</span>
                <button
                  type="button"
                  onClick={onDemoteTerminal}
                  className="inline-flex h-6 cursor-pointer items-center gap-1 rounded-md border border-border bg-card px-2 text-[12px] font-medium text-foreground hover:bg-muted"
                >
                  <Minimize2 aria-hidden="true" className="size-3" />
                  <span>Restore</span>
                </button>
              </div>
            ) : (
              <WorkspaceTerminalPanel
                key={ticketId}
                projectId={projectId}
                ticketId={ticketId}
                realtime={realtime}
                promoted={false}
                canLaunchShell={canLaunchShell}
                launchingShell={launchingShell}
                launchError={shellError}
                onLaunchShell={onLaunchShell}
                onOpenAgentCli={onOpenAgentCli}
                onPromote={onPromoteTerminal}
              />
            )}
          </div>
        )}
      </section>

      {/* Accordion 4: Ticket (collapsed by default) */}
      <section aria-label="Ticket section" className="flex flex-col">
        <button
          type="button"
          aria-expanded={expandedSections.ticket}
          onClick={() => onToggleSection('ticket')}
          className={headerButtonClass}
        >
          <span className="flex items-center gap-1.5">
            <FileText aria-hidden="true" className="size-3.5 text-muted-foreground" />
            <span>Ticket</span>
          </span>
          {expandedSections.ticket ? (
            <ChevronDown aria-hidden="true" className="size-3.5 text-muted-foreground" />
          ) : (
            <ChevronRight aria-hidden="true" className="size-3.5 text-muted-foreground" />
          )}
        </button>

        {expandedSections.ticket && ticketInfoPanel && (
          <div className="flex max-h-[520px] min-h-0 flex-col overflow-y-auto border-t border-border/60 bg-background">
            {ticketInfoPanel}
          </div>
        )}
      </section>
    </aside>
  )
})
