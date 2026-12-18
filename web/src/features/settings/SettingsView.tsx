import { Activity, Bot, Cpu, Globe, Plug, SlidersHorizontal } from 'lucide-react'
import { Card, CardHeader, CardTitle } from '../../components'
import type { ConnectionStatus, Realtime, SystemStatus } from '../../lib/realtime'
import type { Theme } from '../../lib/theme'
import type { Project } from '../../lib/types'
import { ProvidersSettings } from '../providers/ProvidersSettings'
import { DiagnosticsSettings } from './DiagnosticsSettings'
import { GeneralSettings } from './GeneralSettings'
import { GlobalAgentSettings } from './GlobalAgentSettings'
import { JiraSettings } from './JiraSettings'
import { ProjectSettings, isAgentSection, type ProjectSubSection } from './ProjectSettings'

export type SettingsSection = 'general' | 'providers' | 'jira' | 'global' | ProjectSubSection | 'diagnostics'

interface Props {
  realtime?: Realtime | null
  connection: ConnectionStatus
  system?: SystemStatus | null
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
 * Left menu: General · Providers · Jira · Global defaults · AI agent · Diagnostics.
 * Right column: max-width 720px with Warm Paper Cards and 18px Source Serif 4 headings; expands for AI agent tabs with the live JSON editor.
 */
export function SettingsView({
  realtime = null,
  connection,
  system = null,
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
  const agentActive = isAgentSection(section)
  const splitLayoutActive = agentActive && currentProject !== null

  const navItemClass = (active: boolean) =>
    `flex h-9 w-full cursor-pointer items-center gap-2.5 rounded-pill px-3 text-left text-[14px] transition-colors duration-150 ease-out ${
      active ? 'bg-muted font-semibold text-foreground' : 'text-muted-foreground hover:bg-muted/60 hover:text-foreground'
    }`

  return (
    <div className="@container flex h-full flex-col overflow-auto">
      {/* One fixed width for every section, so the section list never moves when the content changes. */}
      <div className="mx-auto flex w-full max-w-[1380px] flex-1 flex-col gap-6 p-6">
        <header className="flex flex-col gap-1">
          <h1 className="font-serif text-[24px] font-medium leading-tight text-foreground">Settings</h1>
          <p className="text-[14px] text-muted-foreground">
            Configure workspace appearance, projects, AI providers, Jira, global defaults, AI agent settings, and runtime diagnostics.
          </p>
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
                  aria-current={section === 'global' ? 'location' : undefined}
                  onClick={() => onSectionChange('global')}
                  className={navItemClass(section === 'global')}
                >
                  <Globe aria-hidden="true" className={`size-4 shrink-0 ${section === 'global' ? 'text-primary' : ''}`} />
                  <span>Global defaults</span>
                </button>
              </li>

              <li>
                <button
                  type="button"
                  aria-current={agentActive ? 'location' : undefined}
                  onClick={() => {
                    if (!agentActive) {
                      onSectionChange('agent')
                    }
                  }}
                  className={navItemClass(agentActive)}
                >
                  <Cpu aria-hidden="true" className={`size-4 shrink-0 ${agentActive ? 'text-primary' : ''}`} />
                  <span>AI agent</span>
                </button>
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

          <div className={`min-w-0 flex-1 ${splitLayoutActive ? '' : 'max-w-[720px]'}`}>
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
                  <ProvidersSettings realtime={realtime} embedded />
                </div>
              </Card>
            )}

            {section === 'jira' && <JiraSettings realtime={realtime} />}

            {section === 'global' && <GlobalAgentSettings />}

            {isAgentSection(section) && (
              <ProjectSettings
                project={currentProject}
                section={section}
                realtime={realtime}
                onSectionChange={onSectionChange}
                onAddProject={onAddProject}
              />
            )}

            {section === 'diagnostics' && <DiagnosticsSettings connection={connection} realtime={realtime} system={system} />}
          </div>
        </div>
      </div>
    </div>
  )
}
