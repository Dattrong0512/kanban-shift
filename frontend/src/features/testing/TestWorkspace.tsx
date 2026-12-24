import type { Realtime } from '../../lib/realtime'
import { useTicketWorkflow } from '../workflow/useTicketWorkflow'
import { AcceptancePanel } from './AcceptancePanel'
import { BrowserQaPanel } from './BrowserQaPanel'
import { TestReport } from './TestReport'
import { TestTriagePanel } from './TestTriagePanel'

interface Props {
  projectId: string
  ticketId: string
  realtime: Realtime | null
}

/** The Test tab: what needs a decision first, then the latest run, the acceptance criteria and browser QA. */
export function TestWorkspace({ projectId, ticketId, realtime }: Props) {
  const ticket = useTicketWorkflow(projectId, ticketId, realtime)

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto p-4">
      <TestTriagePanel projectId={projectId} ticketId={ticketId} ticket={ticket} />
      <TestReport projectId={projectId} ticketId={ticketId} ticket={ticket} />
      <AcceptancePanel projectId={projectId} ticketId={ticketId} ticket={ticket} />
      <BrowserQaPanel projectId={projectId} ticketId={ticketId} ticket={ticket} realtime={realtime} />
    </div>
  )
}
