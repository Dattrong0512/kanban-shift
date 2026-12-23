import { memo } from 'react'
import { Button } from '../shared/ui/Button'
import { ChangesPanel } from '../features/git/ChangesPanel'
import { useGitStatusState } from '../features/git/useGitStatus'
import type { Project } from '../lib/types'

export interface ChangesWorkspaceProps {
  currentProject: Project | null
  onAddProject?: () => void
}

/** Lazy-loaded Git changes of the project folder, shown when the Board toolbar's Changes tab is active. */
export const ChangesWorkspace = memo(function ChangesWorkspace({ currentProject, onAddProject }: ChangesWorkspaceProps) {
  const git = useGitStatusState(currentProject?.id ?? null)

  if (!currentProject) {
    return (
      <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground">
        <h2 className="font-serif text-heading font-medium leading-tight text-foreground">No project selected</h2>
        <p className="max-w-xs text-ui">Add a local Git repository to inspect diffs and working tree changes.</p>
        {onAddProject && (
          <Button variant="primary" onClick={onAddProject} className="mt-1">
            Add project
          </Button>
        )}
      </div>
    )
  }

  return <ChangesPanel key={currentProject.id} projectId={currentProject.id} rootPath={currentProject.repoPath} git={git} />
})
