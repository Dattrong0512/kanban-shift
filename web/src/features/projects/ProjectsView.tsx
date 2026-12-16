import { useState } from 'react'
import { AlertTriangle, FolderGit2, GitBranch, Plus, Trash2 } from 'lucide-react'
import type { Project } from '../../lib/types'

interface Props {
  projects: Project[]
  currentId: string | null
  onAdd: () => void
  onRemove: (id: string) => Promise<void>
}

/** Projects page: list + remove. Removing never deletes source files (plan §13). */
export function ProjectsView({ projects, currentId, onAdd, onRemove }: Props) {
  const [confirming, setConfirming] = useState<string | null>(null)
  return (
    <div className="mx-auto flex max-w-[880px] flex-col gap-3 p-6">
      <div className="flex items-center">
        <h1 className="font-serif text-[24px] font-medium leading-tight">Projects</h1>
        <button
          type="button"
          onClick={onAdd}
          className="ml-auto inline-flex h-8 items-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground hover:opacity-90"
        >
          <Plus aria-hidden="true" className="size-4" /> Add project
        </button>
      </div>
      {projects.length === 0 && <p className="text-muted-foreground">No projects yet.</p>}
      <ul className="flex flex-col gap-2">
        {projects.map((p) => (
          <li key={p.id} className={`rounded-card border bg-surface p-3 ${p.id === currentId ? 'border-primary' : 'border-border'}`}>
            <div className="flex items-center gap-2">
              <FolderGit2 aria-hidden="true" className="size-4 text-muted-foreground" />
              <span className="font-semibold">{p.name}</span>
              {p.currentBranch && (
                <span className="inline-flex items-center gap-1 font-mono text-[12px] text-muted-foreground">
                  <GitBranch aria-hidden="true" className="size-3.5" />
                  {p.currentBranch}
                </span>
              )}
              <span className="ml-auto">
                {confirming === p.id ? (
                  <span className="inline-flex items-center gap-2">
                    <span className="text-[12px] text-muted-foreground">Remove from KanbanShift? Files stay on disk.</span>
                    <button
                      type="button"
                      onClick={() => void onRemove(p.id).finally(() => setConfirming(null))}
                      className="h-7 rounded-card bg-danger px-2 text-[12px] font-semibold text-white"
                    >
                      Remove
                    </button>
                    <button type="button" onClick={() => setConfirming(null)} className="h-7 rounded-card border border-border px-2 text-[12px]">
                      Cancel
                    </button>
                  </span>
                ) : (
                  <button
                    type="button"
                    aria-label={`Remove ${p.name}`}
                    title="Remove project"
                    onClick={() => setConfirming(p.id)}
                    className="inline-flex size-7 items-center justify-center rounded-card text-muted-foreground hover:bg-muted hover:text-danger"
                  >
                    <Trash2 aria-hidden="true" className="size-4" />
                  </button>
                )}
              </span>
            </div>
            <code className="mt-1 block truncate font-mono text-[12px] text-muted-foreground">{p.repoPath}</code>
            {p.inSyncedFolder && (
              <p className="mt-1 inline-flex items-center gap-1 text-[12px] text-warning">
                <AlertTriangle aria-hidden="true" className="size-3.5" /> Inside a synced folder (OneDrive/Dropbox): consider moving the
                repository to e.g. C:\src for reliable Git and worktrees.
              </p>
            )}
          </li>
        ))}
      </ul>
    </div>
  )
}
