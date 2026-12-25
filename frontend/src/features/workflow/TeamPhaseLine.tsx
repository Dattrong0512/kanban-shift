import { Loader2, Users } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { formatTeamPhaseSummary } from '../agents/ticketAgentsApi'
import type { TeamRun } from './workflowApi'

interface Props {
  teamRun: TeamRun
  running: boolean
  onOpenAgents?: () => void
}

/**
 * Compact status line shown in the ticket step area while a team works:
 * phase in plain words ("Dividing the work", "2 of 3 workers running", "Merging", "Finishing", "Reviewing", "Combining")
 * and the worker count ("Workers 2/4").
 */
export function TeamPhaseLine({ teamRun, running, onOpenAgents }: Props) {
  const { phaseText, workersText } = formatTeamPhaseSummary(teamRun)

  return (
    <div
      role="status"
      aria-label="Agent team status"
      className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-running/35 bg-surface px-3 py-1.5 text-meta text-foreground"
    >
      <div className="flex min-w-0 flex-wrap items-center gap-x-2.5 gap-y-1">
        <span className="inline-flex items-center gap-1.5 font-medium text-foreground">
          {running ? (
            <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin text-running motion-reduce:animate-none" />
          ) : (
            <Users aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
          )}
          <span>{phaseText}</span>
        </span>
        {workersText && (
          <span className="font-mono text-code text-muted-foreground">{workersText}</span>
        )}
      </div>
      {onOpenAgents && (
        <Button variant="ghost" onClick={onOpenAgents} className="h-7 px-2 text-meta">
          <Users aria-hidden="true" className="size-3.5" />
          Agents
        </Button>
      )}
    </div>
  )
}
