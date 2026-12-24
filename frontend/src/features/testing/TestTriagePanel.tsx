import type { TestPanelProps } from './panelProps'

/** What stopped the tests and what the user can do about it. */
export function TestTriagePanel({ ticket }: TestPanelProps) {
  return ticket.workflow ? null : null
}
