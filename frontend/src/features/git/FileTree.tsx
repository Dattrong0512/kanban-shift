import {
  ChevronDown,
  ChevronRight,
  ChevronsDownUp,
  ChevronsUpDown,
  Folder,
  FolderOpen,
  Search,
  X,
} from 'lucide-react'
import { memo, useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import {
  buildFileTree,
  collectFileTreeFolderPaths,
  filterFileTree,
  getExpandedPathsForSearch,
  type FileTreeNode,
} from './fileTreeModel'
import { FileTypeIcon } from './fileTypeIcon'
import type { WorkspaceFileChangeDto } from './gitApi'

export interface FileTreeProps {
  files: readonly WorkspaceFileChangeDto[]
  activeFilePath?: string | null
  onSelectFile: (path: string) => void
  className?: string
}

const DEPTH_PADDING_CLASSES = [
  'pl-1.5',
  'pl-4',
  'pl-7',
  'pl-10',
  'pl-13',
  'pl-16',
  'pl-19',
  'pl-22',
  'pl-25',
] as const

function depthPaddingClass(depth: number): string {
  const clamped = Math.max(0, Math.min(DEPTH_PADDING_CLASSES.length - 1, depth))
  return DEPTH_PADDING_CLASSES[clamped]!
}

function fileNameToneClass(file: WorkspaceFileChangeDto): string {
  if (file.status === 'deleted') {
    return 'text-danger line-through'
  }

  if (file.status === 'added' || file.status === 'untracked') {
    return 'text-success'
  }

  if (file.status === 'conflicted') {
    return 'text-danger font-medium'
  }

  return 'text-foreground'
}

/** Folder-first workspace file tree with instant search filtering, expand/collapse all, and active-file scroll sync. */
export const FileTree = memo(function FileTree({
  files,
  activeFilePath = null,
  onSelectFile,
  className,
}: FileTreeProps) {
  const [query, setQuery] = useState('')
  const [collapsedFolders, setCollapsedFolders] = useState<Set<string>>(() => new Set())
  const treeRef = useRef<HTMLDivElement>(null)

  const fullTree = useMemo(() => buildFileTree(files), [files])
  const allFolderPaths = useMemo(() => collectFileTreeFolderPaths(fullTree), [fullTree])
  const hasSearch = query.trim().length > 0
  const searchExpandedFolders = useMemo(
    () => (hasSearch ? getExpandedPathsForSearch(fullTree, query) : new Set<string>()),
    [fullTree, hasSearch, query],
  )
  const visibleTree = useMemo(
    () => (hasSearch ? filterFileTree(fullTree, query) : fullTree),
    [fullTree, hasSearch, query],
  )

  const allCollapsed = allFolderPaths.length > 0 && allFolderPaths.every((folderPath) => collapsedFolders.has(folderPath))

  const toggleFolder = useCallback((folderPath: string) => {
    setCollapsedFolders((prev) => {
      const next = new Set(prev)

      if (next.has(folderPath)) {
        next.delete(folderPath)
      } else {
        next.add(folderPath)
      }

      return next
    })
  }, [])

  const handleToggleAllFolders = useCallback(() => {
    if (allCollapsed) {
      setCollapsedFolders(new Set())
      return
    }

    setCollapsedFolders(new Set(allFolderPaths))
  }, [allCollapsed, allFolderPaths])

  useEffect(() => {
    if (!activeFilePath || !treeRef.current) {
      return
    }

    const items = treeRef.current.querySelectorAll<HTMLButtonElement>('button[data-tree-file]')

    for (const button of items) {
      if (button.dataset.treeFile === activeFilePath) {
        button.scrollIntoView?.({ block: 'nearest' })
        break
      }
    }
  }, [activeFilePath])

  const handleTreeKeyDown = useCallback((event: KeyboardEvent<HTMLDivElement>) => {
    const container = treeRef.current

    if (!container) {
      return
    }

    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') {
      return
    }

    const buttons = [...container.querySelectorAll<HTMLButtonElement>('button[data-tree-row]')]

    if (buttons.length === 0) {
      return
    }

    const activeIdx = buttons.indexOf(document.activeElement as HTMLButtonElement)
    event.preventDefault()
    const delta = event.key === 'ArrowDown' ? 1 : -1
    const nextIdx =
      activeIdx < 0
        ? 0
        : Math.max(0, Math.min(buttons.length - 1, activeIdx + delta))
    buttons[nextIdx]?.focus()
  }, [])

  return (
    <div className={`flex min-h-0 flex-col bg-surface ${className ?? ''}`}>
      <div className="flex shrink-0 items-center gap-1.5 border-b border-border px-2 py-1.5">
        <div className="relative flex min-w-0 flex-1 items-center">
          <Search
            aria-hidden="true"
            className="pointer-events-none absolute left-2 size-3.5 text-muted-foreground"
          />
          <input
            type="text"
            value={query}
            onChange={(event) => setQuery(event.target.value)}
            placeholder="Filter files..."
            aria-label="Filter files"
            className="h-7 w-full rounded-[6px] border border-border bg-background pl-7 pr-6 font-sans text-[12.5px] text-foreground placeholder:text-muted-foreground"
          />
          {query.length > 0 && (
            <button
              type="button"
              onClick={() => setQuery('')}
              aria-label="Clear file filter"
              title="Clear file filter"
              className="absolute right-1 inline-flex size-5 cursor-pointer items-center justify-center rounded-[4px] text-muted-foreground hover:bg-muted hover:text-foreground"
            >
              <X aria-hidden="true" className="size-3" />
            </button>
          )}
        </div>

        <button
          type="button"
          onClick={handleToggleAllFolders}
          disabled={allFolderPaths.length === 0}
          aria-label={allCollapsed ? 'Expand all folders' : 'Collapse all folders'}
          title={allCollapsed ? 'Expand all folders' : 'Collapse all folders'}
          className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-[6px] border border-border bg-card text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-45"
        >
          {allCollapsed ? (
            <ChevronsUpDown aria-hidden="true" className="size-3.5" />
          ) : (
            <ChevronsDownUp aria-hidden="true" className="size-3.5" />
          )}
        </button>
      </div>

      <div
        ref={treeRef}
        role="tree"
        aria-label="Changed files"
        onKeyDown={handleTreeKeyDown}
        className="min-h-0 flex-1 overflow-y-auto px-1.5 py-1.5"
      >
        {files.length === 0 ? (
          <p className="px-2 py-4 text-center text-[13px] text-muted-foreground">No changes yet</p>
        ) : visibleTree.length === 0 ? (
          <div className="flex flex-col items-center gap-1.5 px-2 py-4 text-center text-[12.5px] text-muted-foreground">
            <p>No files match &ldquo;{query.trim()}&rdquo;</p>
            <button
              type="button"
              onClick={() => setQuery('')}
              className="cursor-pointer rounded-[6px] border border-border bg-card px-2 py-0.5 text-[12px] text-foreground hover:bg-muted"
            >
              Clear filter
            </button>
          </div>
        ) : (
          <FileTreeBranch
            nodes={visibleTree}
            collapsedFolders={collapsedFolders}
            searchExpandedFolders={searchExpandedFolders}
            hasSearch={hasSearch}
            activeFilePath={activeFilePath}
            onToggleFolder={toggleFolder}
            onSelectFile={onSelectFile}
          />
        )}
      </div>
    </div>
  )
})

