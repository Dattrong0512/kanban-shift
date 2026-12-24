import type { TestPanelProps } from './panelProps'

/** The latest test run with its cases, evidence and history. */
export function TestReport({ ticket }: TestPanelProps) {
  if (ticket.loadError) {
    return (
      <p role="alert" className="text-ui text-danger">
        {ticket.loadError}
      </p>
    )
  }

  return ticket.workflow?.tests.length ? null : <p className="text-ui text-muted-foreground">No test run yet.</p>
}
