import { memo, useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent, type ReactNode } from 'react'
import { ChevronDown, ChevronRight, Folder, FolderGit2, FolderOpen, Minus, Plus, Undo2, type LucideIcon } from 'lucide-react'
import { changeRows, type ChangeFolderRow } from './changeTree'
import type { UndoRequest } from './checkoutStore'
import { sortDiffs } from './diffFiles'
import { statusLetterTone, statusWord } from './fileStatus'
import { FileTypeIcon } from './fileTypeIcon'
import type { DiffMode, FileChange, WorkspaceFileChangeDto } from './gitApi'
import { depthPaddingClass } from './treeIndent'

const NESTED_REPOSITORY = 'A nested Git repository cannot be changed from here.'
const FILE_LETTERS: Record<WorkspaceFileChangeDto['status'], string> = {
  added: 'A',
  modified: 'M',
  deleted: 'D',
  renamed: 'R',
  copied: 'C',
  untracked: 'A',
  conflicted: 'U',
}

interface ListedFile {
  path: string
  oldPath: string | null
  kind: FileChange['kind']
  letter: string
  nested?: boolean
}

function listed(files: readonly FileChange[], ...kinds: FileChange['kind'][]): ListedFile[] {
  return sortDiffs(files.filter((f) => kinds.includes(f.kind))).map((f) => ({
    path: f.path,
    oldPath: f.originalPath,
    kind: f.kind,
    letter: f.kind === 'untracked' ? 'A' : f.kind === 'conflicted' ? 'U' : f.kind === 'staged' ? f.indexStatus : f.worktreeStatus,
    nested: f.isNestedRepository,
  }))
}

/** Git needs both names of a renamed file. */
export const pathsOf = (file: Pick<ListedFile, 'path' | 'oldPath'>) => (file.oldPath && file.oldPath !== file.path ? [file.oldPath, file.path] : [file.path])

const isNew = (file: ListedFile) => file.kind === 'untracked' || file.letter === 'A'

function undoRequest(files: readonly ListedFile[], includeStaged: boolean): UndoRequest {
  return {
    tracked: files.filter((f) => !isNew(f)).map((f) => f.path),
    created: files.filter(isNew).map((f) => f.path),
    includeStaged,
  }
}

interface Props {
  /** The folder of the checkout, shown as the root of the tree. */
  rootPath: string
  files: readonly FileChange[]
  /** Every change of the branch against its base; null while the diff shows uncommitted files. */
  branchFiles: readonly WorkspaceFileChangeDto[] | null
  baseRef: string | null
  activePath: string | null
  /** Off when the panel around the list moves the selection with the arrow keys itself. */
  ownArrowKeys?: boolean
  /** Why nothing can be staged now, for example while an agent works in this folder. */
  stageBlocked: string | null
  onStage: (paths: string[], stage: boolean) => void
  /** Why nothing can be undone now. An agent at work does not block it. */
  undoBlocked: string | null
  /** Asks before it undoes these edits. */
  onUndo: (request: UndoRequest) => void
  onOpen: (path: string, mode: DiffMode) => void
}

