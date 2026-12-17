import { useState } from 'react'
import { FolderGit2, Plus } from 'lucide-react'
import { Button, Card, Chip } from '../../components'
import type { Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { MemoryCard } from './ProjectMemoryCard'
import { AgentOverviewSlot } from './agent/AgentOverviewSlot'
import { AgentTabPanel, AgentTabs } from './agent/AgentTabs'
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
 * Settings -> AI agent: per-project AI agent configuration organized into 6 tabs
 * (Overview, Skills, Hooks, Tools & permissions, Verification, Memory).
 */
export function ProjectSettings({ project, section, realtime = null, onSectionChange, onAddProject }: Props) {
  const [localSelection, setLocalSelection] = useState<{ fromSection: ProjectSubSection; tab: AgentTabId } | null>(null)

  if (!project) {
    return (
      <Card as="section" aria-label="No project selected" padding="md">
        <div className="flex flex-col items-start gap-3 py-2">
          <h2 className="font-serif text-[24px] font-medium leading-tight text-foreground">No project selected</h2>
          <p className="text-[14px] text-muted-foreground">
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

  const handleSelectTab = (tab: AgentTabId) => {
    if (onSectionChange) {
      onSectionChange(agentTabToSection(tab))
    } else {
      setLocalSelection({ fromSection: section, tab })
    }
  }

  return (
    <div className="flex flex-col gap-4">
      <div className="flex flex-wrap items-center gap-2 text-[13px] text-muted-foreground">
        <span>Active project</span>
        <Chip icon={FolderGit2}>{project.name}</Chip>
      </div>

      <AgentTabs label="AI agent sections" items={AGENT_TABS} value={activeTab} onChange={handleSelectTab} />

      <AgentTabPanel tabId={activeTab}>
        {activeTab === 'overview' && (
          <AgentOverviewSlot key={project.id} projectId={project.id} projectName={project.name} onSelectTab={handleSelectTab} />
        )}
        {activeTab === 'skills' && <SkillsTab key={project.id} projectId={project.id} />}
        {activeTab === 'hooks' && <HooksTab key={project.id} projectId={project.id} />}
        {activeTab === 'tools' && <ToolsPermissionsTab key={project.id} projectId={project.id} projectName={project.name} realtime={realtime} />}
        {activeTab === 'verification' && <VerificationTab key={project.id} projectId={project.id} />}
        {activeTab === 'memory' && <MemoryCard key={project.id} projectId={project.id} />}
      </AgentTabPanel>
    </div>
  )
}
