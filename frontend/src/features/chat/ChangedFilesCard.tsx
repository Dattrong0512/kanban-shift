import { useState } from 'react'
import { ChevronRight, FileDiff, FileMinus, FilePen, FilePlus, Loader2, type LucideIcon } from 'lucide-react'
import type { WorkspaceFileChangeDto } from '../git/gitApi'
import type { LineChange } from './toolActivity'

export type ChangedFile = Pick<WorkspaceFileChangeDto, 'path' | 'status' | 'additions' | 'deletions'>

const SHOWN = 5

const ICONS: Partial<Record<ChangedFile['status'], { icon: LucideIcon; label: string }>> = {
  added: { icon: FilePlus, label: 'New' },
  untracked: { icon: FilePlus, label: 'New' },
  deleted: { icon: FileMinus, label: 'Deleted' },
}

export function LineCounts({ lines }: { lines: LineChange | null }) {
  return lines && lines.added + lines.removed > 0 ? (
    <span className="inline-flex shrink-0 items-center gap-1 font-mono text-code tabular-nums">
      <span className="text-success">+{lines.added}</span>
      <span className="text-danger">−{lines.removed}</span>
    </span>
  ) : null
}

/** The changed files of the workspace at the end of the chat. It follows Git while the agent works, whichever CLI that is. */
export function ChangedFilesCard({ files, live, onOpenFile }: { files: readonly ChangedFile[]; live: boolean; onOpenFile?: (path: string) => void }) {
  const [all, setAll] = useState(false)
  const shown = all ? files : files.slice(0, SHOWN)
  const lines = { added: files.reduce((n, f) => n + f.additions, 0), removed: files.reduce((n, f) => n + f.deletions, 0) }

  return (
    <section aria-label="Changed files" className="overflow-hidden rounded-card border border-border bg-card">
      <header className="flex items-center gap-2 border-b border-border px-3.5 py-2 text-ui">
        {live ? (
          <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
        ) : (
          <FileDiff aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
        )}
        <h3 className="font-medium text-foreground">
          {files.length} {files.length === 1 ? 'file' : 'files'} changed
        </h3>
        <LineCounts lines={lines} />
        {live && <span className="ml-auto text-meta text-muted-foreground">Live</span>}
      </header>
      <ul>
        {shown.map((file) => {
          const slash = file.path.lastIndexOf('/')
          const { icon: Icon, label } = ICONS[file.status] ?? { icon: FilePen, label: 'Changed' }
          return (
            <li key={file.path}>
              <button
                type="button"
                onClick={() => onOpenFile?.(file.path)}
                title={`Show the changes in ${file.path}`}
                className="group flex w-full cursor-pointer items-center gap-2 px-3.5 py-1.5 text-left text-ui transition-colors duration-150 hover:bg-muted"
              >
                <Icon aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                <span className="sr-only">{label}: </span>
                <span className="shrink-0 text-foreground">{file.path.slice(slash + 1)}</span>
                <span className="min-w-0 flex-1 truncate text-meta text-muted-foreground">{file.path.slice(0, slash + 1)}</span>
                <LineCounts lines={{ added: file.additions, removed: file.deletions }} />
                <ChevronRight aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground opacity-60 group-hover:opacity-100" />
              </button>
            </li>
          )
        })}
      </ul>
      {files.length > SHOWN && (
        <button
          type="button"
          aria-expanded={all}
          onClick={() => setAll((prev) => !prev)}
          className="w-full cursor-pointer border-t border-border px-3.5 py-1.5 text-left text-meta text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
        >
          {all ? 'Show less' : `Show ${files.length - SHOWN} more`}
        </button>
      )}
    </section>
  )
}