/** The changed files of one checkout: conflicts, staged and unstaged, and the committed ones when the diff shows the whole branch. */
export const GitFileList = memo(function GitFileList({
  rootPath,
  files,
  branchFiles,
  baseRef,
  activePath,
  ownArrowKeys = true,
  stageBlocked,
  onStage,
  undoBlocked,
  onUndo,
  onOpen,
}: Props) {
  const listRef = useRef<HTMLDivElement>(null)
  const conflicts = useMemo(() => listed(files, 'conflicted'), [files])
  const staged = useMemo(() => listed(files, 'staged'), [files])
  const changed = useMemo(() => listed(files, 'unstaged', 'untracked'), [files])
  const branch = useMemo(
    () =>
      branchFiles?.map<ListedFile>((f) => ({
        path: f.path,
        oldPath: f.oldPath,
        kind: f.status === 'conflicted' ? 'conflicted' : 'staged',
        letter: FILE_LETTERS[f.status],
      })) ?? null,
    [branchFiles],
  )

  useEffect(() => {
    if (activePath) {
      listRef.current?.querySelector('[aria-current="true"]')?.scrollIntoView?.({ block: 'nearest' })
    }
  }, [activePath])

  const openCurrent = useCallback((path: string) => onOpen(path, 'current'), [onOpen])
  const openBase = useCallback((path: string) => onOpen(path, 'base'), [onOpen])

  const onKeyDown = (event: KeyboardEvent<HTMLDivElement>) => {
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') {
      return
    }

    const rows = [...(listRef.current?.querySelectorAll<HTMLElement>('ul:not([hidden]) button[data-tree-row]') ?? [])]
    const row = (document.activeElement as HTMLElement | null)?.closest('li')?.querySelector<HTMLElement>('button[data-tree-row]')
    const next = rows[(row ? rows.indexOf(row) : -1) + (event.key === 'ArrowDown' ? 1 : -1)]

    if (next) {
      event.preventDefault()
      next.focus()
    }
  }

  return (
    <div ref={listRef} role="group" aria-label="Changed files" onKeyDown={ownArrowKeys ? onKeyDown : undefined} className="flex flex-col gap-2 px-1.5 py-2">
      {conflicts.length > 0 && (
        <Section
          title="Conflicts"
          rootPath={rootPath}
          files={conflicts}
          activePath={activePath}
          stage
          blocked={stageBlocked}
          onStage={onStage}
          onOpen={openCurrent}
        />
      )}

      {staged.length > 0 && (
        <Section
          title="Staged changes"
          rootPath={rootPath}
          files={staged}
          activePath={activePath}
          stage={false}
          blocked={stageBlocked}
          onStage={onStage}
          undoBlocked={undoBlocked}
          onUndo={onUndo}
          onOpen={openCurrent}
        />
      )}

      {changed.length > 0 && (
        <Section
          title="Changes"
          rootPath={rootPath}
          files={changed}
          activePath={activePath}
          stage
          blocked={stageBlocked}
          onStage={onStage}
          undoBlocked={undoBlocked}
          onUndo={onUndo}
          onOpen={openCurrent}
        />
      )}

      {changed.length === 0 && (
        <details open className="px-1.5 text-meta">
          <summary className="cursor-pointer font-medium">Changes (0)</summary>
          <p className="py-1 pl-4 text-muted-foreground">There are no unstaged changes in the working directory.</p>
        </details>
      )}

      {branch && branch.length > 0 && (
        <Section title={baseRef ? `Branch vs ${baseRef}` : 'Branch vs base'} rootPath={rootPath} files={branch} activePath={activePath} onOpen={openBase} />
      )}
    </div>
  )
})

interface SectionProps {
  title: string
  rootPath: string
  files: readonly ListedFile[]
  activePath: string | null
  /** What the row buttons do: stage or unstage. Left out for files that cannot be moved. */
  stage?: boolean
  blocked?: string | null
  onStage?: (paths: string[], stage: boolean) => void
  undoBlocked?: string | null
  onUndo?: (request: UndoRequest) => void
  onOpen: (path: string) => void
}

function Section({ title, rootPath, files, activePath, stage, blocked = null, onStage, undoBlocked = null, onUndo, onOpen }: SectionProps) {
  const [expanded, setExpanded] = useState(true)
  const [closed, setClosed] = useState<ReadonlySet<string>>(() => new Set())
  const Chevron = expanded ? ChevronDown : ChevronRight
  const rows = useMemo(() => changeRows(files, rootPath, closed), [files, rootPath, closed])

  const toggle = (path: string) => {
    setClosed((prev) => {
      const next = new Set(prev)

      if (!next.delete(path)) {
        next.add(path)
      }

      return next
    })
  }

  // Staged rows go back to the last commit; the others keep what is staged.
  const undo = useCallback((group: readonly ListedFile[]) => onUndo?.(undoRequest(group, stage === false)), [onUndo, stage])
  const actions = (group: readonly ListedFile[], target: string, className = '') => {
    const movable = group.filter((f) => !f.nested)
    const nothing = movable.length === 0 ? NESTED_REPOSITORY : null
    return (
      <span className={`flex shrink-0 ${className}`}>
        {onUndo && (
          <RowButton
            label={target === 'all' ? 'Undo all changes' : `Undo changes in ${target}`}
            icon={Undo2}
            blocked={undoBlocked ?? nothing}
            onClick={() => undo(movable)}
          />
        )}
        {onStage && stage !== undefined && (
          <StageButton stage={stage} target={target} blocked={blocked ?? nothing} onClick={() => onStage(movable.flatMap(pathsOf), stage)} />
        )}
      </span>
    )
  }

  return (
    <section aria-label={title}>
      <h3 className="flex h-7 items-center gap-1 pl-1.5 text-meta font-semibold text-muted-foreground">
        <button type="button" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}
          className="flex min-w-0 flex-1 cursor-pointer items-center gap-1 font-medium text-foreground">
          <Chevron className="size-3.5 shrink-0" aria-hidden="true" />
          <span className="truncate">{title} ({files.length})</span>
        </button>
        {actions(files, 'all')}
      </h3>
      <ul hidden={!expanded}>
        {rows.map((row) =>
          row.kind === 'folder' ? (
            <FolderRow key={`folder:${row.path}`} row={row} closed={closed.has(row.path)} onToggle={toggle}>
              {row.path !== '' && actions(row.files, `${row.path}/`, 'opacity-0 group-focus-within:opacity-100 group-hover:opacity-100 pointer-coarse:opacity-100')}
            </FolderRow>
          ) : (
            <FileRow
              key={`${row.file.kind}:${row.file.path}`}
              path={row.file.path}
              oldPath={row.file.oldPath}
              kind={row.file.kind}
              letter={row.file.letter}
              nested={row.file.nested}
              name={row.name}
              depth={row.depth}
              active={row.file.path.replace(/\/+$/, '') === activePath?.replace(/\/+$/, '')}
              stage={stage}
              blocked={blocked}
              onStage={onStage}
              undoBlocked={undoBlocked}
              onUndo={onUndo ? undo : undefined}
              onOpen={onOpen}
            />
          ),
        )}
      </ul>
    </section>
  )
}

