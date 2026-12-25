import { useState } from 'react'
import { FileOutput, FolderGit2, Plus } from 'lucide-react'
import { Button, Card, Chip } from '../../shared/ui'
import type { Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { QaApplicationsCard } from '../testing/QaApplicationsCard'
import { MemoryCard } from './ProjectMemoryCard'
import { AgentOverviewSlot } from './agent/AgentOverviewSlot'
import { AgentTabPanel, AgentTabs } from './agent/AgentTabs'
import { ExportConfigDialog } from './agent/ExportConfigDialog'
import { PlanApprovalCard } from './agent/PlanApprovalCard'
import { ProjectTeamCard } from './agent/ProjectTeamCard'
import { TestWorkflowCard } from './agent/TestWorkflowCard'
import { HooksTab } from './agent/HooksTab'
import { SkillsTab } from './agent/SkillsTab'
import { ToolsPermissionsTab } from './agent/ToolsPermissionsTab'
import { VerificationTab } from './agent/VerificationTab'
import {
  AGENT_TABS,
  agentTabToSection,
  isAgentSection,
  sectionToAgentTab,
  type AgentOverviewTabProps,
  type AgentSection,
  type AgentTabId,
} from './agent/types'

export type ProjectSubSection = AgentSection
export { AGENT_TABS, agentTabToSection, isAgentSection, sectionToAgentTab, type AgentOverviewTabProps, type AgentTabId }

interface Props {
  project: Project | null
  section: ProjectSubSection
  realtime?: Realtime | null
  onSectionChange?: (section: ProjectSubSection) => void
  onAddProject?: () => void
}

/**
 * Settings -> AI agent: per-project AI agent configuration organized into 7 tabs
 * (Overview, Skills, Hooks, Tools & permissions, Verification, Browser QA, Memory).
 */
export function ProjectSettings({ project, section, realtime = null, onSectionChange, onAddProject }: Props) {
  const [localSelection, setLocalSelection] = useState<{ fromSection: ProjectSubSection; tab: AgentTabId } | null>(null)
  const [exportOpenForProjectId, setExportOpenForProjectId] = useState<string | null>(null)
  const [exportRefreshKey, setExportRefreshKey] = useState(0)

  if (!project) {
    return (
      <Card as="section" aria-label="No project selected" padding="md">
        <div className="flex flex-col items-start gap-3 py-2">
          <h2 className="font-serif text-heading font-medium leading-tight text-foreground">No project selected</h2>
          <p className="text-ui text-muted-foreground">
            Add or select a local Git repository to configure AI agent skills, hooks, tools, verification, and memory.
          </p>
          {onAddProject && (
            <Button variant="primary" onClick={onAddProject}>
              <Plus aria-hidden="true" className="size-4" />
              Add project
            </Button>
          )}
        </div>
      </Card>
    )
  }

  const propTab = sectionToAgentTab(section)
  const activeTab = onSectionChange ? propTab : localSelection && localSelection.fromSection === section ? localSelection.tab : propTab
  const exportOpen = exportOpenForProjectId === project.id

  const handleSelectTab = (tab: AgentTabId) => {
    if (onSectionChange) {
      onSectionChange(agentTabToSection(tab))
    } else {
      setLocalSelection({ fromSection: section, tab })
    }
  }

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center justify-between gap-2 text-ui text-muted-foreground">
        <div className="flex flex-wrap items-center gap-2">
          <span>Active project</span>
          <Chip icon={FolderGit2}>{project.name}</Chip>
        </div>
        <Button variant="secondary" onClick={() => setExportOpenForProjectId(project.id)}>
          <FileOutput aria-hidden="true" className="size-4" />
          Export to repository
        </Button>
      </div>

      <AgentTabs label="AI agent sections" items={AGENT_TABS} value={activeTab} onChange={handleSelectTab} />

      <AgentTabPanel tabId={activeTab}>
        {activeTab === 'overview' && (
          <div className="flex flex-col gap-4">
            <PlanApprovalCard key={project.id} projectId={project.id} />
            <ProjectTeamCard key={`team-${project.id}`} projectId={project.id} />
            <AgentOverviewSlot key={project.id} projectId={project.id} projectName={project.name} onSelectTab={handleSelectTab} />
          </div>
        )}
        {activeTab === 'skills' && <SkillsTab key={project.id} projectId={project.id} externalRefreshKey={exportRefreshKey} />}
        {activeTab === 'hooks' && <HooksTab key={project.id} projectId={project.id} externalRefreshKey={exportRefreshKey} />}
        {activeTab === 'tools' && (
          <ToolsPermissionsTab
            key={project.id}
            projectId={project.id}
            projectName={project.name}
            realtime={realtime}
            externalRefreshKey={exportRefreshKey}
          />
        )}
        {activeTab === 'verification' && (
          <div className="flex flex-col gap-4">
            <TestWorkflowCard key={`tests-${project.id}`} projectId={project.id} />
            <VerificationTab key={project.id} projectId={project.id} externalRefreshKey={exportRefreshKey} />
          </div>
        )}
        {activeTab === 'browserQa' && <QaApplicationsCard key={project.id} projectId={project.id} />}
        {activeTab === 'memory' && <MemoryCard key={project.id} projectId={project.id} externalRefreshKey={exportRefreshKey} />}
      </AgentTabPanel>

      <ExportConfigDialog
        open={exportOpen}
        projectId={project.id}
        projectName={project.name}
        onClose={() => setExportOpenForProjectId(null)}
        onExported={() => setExportRefreshKey((value) => value + 1)}
      />
    </div>
  )
}
