import type { Realtime } from '../../lib/realtime'
import type { TestPanelProps } from './panelProps'

/** Exploratory browser QA that the user starts by hand. */
export function BrowserQaPanel({ ticket }: TestPanelProps & { realtime: Realtime | null }) {
  return ticket.workflow ? null : null
}
