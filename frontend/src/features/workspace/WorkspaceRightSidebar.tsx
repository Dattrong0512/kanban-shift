import { memo, useCallback, useRef, type ReactNode } from 'react'
import {
  ChevronDown,
  ChevronRight,
  GitBranch,
  Files,
} from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { ResizeHandle } from '../../shared/ui/ResizeHandle'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { FileTree } from '../git/FileTree'
import { useActiveFileInView, useWorkspaceChanges } from '../git/diffStore'
import type { TicketDiffStats, WorkspaceFileChangeDto } from '../git/gitApi'
import { RightSidebarGitCard } from './RightSidebarGitCard'
import { RIGHT_SIDEBAR_WIDTH, type RightSectionKey } from './workspaceLayoutStore'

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
  width: number
  onWidthChange: (width: number) => void
  onToggleSection: (section: RightSectionKey) => void
  onSelectFile: (path: string) => void
  /** Optional FileTree override for custom test harnesses; defaults to folder-first `FileTree` backed by `diffStore`. */
  renderFileTree?: (ctx: RightSidebarFileTreeContext) => ReactNode
}

/** Zone 4: changed files and Git, resizable from its left edge. */
export const WorkspaceRightSidebar = memo(function WorkspaceRightSidebar({
  projectId,
  projectName = null,
  ticketId,
  realtime,
  diffStats,
  selectedFilePath,
  expandedSections,
  width,
  onWidthChange,
  onToggleSection,
  onSelectFile,
  renderFileTree,
}: WorkspaceRightSidebarProps) {
  const workflow = useWorkflowCard(projectId, ticketId)
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const workspaceChanges = useWorkspaceChanges(hasWorkspace ? ticketId : null)
  const activeFileInView = useActiveFileInView(hasWorkspace ? ticketId : null)
  const effectiveActiveFile = activeFileInView ?? selectedFilePath
  const treeFiles = hasWorkspace ? workspaceChanges.files : EMPTY_FILES

  const asideRef = useRef<HTMLElement | null>(null)
  const handleDrag = useCallback((next: number) => {
    if (asideRef.current) {
      asideRef.current.style.width = `${next}px`
    }
  }, [])

  const headerButtonClass =
    'flex h-9 w-full cursor-pointer items-center justify-between gap-2 px-3 text-left text-[13px] font-semibold text-foreground transition-colors duration-150 hover:bg-muted/60'

  return (
    <>
      <ResizeHandle
        label="Resize files and Git"
        value={width}
        min={RIGHT_SIDEBAR_WIDTH.min}
        max={RIGHT_SIDEBAR_WIDTH.max}
        onDrag={handleDrag}
        onChange={onWidthChange}
      />
      <aside
        ref={(el) => {
          asideRef.current = el

          if (el) {
            el.style.width = `${width}px`
          }
        }}
      aria-label="Workspace sidebar"
      data-testid="workspace-right-sidebar"
      className="flex min-h-0 shrink-0 flex-col divide-y divide-border overflow-y-auto bg-surface"
      >
      <section aria-label="Files section" className="flex flex-col">
        <button
          type="button"
          aria-expanded={expandedSections.files}
          onClick={() => onToggleSection('files')}
          className={headerButtonClass}
        >
          <span className="flex items-center gap-1.5">
            <Files aria-hidden="true" className="size-3.5 text-muted-foreground" />
            <span>Files</span>
            {diffStats.filesChanged > 0 && (
              <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[12px] font-medium text-muted-foreground">
                {diffStats.filesChanged}
              </span>
            )}
          </span>
          {expandedSections.files ? (
            <ChevronDown aria-hidden="true" className="size-3.5 text-muted-foreground" />
          ) : (
            <ChevronRight aria-hidden="true" className="size-3.5 text-muted-foreground" />
          )}
        </button>

        {expandedSections.files && (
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

    </aside>
    </>
  )
})
