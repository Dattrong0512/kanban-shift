import {
  Activity,
  Blocks,
  BookOpen,
  Bot,
  CheckCircle2,
  FolderCog,
  Plug,
  ShieldCheck,
  SlidersHorizontal,
  type LucideIcon,
} from 'lucide-react'
import { Card, CardHeader, CardTitle } from '../../components'
import type { ConnectionStatus, Realtime, SystemStatus } from '../../lib/realtime'
import type { Theme } from '../../lib/theme'
import type { Project } from '../../lib/types'
import { ProvidersSettings } from '../providers/ProvidersSettings'
import { DiagnosticsSettings } from './DiagnosticsSettings'
import { GeneralSettings } from './GeneralSettings'
import { JiraSettings } from './JiraSettings'
import { ProjectSettings, type ProjectSubSection } from './ProjectSettings'

export type SettingsSection =
  | 'general'
  | 'providers'
  | 'jira'
  | 'verification'
  | 'permissions'
  | 'memory'
  | 'automation'
  | 'diagnostics'

const PROJECT_SECTIONS: readonly { id: ProjectSubSection; label: string; icon: LucideIcon }[] = [
  { id: 'verification', label: 'Verification', icon: CheckCircle2 },
  { id: 'permissions', label: 'Permissions', icon: ShieldCheck },
  { id: 'memory', label: 'Memory', icon: BookOpen },
  { id: 'automation', label: 'Automation', icon: Blocks },
]

function isProjectSection(section: SettingsSection): section is ProjectSubSection {
  return section === 'verification' || section === 'permissions' || section === 'memory' || section === 'automation'
}

interface Props {
  realtime?: Realtime | null
  connection: ConnectionStatus
  system: SystemStatus | null
  theme: Theme
  onThemeChange: (theme: Theme) => void
  projects?: Project[]
  currentProject?: Project | null
  onSelectProject?: (id: string) => void
  onAddProject?: () => void
  onRemoveProject?: (id: string) => Promise<void>
  section: SettingsSection
  onSectionChange: (section: SettingsSection) => void
  focusProjectsToken?: number
}

/**
 * Unified 2-column Settings view (UI guidelines):
 * Left menu: General · Providers · Jira · Project (Verification, Permissions, Memory, Automation) · Diagnostics.
 * Right column: max-width 720px with Warm Paper Cards and 18px Source Serif 4 headings; expands for Project sections with the live JSON editor.
 */
