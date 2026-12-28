import { useState } from 'react'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import viCatalog from '../../../locales/vi.json'
import type { DesktopLanguage, KanbanShiftDesktop, Language } from '../../lib/desktop'
import { initLanguage, resetLanguageForTests } from '../../lib/i18n'
import type { Theme } from '../../lib/theme'
import type { Project } from '../../lib/types'
import { SettingsView, type SettingsSection } from './SettingsView'

const sampleSystem = { version: '0.1.0', startedAt: 1_765_700_000_000, workingSetMb: 74.2, activeAgents: 1, queueLength: 3 }

const sampleProjects: Project[] = [
  { id: 'p1', name: 'shop-api', repoPath: 'C:\\src\\shop-api', currentBranch: 'main', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 2 },
  { id: 'p2', name: 'docs-site', repoPath: 'C:\\Users\\dev\\OneDrive\\docs-site', currentBranch: 'docs', inSyncedFolder: true, createdAt: 1, lastOpenedAt: 1 },
]

beforeEach(() => {
  localStorage.clear()
  delete window.kanbanshiftDesktop
  resetLanguageForTests()
})

afterEach(() => {
  delete window.kanbanshiftDesktop
  resetLanguageForTests()
  vi.unstubAllGlobals()
})

describe('SettingsView', () => {
  it('renders 2-column navigation and Diagnostics telemetry with expandable Runtime details', () => {
    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="light"
        onThemeChange={vi.fn()}
        section="diagnostics"
        onSectionChange={vi.fn()}
      />,
    )

    expect(screen.getByRole('heading', { name: 'Settings' })).toHaveClass('text-heading', 'font-semibold')
    const nav = screen.getByRole('navigation', { name: 'Settings sections' })
    for (const label of ['General', 'Providers', 'Jira', 'Global defaults', 'AI agent', 'Updates', 'Diagnostics']) {
      expect(within(nav).getByRole('button', { name: label })).toBeInTheDocument()
    }
    expect(within(nav).queryByRole('button', { name: 'Project' })).not.toBeInTheDocument()
    expect(within(nav).queryByRole('button', { name: 'Automation' })).not.toBeInTheDocument()

    expect(screen.getByText('RAM 74 MB')).toBeInTheDocument()
    expect(screen.getByText('Agents: 1')).toBeInTheDocument()
    expect(screen.getByText('Queue: 3')).toBeInTheDocument()
    expect(screen.getByText('v0.1.0')).toBeInTheDocument()
    expect(screen.getByText('Connected')).toBeInTheDocument()

    const detailsToggle = screen.getByRole('button', { name: /Runtime details/ })
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(detailsToggle)
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText(/loopback SignalR channel/)).toBeInTheDocument()
  })

  it('shows waiting state in Diagnostics when telemetry has not arrived yet', () => {
    render(
      <SettingsView
        connection="disconnected"
        system={null}
        theme="light"
        onThemeChange={vi.fn()}
        section="diagnostics"
        onSectionChange={vi.fn()}
      />,
    )

    expect(screen.getByText('Disconnected')).toBeInTheDocument()
    expect(screen.getByText(/Waiting for runtime telemetry/)).toBeInTheDocument()
  })

  it('lets users switch themes and manage projects in General', async () => {
    const onThemeChange = vi.fn()
    const onSelectProject = vi.fn()
    const onRemoveProject = vi.fn(() => Promise.resolve())

    function Harness() {
      const [section, setSection] = useState<SettingsSection>('general')
      const [theme, setTheme] = useState<Theme>('light')
      return (
        <SettingsView
          connection="connected"
          system={sampleSystem}
          theme={theme}
          onThemeChange={(next) => {
            setTheme(next)
            onThemeChange(next)
          }}
          projects={sampleProjects}
          currentProject={sampleProjects[0]}
          onSelectProject={onSelectProject}
          onAddProject={vi.fn()}
          onRemoveProject={onRemoveProject}
          section={section}
          onSectionChange={setSection}
        />
      )
    }

    render(<Harness />)

    expect(screen.getByRole('heading', { name: 'Appearance' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.getByRole('heading', { name: 'Projects' })).toHaveClass('font-serif', 'text-title', 'font-semibold')

    expect(screen.getByRole('radio', { name: /Light/ })).toHaveAttribute('aria-checked', 'true')
    fireEvent.click(screen.getByRole('radio', { name: /Dark/ }))
    expect(onThemeChange).toHaveBeenCalledWith('dark')
    expect(screen.getByRole('radio', { name: /Dark/ })).toHaveAttribute('aria-checked', 'true')

    fireEvent.click(screen.getByRole('radio', { name: /System/ }))
    expect(onThemeChange).toHaveBeenCalledWith('system')
    expect(screen.getByRole('radio', { name: /System/ })).toHaveAttribute('aria-checked', 'true')

    fireEvent.click(screen.getByRole('button', { name: 'Switch' }))
    expect(onSelectProject).toHaveBeenCalledWith('p2')

    fireEvent.click(screen.getByRole('button', { name: 'Remove docs-site' }))
    expect(screen.getByText(/Files stay on disk/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Remove' }))
    await waitFor(() => expect(onRemoveProject).toHaveBeenCalledWith('p2'))
  })

  it('saves a project default base branch in General -> Projects', async () => {
    const calls: Array<{ url: string; method?: string; body?: unknown }> = []
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        calls.push({ url, method: init?.method, body: init?.body ? JSON.parse(String(init.body)) : undefined })
        return Promise.resolve(Response.json({ ...sampleProjects[0], defaultBaseBranch: 'origin/develop' }))
      }),
    )

    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="dark"
        onThemeChange={vi.fn()}
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        section="general"
        onSectionChange={vi.fn()}
      />,
    )

    const baseInputs = screen.getAllByLabelText('Default base branch')
    fireEvent.change(baseInputs[0]!, { target: { value: 'origin/develop' } })
    const saveButtons = screen.getAllByRole('button', { name: 'Save' })
    fireEvent.click(saveButtons[0]!)

    await waitFor(() =>
      expect(calls).toContainEqual({
        url: '/api/projects/p1/default-base-branch',
        method: 'PUT',
        body: { defaultBaseBranch: 'origin/develop' },
      }),
    )
    expect(await screen.findByText('Default base set to origin/develop.')).toBeInTheDocument()
  })

  it('shows a calm empty state in Project sections when no project is selected', () => {
    const onAddProject = vi.fn()
    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="light"
        onThemeChange={vi.fn()}
        projects={[]}
        currentProject={null}
        onAddProject={onAddProject}
        section="verification"
        onSectionChange={vi.fn()}
      />,
    )

    const heading = screen.getByRole('heading', { name: 'No project selected' })
    expect(heading).toHaveClass('font-serif', 'text-heading', 'font-medium')
    fireEvent.click(screen.getByRole('button', { name: /Add project/ }))
    expect(onAddProject).toHaveBeenCalledOnce()
  })

  it('notes local Ollama or LM Studio for multilingual E5 in Settings -> Memory search settings', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/embeddings')) {
          return Promise.resolve(Response.json({ provider: 'openai', endpoint: 'http://127.0.0.1:11434/v1/embeddings', model: 'multilingual-e5' }))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="light"
        onThemeChange={vi.fn()}
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        section="memory"
        onSectionChange={vi.fn()}
      />,
    )

    expect(screen.getByRole('heading', { name: 'Memory' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(await screen.findByText(/Ollama or LM Studio/i)).toBeInTheDocument()
    expect(screen.getByText(/multilingual E5/i)).toBeInTheDocument()
  })

  it('renders Jira connection and all AI agent tabs cleanly inside Settings', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/jira/connection')) {
          return Promise.resolve(
            Response.json({
              status: 'connected',
              authKind: 'oauth',
              accountEmail: 'dev@example.com',
              cloudId: 'c1',
              siteUrl: 'https://acme.atlassian.net',
              sites: [{ cloudId: 'c1', name: 'acme', url: 'https://acme.atlassian.net' }],
              authorizeUrl: null,
              error: null,
              lastTestedAt: null,
            }),
          )
        }

        if (url.includes('/projects/p1/jira')) {
          return Promise.resolve(Response.json({ jiraProjectKey: 'PROJ', acSource: { kind: 'heading', headings: ['AC'] } }))
        }

        if (url.includes('/verification')) {
          return Promise.resolve(
            Response.json({
              commands: [{ id: 'v1', name: 'Unit tests', command: 'npm test', cwd: null, timeoutSeconds: 600, required: true, status: 'approved' }],
            }),
          )
        }

        if (url.includes('/permission-rules')) {
          return Promise.resolve(
            Response.json({
              builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only'] },
              rules: [{ id: 'r1', projectId: 'p1', ticketId: null, kind: 'command', pattern: 'npm test', decision: 'allow', source: 'user', createdAt: 1 }],
            }),
          )
        }

        if (url.includes('/approval-modes')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              fullAccessConfirmed: false,
              fullAccessConfirmedAt: null,
              providers: [
                { provider: 'claudeCode', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
                { provider: 'codex', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
                { provider: 'geminiCli', approvalMode: 'readOnly', supportedModes: ['readOnly'], updatedAt: null },
              ],
            }),
          )
        }

        if (url.includes('/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: [], runs: [] }))
        }

        if (url.includes('/agent-config/global')) {
          return Promise.resolve(Response.json({ projects: [], events: ['BeforeStepStart'], skills: [], hooks: [] }))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    function Harness() {
      const [section, setSection] = useState<SettingsSection>('jira')
      return (
        <SettingsView
          connection="connected"
          system={sampleSystem}
          theme="light"
          onThemeChange={vi.fn()}
          projects={sampleProjects}
          currentProject={sampleProjects[0]}
          section={section}
          onSectionChange={setSection}
        />
      )
    }

    render(<Harness />)

    expect(screen.getByRole('heading', { name: 'Atlassian connection' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    // Settings -> Jira holds only the connection; the project's requirement rules live in the Jira view.
    expect(screen.queryByRole('region', { name: 'Project Jira settings' })).not.toBeInTheDocument()

    const nav = screen.getByRole('navigation', { name: 'Settings sections' })
    fireEvent.click(within(nav).getByRole('button', { name: 'Global defaults' }))
    expect(screen.getByRole('heading', { name: 'Global defaults' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(await screen.findByText('No global skills configured yet.')).toBeInTheDocument()
    expect(screen.getByText('No global hooks configured yet.')).toBeInTheDocument()

    fireEvent.click(within(nav).getByRole('button', { name: 'AI agent' }))
    expect(screen.getByRole('heading', { name: 'Overview' })).toHaveClass('font-serif', 'text-title', 'font-semibold')

    const tablist = screen.getByRole('tablist', { name: 'AI agent sections' })
    for (const label of ['Overview', 'Skills', 'Hooks', 'Tools & permissions', 'Verification', 'Memory']) {
      expect(within(tablist).getByRole('tab', { name: label })).toBeInTheDocument()
    }

    fireEvent.click(within(tablist).getByRole('tab', { name: 'Verification' }))
    expect(screen.getByRole('heading', { name: 'Verification' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.queryByRole('textbox', { name: 'Verification JSON' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    expect(screen.getByRole('textbox', { name: 'Verification JSON' })).toBeInTheDocument()
    expect(await screen.findByText('Unit tests')).toBeInTheDocument()

    fireEvent.click(within(tablist).getByRole('tab', { name: 'Tools & permissions' }))
    expect(screen.getByRole('heading', { name: 'Tools & permissions' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.queryByRole('textbox', { name: 'Tools & permissions JSON' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    expect(screen.getByRole('textbox', { name: 'Tools & permissions JSON' })).toBeInTheDocument()
    expect(await screen.findByText('git push')).toBeInTheDocument()

    fireEvent.click(within(tablist).getByRole('tab', { name: 'Skills' }))
    expect(screen.getByRole('heading', { name: 'Skills' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.queryByRole('textbox', { name: 'Skills JSON' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    expect(screen.getByRole('textbox', { name: 'Skills JSON' })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'Save for review' })).toBeInTheDocument()

    fireEvent.click(within(tablist).getByRole('tab', { name: 'Hooks' }))
    expect(screen.getByRole('heading', { name: 'Hooks' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.queryByRole('textbox', { name: 'Hooks JSON' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    expect(screen.getByRole('textbox', { name: 'Hooks JSON' })).toBeInTheDocument()
    expect(await screen.findByRole('heading', { name: 'Recent hook runs' })).toBeInTheDocument()
  })

  it('switches language live in General settings, persists via desktop bridge, and updates document lang without reload', async () => {
    const initial: DesktopLanguage = { language: 'en', ask: false }
    const setLanguage = vi.fn(async (language: Language) => ({ language, ask: false }))
    window.kanbanshiftDesktop = {
      platform: 'win32',
      version: '0.13.3',
      initialLanguage: initial,
      getLanguage: vi.fn(async () => initial),
      setLanguage,
      getUpdate: vi.fn(async () => ({ state: 'none' as const })),
      checkForUpdate: vi.fn(async () => ({ state: 'none' as const })),
      installUpdate: vi.fn(async () => ({ state: 'none' as const })),
      cancelUpdate: vi.fn(async () => ({ state: 'none' as const })),
      getUpdateMode: vi.fn(async () => 'check' as const),
      setUpdateMode: vi.fn(async (mode) => mode),
      onUpdate: vi.fn(() => () => undefined),
      notify: vi.fn(),
      onOpenTicket: vi.fn(() => () => undefined),
    } satisfies KanbanShiftDesktop
    initLanguage()

    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="dark"
        onThemeChange={vi.fn()}
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        section="general"
        onSectionChange={vi.fn()}
      />,
    )

    const languageGroup = screen.getByRole('radiogroup', { name: 'Display language' })
    expect(within(languageGroup).getByRole('radio', { name: 'English' })).toHaveAttribute('aria-checked', 'true')

    await act(async () => {
      fireEvent.click(within(languageGroup).getByRole('radio', { name: viCatalog['language.vi'] }))
    })

    await waitFor(() => {
      expect(setLanguage).toHaveBeenCalledWith('vi')
      expect(document.documentElement.lang).toBe('vi')
      expect(screen.getByRole('heading', { name: viCatalog['settings.title'] })).toBeInTheDocument()
      expect(screen.getByRole('heading', { name: viCatalog['language.sectionTitle'] })).toBeInTheDocument()
      expect(screen.getByRole('heading', { name: viCatalog['settings.general.appearance.title'] })).toBeInTheDocument()
    })

    const nav = screen.getByRole('navigation', { name: viCatalog['settings.navAria'] })
    expect(within(nav).getByRole('button', { name: viCatalog['settings.section.general'] })).toBeInTheDocument()
    expect(within(nav).getByRole('button', { name: viCatalog['settings.section.updates'] })).toBeInTheDocument()
  })

  it('shows a localized save error when desktop persistence fails while keeping the chosen language active', async () => {
    const initial: DesktopLanguage = { language: 'en', ask: false }
    window.kanbanshiftDesktop = {
      platform: 'win32',
      version: '0.13.3',
      initialLanguage: initial,
      getLanguage: vi.fn(async () => initial),
      setLanguage: vi.fn(async () => {
        throw new Error('denied')
      }),
      getUpdate: vi.fn(async () => ({ state: 'none' as const })),
      checkForUpdate: vi.fn(async () => ({ state: 'none' as const })),
      installUpdate: vi.fn(async () => ({ state: 'none' as const })),
      cancelUpdate: vi.fn(async () => ({ state: 'none' as const })),
      getUpdateMode: vi.fn(async () => 'check' as const),
      setUpdateMode: vi.fn(async (mode) => mode),
      onUpdate: vi.fn(() => () => undefined),
      notify: vi.fn(),
      onOpenTicket: vi.fn(() => () => undefined),
    } satisfies KanbanShiftDesktop
    initLanguage()

    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="dark"
        onThemeChange={vi.fn()}
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        section="general"
        onSectionChange={vi.fn()}
      />,
    )

    const languageGroup = screen.getByRole('radiogroup', { name: 'Display language' })
    await act(async () => {
      fireEvent.click(within(languageGroup).getByRole('radio', { name: viCatalog['language.vi'] }))
    })

    const languageCard = await screen.findByRole('region', { name: viCatalog['language.sectionTitle'] })
    expect(await within(languageCard).findByRole('alert')).toHaveTextContent(viCatalog['language.saveError'])
    expect(document.documentElement.lang).toBe('vi')
  })
})
