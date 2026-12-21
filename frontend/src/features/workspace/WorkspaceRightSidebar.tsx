import { memo, useMemo, type ReactNode } from 'react'
import {
  Bot,
  ChevronDown,
  ChevronRight,
  FileCode2,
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
import type { FileChange, TicketDiffStats } from '../git/gitApi'
import { useGitStatus } from '../git/useGitStatus'
import { RightSidebarGitCard } from './RightSidebarGitCard'
import { WorkspaceTerminalPanel } from './WorkspaceTerminalPanel'
import type { RightSectionKey } from './workspaceLayoutStore'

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
  /** Integration slot for `fe-diff-engine`'s folder-first FileTree. */
  renderFileTree?: (ctx: RightSidebarFileTreeContext) => ReactNode
  /** Lazy TicketPanelContainer mounted only while the `Ticket` accordion is expanded. */
  ticketInfoPanel?: ReactNode
}

function fileBadge(file: FileChange): { letter: string; tone: string } {
  if (file.kind === 'conflicted') {
    return { letter: '!', tone: 'text-danger' }
  }

  if (file.kind === 'untracked') {
    return { letter: 'U', tone: 'text-success' }
  }

  const code = file.indexStatus !== ' ' && file.indexStatus !== '?' ? file.indexStatus : file.worktreeStatus

  if (code === 'D') {
    return { letter: 'D', tone: 'text-danger' }
  }

  if (code === 'A') {
    return { letter: 'A', tone: 'text-success' }
  }

  if (code === 'R') {
    return { letter: 'R', tone: 'text-running' }
  }

  return { letter: 'M', tone: 'text-warning' }
}

function splitPath(path: string): { name: string; dir: string } {
  const normalized = path.replace(/\\/g, '/')
  const idx = normalized.lastIndexOf('/')

  if (idx < 0) {
    return { name: normalized, dir: '' }
  }

  return {
    name: normalized.slice(idx + 1),
    dir: normalized.slice(0, idx),
  }
}

const FallbackFileList = memo(function FallbackFileList({
  projectId,
  ticketId,
  realtime,
  selectedPath,
  onSelectFile,
}: {
  projectId: string
  ticketId: string
  realtime: Realtime | null
  selectedPath: string | null
  onSelectFile: (path: string) => void
}) {
  const workflow = useWorkflowCard(projectId, ticketId)
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const git = useGitStatus(hasWorkspace ? projectId : null, realtime, hasWorkspace ? ticketId : undefined)

  const uniqueFiles = useMemo(() => {
    if (!git.status || git.status.files.length === 0) {
      return []
    }

    const byPath = new Map<string, FileChange>()

    for (const file of git.status.files) {
      if (!byPath.has(file.path)) {
        byPath.set(file.path, file)
      }
    }

    return Array.from(byPath.values()).sort((a, b) => a.path.localeCompare(b.path))
  }, [git.status])

  if (uniqueFiles.length === 0) {
    return <p className="px-3 py-3 text-[12.5px] text-muted-foreground">No changed files</p>
  }

  return (
    <ul role="list" aria-label="Changed files" className="flex max-h-[240px] flex-col overflow-y-auto py-1">
      {uniqueFiles.map((file) => {
        const { name, dir } = splitPath(file.path)
        const badge = fileBadge(file)
        const selected = selectedPath === file.path

        return (
          <li key={file.path}>
            <button
              type="button"
              onClick={() => onSelectFile(file.path)}
              title={file.path}
              className={`flex h-7 w-full cursor-pointer items-center gap-2 px-3 text-left text-[12.5px] transition-colors duration-150 ${
                selected
                  ? 'bg-muted font-medium text-foreground'
                  : 'text-foreground hover:bg-muted/60'
              }`}
            >
              <FileCode2 aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
              <span className="min-w-0 flex-1 truncate">
                <span>{name}</span>
                {dir && <span className="ml-1.5 text-[11.5px] text-muted-foreground">{dir}</span>}
              </span>
              <span className={`shrink-0 font-mono text-[11.5px] font-semibold ${badge.tone}`}>
                {badge.letter}
              </span>
            </button>
          </li>
        )
      })}
    </ul>
  )
})

/**
 * Zone 4 — Collapsible `w-[300px]` Right Sidebar (`divide-y` vertical accordion stack):
 * 1. `Changes` (expanded default): File tree slot / file list with +A -D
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
  const canLaunchShell = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)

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
              <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[11.5px] font-medium text-muted-foreground">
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
                selectedPath: selectedFilePath,
                onSelectFile,
              })
            ) : (
              <FallbackFileList
                projectId={projectId}
                ticketId={ticketId}
                realtime={realtime}
                selectedPath={selectedFilePath}
                onSelectFile={onSelectFile}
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
            onClick={() => onToggleSection('terminal')}
            className="flex h-full min-w-0 flex-1 cursor-pointer items-center gap-1.5 pl-3 text-left text-[13px] font-semibold text-foreground transition-colors duration-150 hover:bg-muted/60"
          >
            <Terminal aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
            <span>Terminal</span>
            {activeTerminalCount > 0 && (
              <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[11.5px] font-medium text-muted-foreground">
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
          <div className="border-t border-border/60">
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
                projectId={projectId}
                ticketId={ticketId}
                realtime={realtime}
                promoted={false}
                canLaunchShell={canLaunchShell}
                launchingShell={launchingShell}
                launchError={shellError}
                onLaunchShell={onLaunchShell}
                onOpenAgentCli={onOpenAgentCli}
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
