import { setCheckoutDiffMode, type CheckoutView } from '../git/checkoutStore'
import { OptionPicker, type PickerOption } from '../../shared/ui/OptionPicker'
import { GitPanel } from '../git/GitPanel'
import type { DiffMode } from '../git/gitApi'
import { lazy, memo, Suspense, useCallback, useId, useRef, useState } from 'react'
import {
  ChevronDown,
  ChevronRight,
  GitBranch,
  GitCompare,
  Files,
} from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { ResizeHandle } from '../../shared/ui/ResizeHandle'
import { TabPanel, Tabs } from '../../shared/ui/Tabs'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { FileTree } from '../git/FileTree'
import { useActiveFileInView, useWorkspaceChanges } from '../git/diffStore'
import type { TicketDiffStats, WorkspaceFileChangeDto } from '../git/gitApi'
import { RightSidebarGitCard } from './RightSidebarGitCard'
import { RIGHT_SIDEBAR_WIDTH, type RightSectionKey } from './workspaceLayoutStore'

const LazyFileExplorer = lazy(() => import('../editor/FileExplorer').then((m) => ({ default: m.FileExplorer })))

const DIFF_MODES: readonly (PickerOption & { id: DiffMode })[] = [
  { id: 'current', label: 'Uncommitted changes' },
  { id: 'base', label: 'Branch against base' },
]

const EMPTY_FILES: readonly WorkspaceFileChangeDto[] = []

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
  checkoutView?: CheckoutView
  onSelectFile: (path: string, mode?: DiffMode) => void
  /** Opens a file of this checkout in its own tab. */
  onOpenFile: (path: string, checkoutId: string) => void
  onOpenPullRequest: (create: boolean) => void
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
  checkoutView,
  onSelectFile,
  onOpenFile,
  onOpenPullRequest,
}: WorkspaceRightSidebarProps) {
  const workflow = useWorkflowCard(projectId, ticketId)
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const workspaceChanges = useWorkspaceChanges(hasWorkspace ? ticketId : null)
  const activeFileInView = useActiveFileInView(hasWorkspace ? ticketId : null)
  const effectiveActiveFile = activeFileInView ?? selectedFilePath
  const treeFiles = hasWorkspace ? workspaceChanges.files : EMPTY_FILES

  const tabsId = useId()
  const [tab, setTab] = useState<'git' | 'files'>('git')
  const checkout = checkoutView?.checkout ?? null
  const asideRef = useRef<HTMLElement | null>(null)
  const handleDrag = useCallback((next: number) => {
    if (asideRef.current) {
      asideRef.current.style.width = `${next}px`
    }
  }, [])

  const headerButtonClass =
    'flex h-9 w-full cursor-pointer items-center justify-between gap-2 px-3 text-left text-ui font-semibold text-foreground transition-colors duration-150 hover:bg-muted/60'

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
      {checkoutView && checkout ? (
        <>
          <div className="shrink-0 px-3">
            <Tabs
              label="Sidebar"
              idPrefix={tabsId}
              value={tab}
              onChange={setTab}
              items={[
                { id: 'git', label: 'Git', icon: GitBranch },
                { id: 'files', label: 'Files', icon: Files },
              ]}
            />
          </div>
          <TabPanel idPrefix={tabsId} tabId="files" active={tab === 'files'} className="flex min-h-0 flex-1 flex-col">
            {checkout.missing ? (
              <p className="p-3 text-ui text-muted-foreground">The folder of this checkout is gone.</p>
            ) : (
              <Suspense fallback={<p className="p-3 text-ui text-muted-foreground">Loading files…</p>}>
                <LazyFileExplorer key={checkout.id} projectId={projectId} checkoutId={checkout.id} onOpenFile={(path) => onOpenFile(path, checkout.id)} />
              </Suspense>
            )}
          </TabPanel>
          <TabPanel idPrefix={tabsId} tabId="git" active={tab === 'git'} className="flex min-h-0 flex-1 flex-col divide-y divide-border">
            <div className="px-3 py-2">
              <div className="relative flex">
                <OptionPicker
                  id="git-diff-mode"
                  name="Show"
                  icon={GitCompare}
                  options={DIFF_MODES}
                  value={checkoutView.mode}
                  onChoose={(mode) => setCheckoutDiffMode(ticketId, mode as DiffMode)}
                />
              </div>
            </div>
            <GitPanel key={checkout.id} projectId={projectId} ticketId={ticketId}
              view={checkoutView} narrow={width < 310} onSelectFile={onSelectFile} onOpenPullRequest={onOpenPullRequest} />
          </TabPanel>
        </>
      ) : (
      <>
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
              <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-code font-medium text-muted-foreground">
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
            <FileTree
              key={ticketId}
              files={treeFiles}
              activeFilePath={effectiveActiveFile}
              onSelectFile={onSelectFile}
              className="max-h-[280px]"
            />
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

      </>
      )}
    </aside>
    </>
  )
})
