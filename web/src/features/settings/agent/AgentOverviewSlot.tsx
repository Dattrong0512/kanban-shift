import { OverviewTab } from './OverviewTab'
import type { AgentOverviewTabProps } from './types'

/**
 * Mount slot for the AI agent Overview tab.
 */
export function AgentOverviewSlot({ projectId, projectName, onSelectTab }: AgentOverviewTabProps) {
  return <OverviewTab projectId={projectId} projectName={projectName} onSelectTab={onSelectTab} />
}
