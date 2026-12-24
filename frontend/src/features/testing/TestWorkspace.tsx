import { useState } from 'react'
import type { Realtime } from '../../lib/realtime'
import { useTicketWorkflow } from '../workflow/useTicketWorkflow'
import { AcceptancePanel } from './AcceptancePanel'
import { BrowserQaPanel } from './BrowserQaPanel'
import type { QaRun } from './browserQaApi'
import { FormalPanel } from './FormalPanel'
import type { FormalRun } from './formalApi'
import { qaResult } from './QaRunReport'
import { TestingSummary } from './TestingSummary'
import { formalResult, NOT_RUN, testsResult } from './testLanes'
import { TestReport } from './TestReport'
import { TestTriagePanel } from './TestTriagePanel'

interface Props {
  projectId: string
  ticketId: string
  realtime: Realtime | null
  onOpenQaSettings?: () => void
}

/** The Test tab: what needs a decision first, then the three kinds of test together, then each of them. */
export function TestWorkspace({ projectId, ticketId, realtime, onOpenQaSettings }: Props) {
  const ticket = useTicketWorkflow(projectId, ticketId, realtime)
  const [formal, setFormal] = useState<FormalRun | null>(null)
  const [qa, setQa] = useState<QaRun | null>(null)
  const cases = formal?.status === 'completed' && !formal.stale ? formal.checks.filter((c) => c.result === 'violated').length : 0

  return (
    <div className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto p-4">
      <TestTriagePanel projectId={projectId} ticketId={ticketId} ticket={ticket} />
      {ticket.workflow && <TestingSummary tests={testsResult(ticket.workflow.tests[0])} formal={formalResult(formal)} browser={qa ? qaResult(qa) : NOT_RUN} />}
      <div id="test-lane-tests">
        <TestReport projectId={projectId} ticketId={ticketId} ticket={ticket} />
      </div>
      <AcceptancePanel projectId={projectId} ticketId={ticketId} ticket={ticket} />
      <FormalPanel projectId={projectId} ticketId={ticketId} ticket={ticket} realtime={realtime} onRun={setFormal} />
      <BrowserQaPanel projectId={projectId} ticketId={ticketId} ticket={ticket} realtime={realtime} solverCases={cases} onRun={setQa} onOpenSettings={onOpenQaSettings} />
    </div>
  )
}
