import { memo, useCallback, useEffect, useMemo, useRef, type KeyboardEvent } from 'react'
import { CheckCircle2, Minus, Plus } from 'lucide-react'
import { sortDiffs } from './diffFiles'
import { statusLetterTone, statusWord } from './fileStatus'
import type { DiffMode, FileChange, WorkspaceFileChangeDto } from './gitApi'

const NESTED_REPOSITORY = 'A nested Git repository cannot be staged from here.'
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

    const rows = [...(listRef.current?.querySelectorAll<HTMLElement>('button[data-file-path]') ?? [])]
    const row = (document.activeElement as HTMLElement | null)?.closest('li')?.querySelector<HTMLElement>('button[data-file-path]')
    const next = rows[(row ? rows.indexOf(row) : -1) + (event.key === 'ArrowDown' ? 1 : -1)]

    if (next) {
      event.preventDefault()
      next.focus()
    }
  }

  const clean = files.length === 0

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
          onOpen={openCurrent}
        />
      )}

      {clean && (
        <p className="flex items-center gap-1.5 px-1.5 py-1 text-ui text-muted-foreground">
          <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
          <span>No uncommitted changes</span>
        </p>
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
  onOpen: (path: string) => void
}

function Section({ title, files, activePath, stage, blocked = null, onStage, onOpen }: SectionProps) {
  const movable = files.filter((f) => !f.nested)

  return (
    <section aria-label={title}>
      <h3 className="flex h-7 items-center gap-1 pl-1.5 text-meta font-semibold text-muted-foreground">
        <span className="min-w-0 truncate">
          {title} ({files.length})
        </span>
        {onStage && stage !== undefined && (
          <StageButton
            stage={stage}
            target="all"
            blocked={blocked ?? (movable.length === 0 ? NESTED_REPOSITORY : null)}
            onClick={() => onStage(movable.flatMap(pathsOf), stage)}
          />
        )}
      </h3>
      <ul>
        {files.map((file) => (
          <FileRow
            key={`${file.kind}:${file.path}`}
            path={file.path}
            oldPath={file.oldPath}
            kind={file.kind}
            letter={file.letter}
            nested={file.nested}
            active={file.path === activePath}
            stage={stage}
            blocked={blocked}
            onStage={onStage}
            onOpen={onOpen}
          />
        ))}
      </ul>
    </section>
  )
}

interface FileRowProps extends ListedFile, Pick<SectionProps, 'stage' | 'onStage' | 'onOpen'> {
  active: boolean
  blocked: string | null
}

/** Takes plain values, so a refresh only draws the rows that changed. */
const FileRow = memo(function FileRow({ path, oldPath, kind, letter, nested, active, stage, blocked, onStage, onOpen }: FileRowProps) {
  const clean = path.replace(/\/+$/, '')
  const slash = clean.lastIndexOf('/')
  const word = statusWord(kind, letter)

  return (
    <li className={`flex items-center rounded-control ${active ? 'bg-muted' : 'hover:bg-muted/60'}`}>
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
  const label = `${stage ? 'Stage' : 'Unstage'} ${target}`
  const Icon = stage ? Plus : Minus

  return (
    <button
      type="button"
      aria-label={label}
      aria-disabled={blocked ? true : undefined}
      title={blocked ?? label}
      onClick={blocked ? undefined : onClick}
      className="ml-auto inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
    >
      <Icon aria-hidden="true" className="size-3.5" />
    </button>
  )
}
