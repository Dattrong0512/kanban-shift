import { memo } from 'react'
import { FolderOpen } from 'lucide-react'
import { DictationControl } from '../features/dictation'
import { ProjectChat } from '../features/projectChat'
import type { Realtime } from '../lib/realtime'
import type { Project } from '../lib/types'
import { Button } from '../shared/ui/Button'

export interface ChatLandingProps {
  project: Project | null
  projects: Project[]
  realtime?: Realtime | null
  onSelectProject: (project: Project) => void
  onAddProject: () => void
}

/**
 * Default Chat view hosting the real single-agent ProjectChat when a project is active,
 * or a clear Open folder empty state with no Jira requirement when no project is selected.
 */
export const ChatLanding = memo(function ChatLanding({
  project,
  projects,
  realtime = null,
  onSelectProject,
  onAddProject,
}: ChatLandingProps) {
  if (!project) {
    return (
      <div className="flex h-full items-center justify-center overflow-y-auto bg-background px-6 py-8">
        <section
          aria-label="No project selected"
          className="flex w-full max-w-[440px] flex-col items-start gap-3 rounded-card border border-shell-divider bg-card p-6"
        >
          <h1 className="text-heading font-semibold leading-tight text-foreground">Chat</h1>
          <p className="text-ui text-muted-foreground">
            Open a local folder to start a conversation in that repository.
          </p>
          <Button variant="primary" onClick={onAddProject}>
            <FolderOpen aria-hidden="true" className="size-4" />
            Open folder
          </Button>
        </section>
      </div>
    )
  }

  return (
    <div className="flex h-full min-h-0 flex-col bg-background">
      <h1 className="sr-only">Chat</h1>
      <div className="min-h-0 flex-1">
        <ProjectChat
          project={project}
          projects={projects}
          realtime={realtime}
          onSelectProject={onSelectProject}
          onAddProject={onAddProject}
          renderMicControl={(slot) => (
            <DictationControl
              disabled={slot.disabled}
              projectId={slot.projectId}
              sessionId={slot.sessionId}
              onInsertTranscript={slot.onInsertTranscript}
              onRecordingChange={slot.onRecordingChange}
            />
          )}
        />
      </div>
    </div>
  )
})
