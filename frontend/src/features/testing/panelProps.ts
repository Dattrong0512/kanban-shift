import type { TicketWorkflow } from '../workflow/useTicketWorkflow'

export interface TestPanelProps {
  projectId: string
  ticketId: string
  ticket: TicketWorkflow
}