function FileTreeBranch({
  nodes,
  collapsedFolders,
  searchExpandedFolders,
  hasSearch,
  activeFilePath,
  onToggleFolder,
  onSelectFile,
}: {
  nodes: readonly FileTreeNode[]
  collapsedFolders: ReadonlySet<string>
  searchExpandedFolders: ReadonlySet<string>
  hasSearch: boolean
  activeFilePath: string | null
  onToggleFolder: (folderPath: string) => void
  onSelectFile: (path: string) => void
}) {
  return (
    <ul role="group" className="flex flex-col gap-0.5">
      {nodes.map((node) => {
        if (node.kind === 'folder') {
          const isExpanded = hasSearch
            ? searchExpandedFolders.has(node.path) || !collapsedFolders.has(node.path)
            : !collapsedFolders.has(node.path)

          return (
            <li key={`folder:${node.path}`} role="treeitem" aria-expanded={isExpanded}>
              <button
                type="button"
                data-tree-row="folder"
                data-tree-folder={node.path}
                aria-expanded={isExpanded}
                onClick={() => onToggleFolder(node.path)}
                title={`${node.path}/ (${node.fileCount} ${node.fileCount === 1 ? 'file' : 'files'})`}
                className={`flex h-[26px] w-full cursor-pointer items-center gap-1.5 rounded-[5px] pr-2 text-left text-[12.5px] text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted/70 hover:text-foreground ${depthPaddingClass(node.depth)}`}
              >
                {isExpanded ? (
                  <ChevronDown aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                ) : (
                  <ChevronRight aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                )}
                {isExpanded ? (
                  <FolderOpen aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                ) : (
                  <Folder aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                )}
                <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-foreground">
                  {node.name}
                </span>
                <span className="shrink-0 font-mono text-[12px] tabular-nums text-muted-foreground">
                  {node.fileCount}
                </span>
              </button>

              {isExpanded && (
                <FileTreeBranch
                  nodes={node.children}
                  collapsedFolders={collapsedFolders}
                  searchExpandedFolders={searchExpandedFolders}
                  hasSearch={hasSearch}
                  activeFilePath={activeFilePath}
                  onToggleFolder={onToggleFolder}
                  onSelectFile={onSelectFile}
                />
              )}
            </li>
          )
        }

        const isActive = activeFilePath === node.path
        const file = node.file

        return (
          <li key={`file:${node.path}`} role="treeitem" aria-selected={isActive}>
            <button
              type="button"
              data-tree-row="file"
              data-tree-file={node.path}
              aria-current={isActive ? 'true' : undefined}
              onClick={() => onSelectFile(node.path)}
              title={file.oldPath ? `${file.oldPath} → ${file.path}` : file.path}
              className={`flex h-[26px] w-full cursor-pointer items-center gap-1.5 rounded-[5px] pr-2 text-left transition-colors duration-150 ease-out ${depthPaddingClass(node.depth)} ${
                isActive
                  ? 'bg-muted ring-1 ring-border'
                  : 'hover:bg-muted/60'
              }`}
            >
              <FileTypeIcon path={file.path} />
              <span className={`min-w-0 flex-1 truncate font-mono text-[12.5px] ${fileNameToneClass(file)}`}>
                {node.name}
              </span>
              {file.binary ? (
                <span className="shrink-0 font-mono text-[12px] text-muted-foreground">bin</span>
              ) : (
                <span className="flex shrink-0 items-center gap-1 font-mono text-[12px] tabular-nums">
                  {file.additions > 0 && <span className="text-success">+{file.additions}</span>}
                  {file.deletions > 0 && <span className="text-danger">-{file.deletions}</span>}
                  {file.additions === 0 && file.deletions === 0 && (
                    <span className="text-muted-foreground">0</span>
                  )}
                </span>
              )}
            </button>
          </li>
        )
      })}
    </ul>
  )
}