function FolderRow({ row, closed, onToggle, children }: {
  row: ChangeFolderRow<ListedFile>
  closed: boolean
  onToggle: (path: string) => void
  children: ReactNode
}) {
  const Chevron = closed ? ChevronRight : ChevronDown
  const Icon = row.path === '' ? FolderGit2 : closed ? Folder : FolderOpen
  return (
    <li className="group flex items-center rounded-control hover:bg-muted/60">
      <button
        type="button"
        data-tree-row
        aria-expanded={!closed}
        title={row.path || `${row.name} (repository folder)`}
        onClick={() => onToggle(row.path)}
        className={`flex h-6 min-w-0 flex-1 cursor-pointer items-center gap-1 text-left text-meta text-muted-foreground ${depthPaddingClass(row.depth)}`}
      >
        <Chevron aria-hidden="true" className="size-3.5 shrink-0" />
        <Icon aria-hidden="true" className="size-3.5 shrink-0" />
        <span className="truncate">{row.name}</span>
      </button>
      {children}
    </li>
  )
}

interface FileRowProps extends ListedFile, Pick<SectionProps, 'stage' | 'onStage' | 'onOpen'> {
  name: string
  depth: number
  active: boolean
  blocked: string | null
  undoBlocked: string | null
  onUndo?: (files: readonly ListedFile[]) => void
}

/** Takes plain values, so a refresh only draws the rows that changed. */
const FileRow = memo(function FileRow({
  path, oldPath, kind, letter, nested, name, depth, active, stage, blocked, onStage, undoBlocked, onUndo, onOpen,
}: FileRowProps) {
  const word = statusWord(kind, letter)
  const nothing = nested ? NESTED_REPOSITORY : null

  return (
    <li className={`group flex items-center rounded-control ${active ? 'bg-muted' : 'hover:bg-muted/60'}`}>
      <button
        type="button"
        data-tree-row
        data-file-path={path}
        aria-label={`${path}, ${word}`}
        aria-current={active ? 'true' : undefined}
        title={`${oldPath ? `${oldPath} → ${path}` : path} (${word})`}
        onClick={() => onOpen(path)}
        className={`flex h-6 min-w-0 flex-1 cursor-pointer items-center gap-1.5 text-left font-mono text-code ${depthPaddingClass(depth + 1)}`}
      >
        <FileTypeIcon path={path} />
        <span className={`min-w-0 flex-1 truncate text-foreground ${letter === 'D' ? 'line-through' : ''}`}>{name}</span>
      </button>
      {onUndo && (
        <RowButton
          label={`Undo changes in ${path}`}
          icon={Undo2}
          blocked={undoBlocked ?? nothing}
          onClick={() => onUndo([{ path, oldPath, kind, letter }])}
        />
      )}
      {onStage && stage !== undefined && (
        <StageButton stage={stage} target={path} blocked={blocked ?? nothing} onClick={() => onStage(pathsOf({ path, oldPath }), stage)} />
      )}
      <span aria-hidden="true" className={`w-5 shrink-0 text-center font-mono text-code font-semibold ${statusLetterTone(kind, letter)}`}>
        {letter}
      </span>
    </li>
  )
})

interface StageButtonProps {
  stage: boolean
  target: string
  blocked: string | null
  onClick: () => void
}

function StageButton({ stage, target, blocked, onClick }: StageButtonProps) {
  return <RowButton label={`${stage ? 'Stage' : 'Unstage'} ${target}`} icon={stage ? Plus : Minus} blocked={blocked} onClick={onClick} />
}

interface RowButtonProps {
  label: string
  icon: LucideIcon
  blocked: string | null
  onClick: () => void
}

function RowButton({ label, icon: Icon, blocked, onClick }: RowButtonProps) {
  return (
    <button
      type="button"
      aria-label={label}
      aria-disabled={blocked ? true : undefined}
      title={blocked ?? label}
      onClick={blocked ? undefined : onClick}
      className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground aria-disabled:cursor-not-allowed aria-disabled:text-muted-foreground/50"
    >
      <Icon aria-hidden="true" className="size-3.5" />
    </button>
  )
}
