import { memo, useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import { ChevronDown, ChevronRight, Minus, Plus, Undo2, type LucideIcon } from 'lucide-react'
import { sortDiffs } from './diffFiles'
import { statusLetterTone, statusWord } from './fileStatus'
import type { DiffMode, FileChange, WorkspaceFileChangeDto } from './gitApi'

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

interface Props {
  files: readonly FileChange[]
  /** Every change of the branch against its base; null while the diff shows uncommitted files. */
  branchFiles: readonly WorkspaceFileChangeDto[] | null
  baseRef: string | null
  activePath: string | null
  /** Why nothing can be staged now, for example while an agent works in this folder. */
  stageBlocked: string | null
  onStage: (paths: string[], stage: boolean) => void
  /** Asks before it undoes the unstaged edits of these files. */
  onDiscard: (paths: string[]) => void
  onOpen: (path: string, mode: DiffMode) => void
}

/** The changed files of one checkout: conflicts, staged and unstaged, and the committed ones when the diff shows the whole branch. */
export const GitFileList = memo(function GitFileList({
  files,
  branchFiles,
  baseRef,
  activePath,
  stageBlocked,
  onStage,
  onDiscard,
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

    const rows = [...(listRef.current?.querySelectorAll<HTMLElement>('ul:not([hidden]) button[data-file-path]') ?? [])]
    const row = (document.activeElement as HTMLElement | null)?.closest('li')?.querySelector<HTMLElement>('button[data-file-path]')
    const next = rows[(row ? rows.indexOf(row) : -1) + (event.key === 'ArrowDown' ? 1 : -1)]

    if (next) {
      event.preventDefault()
      next.focus()
    }
  }


  return (
    <div ref={listRef} role="group" aria-label="Changed files" onKeyDown={onKeyDown} className="flex flex-col gap-2 px-1.5 py-2">
      {conflicts.length > 0 && <Section title="Conflicts" files={conflicts} activePath={activePath} onOpen={openCurrent} />}

      {staged.length > 0 && (
        <Section
          title="Staged changes"
          files={staged}
          activePath={activePath}
          stage={false}
          blocked={stageBlocked}
          onStage={onStage}
          onOpen={openCurrent}
        />
      )}

      {changed.length > 0 && (
        <Section
          title="Changes"
          files={changed}
          activePath={activePath}
          stage
          blocked={stageBlocked}
          onStage={onStage}
          onDiscard={onDiscard}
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
        <Section title={baseRef ? `Branch vs ${baseRef}` : 'Branch vs base'} files={branch} activePath={activePath} onOpen={openBase} />
      )}
    </div>
  )
})

interface SectionProps {
  title: string
  files: readonly ListedFile[]
  activePath: string | null
  /** What the row buttons do: stage or unstage. Left out for files that cannot be moved. */
  stage?: boolean
  blocked?: string | null
  onStage?: (paths: string[], stage: boolean) => void
  onDiscard?: (paths: string[]) => void
  onOpen: (path: string) => void
}

function Section({ title, files, activePath, stage, blocked = null, onStage, onDiscard, onOpen }: SectionProps) {
  const [expanded, setExpanded] = useState(true)
  const Chevron = expanded ? ChevronDown : ChevronRight
  const movable = files.filter((f) => !f.nested)
  const allBlocked = blocked ?? (movable.length === 0 ? NESTED_REPOSITORY : null)

  return (
    <section aria-label={title}>
      <h3 className="flex h-7 items-center gap-1 pl-1.5 text-meta font-semibold text-muted-foreground">
        <button type="button" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}
          className="flex min-w-0 cursor-pointer items-center gap-1 font-medium text-foreground">
          <Chevron className="size-3.5 shrink-0" aria-hidden="true" />
          <span className="truncate">{title} ({files.length})</span>
        </button>
        <span className="ml-auto flex shrink-0">
          {onDiscard && (
            <RowButton label="Discard all changes" icon={Undo2} blocked={allBlocked} onClick={() => onDiscard(movable.map((f) => f.path))} />
          )}
          {onStage && stage !== undefined && (
            <StageButton stage={stage} target="all" blocked={allBlocked} onClick={() => onStage(movable.flatMap(pathsOf), stage)} />
          )}
        </span>
      </h3>
      <ul hidden={!expanded}>
        {files.map((file) => (
          <FileRow
            key={`${file.kind}:${file.path}`}
            path={file.path}
            oldPath={file.oldPath}
            kind={file.kind}
            letter={file.letter}
            nested={file.nested}
            active={file.path.replace(/\/+$/, '') === activePath?.replace(/\/+$/, '')}
            stage={stage}
            blocked={blocked}
            onStage={onStage}
            onDiscard={onDiscard}
            onOpen={onOpen}
          />
        ))}
      </ul>
    </section>
  )
}

interface FileRowProps extends ListedFile, Pick<SectionProps, 'stage' | 'onStage' | 'onDiscard' | 'onOpen'> {
  active: boolean
  blocked: string | null
}

/** Takes plain values, so a refresh only draws the rows that changed. */
const FileRow = memo(function FileRow({ path, oldPath, kind, letter, nested, active, stage, blocked, onStage, onDiscard, onOpen }: FileRowProps) {
  const clean = path.replace(/\/+$/, '')
  const slash = clean.lastIndexOf('/')
  const word = statusWord(kind, letter)

  return (
    <li className={`group flex items-center rounded-control ${active ? 'bg-muted' : 'hover:bg-muted/60'}`}>
      <button
        type="button"
        data-file-path={path}
        aria-label={`${path}, ${word}`}
        aria-current={active ? 'true' : undefined}
        title={`${oldPath ? `${oldPath} → ${path}` : path} (${word})`}
        onClick={() => onOpen(path)}
        className="flex h-[26px] min-w-0 flex-1 cursor-pointer items-center gap-1.5 pl-1.5 text-left font-mono text-code"
      >
        <span aria-hidden="true" className={`w-3 shrink-0 font-semibold ${statusLetterTone(kind, letter)}`}>
          {letter}
        </span>
        <span className={`max-w-[75%] shrink-0 truncate text-foreground ${letter === 'D' ? 'line-through' : ''}`}>{clean.slice(slash + 1)}</span>
        <span className="min-w-0 truncate text-muted-foreground">{slash > 0 ? clean.slice(0, slash) : ''}</span>
      </button>
      {onDiscard && (
        <RowButton
          label={`Discard changes in ${path}`}
          icon={Undo2}
          blocked={blocked ?? (nested ? NESTED_REPOSITORY : null)}
          onClick={() => onDiscard([path])}
          className="opacity-0 group-focus-within:opacity-100 group-hover:opacity-100 pointer-coarse:opacity-100"
        />
      )}
      {onStage && stage !== undefined && (
        <StageButton
          stage={stage}
          target={path}
          blocked={blocked ?? (nested ? NESTED_REPOSITORY : null)}
          onClick={() => onStage(pathsOf({ path, oldPath }), stage)}
        />
      )}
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
  className?: string
}

function RowButton({ label, icon: Icon, blocked, onClick, className = '' }: RowButtonProps) {
  return (
    <button
      type="button"
      aria-label={label}
      aria-disabled={blocked ? true : undefined}
      title={blocked ?? label}
      onClick={blocked ? undefined : onClick}
      className={`inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground aria-disabled:cursor-not-allowed aria-disabled:text-muted-foreground/50 ${className}`}
    >
      <Icon aria-hidden="true" className="size-3.5" />
    </button>
  )
}
