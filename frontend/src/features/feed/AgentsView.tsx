import { useState } from 'react'
import { Bell } from 'lucide-react'
import type { Project } from '../../lib/types'
import { Button } from '../../shared/ui'
import { AgentFeed } from './AgentFeed'
import { NeedsYou } from './NeedsYou'
import { notificationState } from './notifications'

/** What waits for the user, and what the agents of the project did. */
export function AgentsView({ project, onOpenTicket }: { project: Project | null; onOpenTicket: (ticketId: string) => void }) {
  const [permission, setPermission] = useState(notificationState)

  return (
    <div className="h-full overflow-y-auto">
      <div className="mx-auto flex w-full max-w-[820px] flex-col gap-6 px-6 py-8">
        <header className="flex flex-wrap items-center justify-between gap-3">
          <h1 className="font-serif text-heading font-medium leading-tight text-foreground">Agents</h1>
          {permission === 'default' && (
            <Button variant="secondary" onClick={() => void Notification.requestPermission().then(setPermission)}>
              <Bell aria-hidden="true" className="size-4" />
              Turn on notifications
            </Button>
          )}
        </header>
        {project ? (
          <>
            <NeedsYou projectId={project.id} onOpenTicket={onOpenTicket} />
            <AgentFeed projectId={project.id} onOpenTicket={onOpenTicket} />
          </>
        ) : (
          <p className="text-ui text-muted-foreground">Select a project to see its agents.</p>
        )}
      </div>
    </div>
  )
}
