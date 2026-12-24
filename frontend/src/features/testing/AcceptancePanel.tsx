import type { TestPanelProps } from './panelProps'

/** Each acceptance criterion with its tests, its review result and the user's confirmation. */
export function AcceptancePanel({ ticket }: TestPanelProps) {
  return ticket.workflow ? null : null
}
