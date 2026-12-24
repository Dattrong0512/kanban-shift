import { BookMarked, BookOpen, Bug, CheckCircle2, LayoutGrid, ShieldCheck, Webhook, type LucideIcon } from 'lucide-react'

export type AgentTabId = 'overview' | 'skills' | 'hooks' | 'tools' | 'verification' | 'browserQa' | 'memory'

export type AgentSection = 'agent' | 'skills' | 'hooks' | 'tools' | 'verification' | 'browserQa' | 'permissions' | 'memory' | 'automation'

export interface AgentTabDefinition {
  id: AgentTabId
  label: string
  icon: LucideIcon
}

export const AGENT_TABS: readonly AgentTabDefinition[] = [
  { id: 'overview', label: 'Overview', icon: LayoutGrid },
  { id: 'skills', label: 'Skills', icon: BookMarked },
  { id: 'hooks', label: 'Hooks', icon: Webhook },
  { id: 'tools', label: 'Tools & permissions', icon: ShieldCheck },
  { id: 'verification', label: 'Verification', icon: CheckCircle2 },
  { id: 'browserQa', label: 'Browser QA', icon: Bug },
  { id: 'memory', label: 'Memory', icon: BookOpen },
]

export interface AgentOverviewTabProps {
  projectId: string
  projectName?: string
  onSelectTab: (tab: AgentTabId) => void
}

export function isAgentSection(section: string): section is AgentSection {
  return (
    section === 'agent' ||
    section === 'skills' ||
    section === 'hooks' ||
    section === 'tools' ||
    section === 'verification' ||
    section === 'browserQa' ||
    section === 'permissions' ||
    section === 'memory' ||
    section === 'automation'
  )
}

export function sectionToAgentTab(section: AgentSection): AgentTabId {
  switch (section) {
    case 'agent':
      return 'overview'
    case 'skills':
    case 'automation':
      return 'skills'
    case 'hooks':
      return 'hooks'
    case 'tools':
    case 'permissions':
      return 'tools'
    case 'verification':
      return 'verification'
    case 'browserQa':
      return 'browserQa'
    case 'memory':
      return 'memory'
  }
}

export function agentTabToSection(tab: AgentTabId): AgentSection {
  switch (tab) {
    case 'overview':
      return 'agent'
    case 'skills':
      return 'skills'
    case 'hooks':
      return 'hooks'
    case 'tools':
      return 'tools'
    case 'verification':
      return 'verification'
    case 'browserQa':
      return 'browserQa'
    case 'memory':
      return 'memory'
  }
}