export function SettingsView({
  realtime = null,
  connection,
  system,
  theme,
  onThemeChange,
  projects = [],
  currentProject = null,
  onSelectProject,
  onAddProject,
  onRemoveProject,
  section,
  onSectionChange,
  focusProjectsToken = 0,
}: Props) {
  const projectActive = isProjectSection(section)
  const projectSplitActive = projectActive && currentProject !== null

  const navItemClass = (active: boolean) =>
    `flex h-9 w-full cursor-pointer items-center gap-2.5 rounded-pill px-3 text-left text-[14px] transition-colors duration-150 ease-out ${
      active ? 'bg-muted font-semibold text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
    }`

  const subItemClass = (active: boolean) =>
    `flex h-8 w-full cursor-pointer items-center gap-2 rounded-pill pl-8 pr-3 text-left text-[13px] transition-colors duration-150 ease-out ${
      active ? 'bg-muted font-semibold text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
    }`

  return (
    <div className="@container flex h-full flex-col overflow-auto">
      <div className={`mx-auto flex w-full flex-1 flex-col gap-6 p-6 ${projectSplitActive ? 'max-w-[1320px]' : 'max-w-[1000px]'}`}>
        <header className="flex flex-col gap-1">
          <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Settings</h1>
          <p className="text-[14px] text-muted-foreground">Configure workspace appearance, projects, AI providers, Jira, and runtime diagnostics.</p>
        </header>

        <div className="flex flex-col gap-6 @[720px]:flex-row @[720px]:items-start">
          <nav aria-label="Settings sections" className="w-full shrink-0 @[720px]:sticky @[720px]:top-0 @[720px]:w-[216px]">
            <ul className="flex flex-col gap-1">
              <li>
                <button
                  type="button"
                  aria-current={section === 'general' ? 'location' : undefined}
                  onClick={() => onSectionChange('general')}
                  className={navItemClass(section === 'general')}
                >
                  <SlidersHorizontal aria-hidden="true" className={`size-4 shrink-0 ${section === 'general' ? 'text-primary' : ''}`} />
                  <span>General</span>
                </button>
              </li>

              <li>
                <button
                  type="button"
                  aria-current={section === 'providers' ? 'location' : undefined}
                  onClick={() => onSectionChange('providers')}
                  className={navItemClass(section === 'providers')}
                >
                  <Bot aria-hidden="true" className={`size-4 shrink-0 ${section === 'providers' ? 'text-primary' : ''}`} />
                  <span>Providers</span>
                </button>
              </li>

              <li>
                <button
                  type="button"
                  aria-current={section === 'jira' ? 'location' : undefined}
                  onClick={() => onSectionChange('jira')}
                  className={navItemClass(section === 'jira')}
                >
                  <Plug aria-hidden="true" className={`size-4 shrink-0 ${section === 'jira' ? 'text-primary' : ''}`} />
                  <span>Jira</span>
                </button>
              </li>

              <li>
                <button
                  type="button"
                  aria-current={projectActive ? 'true' : undefined}
                  onClick={() => {
                    if (!projectActive) {
                      onSectionChange('verification')
                    }
                  }}
                  className={navItemClass(projectActive)}
                >
                  <FolderCog aria-hidden="true" className={`size-4 shrink-0 ${projectActive ? 'text-primary' : ''}`} />
                  <span>Project</span>
                </button>
                <ul aria-label="Project settings" className="mt-1 flex flex-col gap-0.5">
                  {PROJECT_SECTIONS.map(({ id, label, icon: Icon }) => {
                    const active = section === id

                    return (
                      <li key={id}>
                        <button
                          type="button"
                          aria-current={active ? 'location' : undefined}
                          onClick={() => onSectionChange(id)}
                          className={subItemClass(active)}
                        >
                          <Icon aria-hidden="true" className={`size-3.5 shrink-0 ${active ? 'text-primary' : ''}`} />
                          <span>{label}</span>
                        </button>
                      </li>
                    )
                  })}
                </ul>
              </li>

              <li>
                <button
                  type="button"
                  aria-current={section === 'diagnostics' ? 'location' : undefined}
                  onClick={() => onSectionChange('diagnostics')}
                  className={navItemClass(section === 'diagnostics')}
                >
                  <Activity aria-hidden="true" className={`size-4 shrink-0 ${section === 'diagnostics' ? 'text-primary' : ''}`} />
                  <span>Diagnostics</span>
                </button>
              </li>
            </ul>
          </nav>

          <div className={`min-w-0 flex-1 ${projectSplitActive ? '' : 'max-w-[720px]'}`}>
            {section === 'general' && (
              <GeneralSettings
                theme={theme}
                onThemeChange={onThemeChange}
                projects={projects}
                currentProjectId={currentProject?.id ?? null}
                onSelectProject={onSelectProject}
                onAddProject={onAddProject}
                onRemoveProject={onRemoveProject}
                focusProjectsToken={focusProjectsToken}
              />
            )}

            {section === 'providers' && (
              <Card as="section" aria-label="AI providers" padding="none">
                <CardHeader>
                  <div className="flex flex-col gap-0.5">
                    <CardTitle serif>Providers</CardTitle>
                    <p className="text-[13px] text-muted-foreground">Use your locally installed agent CLIs with subscription sign-in or an API key.</p>
                  </div>
                </CardHeader>
                <div className="p-4">
                  <ProvidersSettings realtime={realtime} embedded projectId={currentProject?.id ?? null} projectName={currentProject?.name ?? null} />
                </div>
              </Card>
            )}

            {section === 'jira' && <JiraSettings project={currentProject} realtime={realtime} />}

            {isProjectSection(section) && <ProjectSettings project={currentProject} section={section} onAddProject={onAddProject} />}

            {section === 'diagnostics' && <DiagnosticsSettings connection={connection} system={system} />}
          </div>
        </div>
      </div>
    </div>
  )
}
