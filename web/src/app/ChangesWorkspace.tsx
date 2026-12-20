import { memo } from 'react'
import { Button } from '../components/Button'
import { useWorkflowCard } from '../features/board/useWorkflowCards'
import { ChangesPanel, TicketChanges } from '../features/git/ChangesPanel'
import { useGitStatusState } from '../features/git/useGitStatus'
import type { Project } from '../lib/types'

export interface ChangesWorkspaceProps {
  currentProject: Project | null
  selectedTicketId: string | null
  onAddProject?: () => void
}

/** Lazy-loaded Git changes workspace shown when the Board toolbar's Changes tab is active. */
export const ChangesWorkspace = memo(function ChangesWorkspace({
  currentProject,
  selectedTicketId,
  onAddProject,
}: ChangesWorkspaceProps) {
  const projectId = currentProject?.id ?? null
  const git = useGitStatusState(projectId)
  const selectedWorkflow = useWorkflowCard(projectId, selectedTicketId)
  const ticketBranch = selectedWorkflow?.column !== 'backlog' ? selectedWorkflow?.branch : null

  if (!currentProject) {
    return (
      <div className="flex flex-1 flex-col items-center justify-center gap-2 p-6 text-center text-muted-foreground">
        <h2 className="font-serif text-[24px] font-medium leading-tight text-foreground">No project selected</h2>
        <p className="max-w-xs text-[13px]">Add a local Git repository to inspect diffs and working tree changes.</p>
        {onAddProject && (
          <Button variant="primary" onClick={onAddProject} className="mt-1">
            Add project
          </Button>
        )}
      </div>
    )
  }

  if (selectedTicketId && ticketBranch) {
    return (
      <TicketChanges
        key={selectedTicketId}
        projectId={currentProject.id}
        ticketId={selectedTicketId}
        branch={ticketBranch}
        running={selectedWorkflow?.substate === 'running'}
      />
    )
  }

  return <ChangesPanel key={currentProject.id} projectId={currentProject.id} git={git} />
})
