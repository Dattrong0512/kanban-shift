import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Project } from '../lib/types'
import { COLUMNS } from '../lib/workflow'
import { AppShell, PANEL } from './AppShell'

const system = { version: '0.1.0', startedAt: 1_765_700_000_000, workingSetMb: 61.4, activeAgents: 2, queueLength: 1 }

const sampleProjects: Project[] = [
  { id: 'p1', name: 'shop-api', repoPath: 'C:\\src\\shop-api', currentBranch: 'main', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 2 },
  { id: 'p2', name: 'web-client', repoPath: 'C:\\src\\web-client', currentBranch: 'dev', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 1 },
]

function stubEmptyApiFetch() {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if (url.includes('/jira/connection')) {
        return Promise.resolve(
          Response.json({
            status: 'disconnected',
            authKind: null,
            accountEmail: null,
            cloudId: null,
            siteUrl: null,
            sites: [],
            authorizeUrl: null,
            error: null,
            lastTestedAt: null,
          }),
        )
      }

      if (url.includes('/verification')) {
        return Promise.resolve(Response.json({ commands: [] }))
      }

      if (url.includes('/permission-rules')) {
        return Promise.resolve(Response.json({ builtIn: { alwaysDenied: [], alwaysAllowed: [] }, rules: [] }))
      }

      if (url.includes('/embeddings')) {
        return Promise.resolve(Response.json({ provider: 'none', endpoint: null, model: '' }))
      }

      if (url.includes('/automation')) {
        return Promise.resolve(Response.json({ events: [], suggestions: [], rules: [], runs: [] }))
      }

      if (url.includes('/agent-config/global')) {
        return Promise.resolve(Response.json({ projects: [], events: ['BeforeStepStart'], skills: [], hooks: [] }))
      }

      if (url.includes('/git/status')) {
        return Promise.resolve(
          Response.json({
            branch: 'main',
            detached: false,
            headSha: 'abc1234',
            upstream: 'origin/main',
            ahead: 0,
            behind: 0,
            hasCommits: true,
            lastFetchedAt: null,
            hasTrackedChanges: false,
            isClean: true,
            files: [],
          }),
        )
      }

      if (url.includes('/tickets') && !url.includes('/workflows')) {
        return Promise.resolve(
          Response.json([
            {
              id: 't1',
              issueKey: 'PROJ-42',
              title: 'Add audit trail',
              type: 'Story',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'To Do',
              column: 'backlog',
              substate: null,
              version: 1,
              acCount: 2,
              acFound: true,
              lastActivityAt: 0,
            },
          ]),
        )
      }

      return Promise.resolve(Response.json([]))
    }),
  )
}

describe('AppShell', () => {
  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
    document.documentElement.classList.remove('dark')
    delete document.documentElement.dataset.theme
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('renders 3 sidebar items (Board, Jira, Settings), pill top bar controls, and removes the bottom status bar', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const mainNav = screen.getByRole('navigation', { name: 'Main' })
    const navButtons = within(mainNav)
      .getAllByRole('button')
      .map((b) => b.textContent)
      .filter((t) => t && t.length > 0)
    expect(navButtons).toEqual(['Board', 'Jira', 'Settings'])

    for (const c of COLUMNS) {
      expect(screen.getByRole('heading', { name: c.label })).toBeInTheDocument()
    }

    const header = screen.getByRole('banner', { name: 'Top bar' })
    const projectSelect = within(header).getByLabelText('Project')
    expect(projectSelect).toHaveClass('rounded-full')
    expect(within(header).getByRole('option', { name: 'Manage projects…' })).toBeInTheDocument()
    expect(await within(header).findByRole('button', { name: /main/ })).toHaveClass('rounded-full')

    const indicator = within(header).getByRole('status', { name: 'Connection' })
    expect(indicator).toHaveTextContent('Connected')
    expect(indicator).toHaveAttribute('title', 'Connected')
    expect(screen.queryByRole('contentinfo')).not.toBeInTheDocument()
    expect(screen.queryByText('RAM 61 MB')).not.toBeInTheDocument()
  })

  it('opens Projects management when selecting Manage projects from the top bar', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    expect(await screen.findByRole('button', { name: /main/ })).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Project'), { target: { value: '__manage' } })

    expect(screen.getByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    const projectsCard = screen.getByRole('region', { name: 'Projects' })
    expect(within(projectsCard).getByRole('heading', { name: 'Projects' })).toBeInTheDocument()
    expect(within(projectsCard).getByText('shop-api')).toBeInTheDocument()
  })

  it('moves RAM, Agents, and Queue telemetry into Settings -> Diagnostics', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} />)

    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Settings' }))
    const settingsNav = screen.getByRole('navigation', { name: 'Settings sections' })
    fireEvent.click(within(settingsNav).getByRole('button', { name: 'Diagnostics' }))

    expect(screen.getByText('RAM 61 MB')).toBeInTheDocument()
    expect(screen.getByText('Agents: 2')).toBeInTheDocument()
    expect(screen.getByText('Queue: 1')).toBeInTheDocument()
    expect(screen.getByText('v0.1.0')).toBeInTheDocument()
  })

  it('opens the command palette from the top-bar search button and Ctrl+K to reach every page, settings section, theme, and ticket', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    expect(document.documentElement).not.toHaveClass('dark')

    // Open via top-bar search trigger button.
    fireEvent.click(screen.getByRole('button', { name: /Open command palette/ }))
    const dialog = screen.getByRole('dialog', { name: 'Command palette' })
    const searchInput = within(dialog).getByRole('combobox', { name: /command or ticket key/ })
    expect(searchInput).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Go to Board/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Go to Jira/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Go to Settings/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: General/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Manage projects/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Providers/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Jira/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Global defaults/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Verification/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Permissions/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Memory/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Automation/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Settings: Diagnostics/ })).toBeInTheDocument()
    expect(await within(dialog).findByRole('option', { name: /PROJ-42 Add audit trail/ })).toBeInTheDocument()

    // Jump straight to Settings -> Global defaults via palette.
    fireEvent.change(searchInput, { target: { value: 'global defaults' } })
    fireEvent.keyDown(searchInput, { key: 'Enter' })
    expect(await screen.findByRole('heading', { name: 'Global defaults' })).toBeInTheDocument()

    // Jump straight to Settings -> Automation (mapped to AI agent -> Skills tab) via palette.
    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const automationInput = screen.getByRole('combobox', { name: /command or ticket key/ })
    fireEvent.change(automationInput, { target: { value: 'automation' } })
    fireEvent.keyDown(automationInput, { key: 'Enter' })
    expect(await screen.findByRole('heading', { name: 'Skills' })).toBeInTheDocument()

    // Switch themes via Ctrl+K.
    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const input = screen.getByRole('combobox', { name: /command or ticket key/ })
    fireEvent.change(input, { target: { value: 'dark theme' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(screen.queryByRole('dialog', { name: 'Command palette' })).not.toBeInTheDocument()
    expect(document.documentElement).toHaveClass('dark')
    expect(document.documentElement.dataset.theme).toBe('dark')

    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const secondInput = screen.getByRole('combobox', { name: /command or ticket key/ })
    expect(secondInput).toHaveValue('')
    fireEvent.change(secondInput, { target: { value: 'system theme' } })
    fireEvent.keyDown(secondInput, { key: 'Enter' })

    expect(document.documentElement.dataset.theme).toBe('system')
  })

  it('collapses and expands the sidebar with [ and ]', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={null} />)
    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Board' })).toHaveTextContent('Board')
    fireEvent.keyDown(window, { key: '[' })
    expect(screen.getByRole('button', { name: 'Board' })).not.toHaveTextContent('Board')
    fireEvent.keyDown(window, { key: ']' })
    expect(screen.getByRole('button', { name: 'Board' })).toHaveTextContent('Board')
  })

  it('resizes the right panel from the keyboard within Warm Paper limits (480px default, 360-760px)', async () => {
    stubEmptyApiFetch()
    expect(PANEL).toEqual({ min: 360, max: 760, initial: 480 })
    render(<AppShell connection="connected" system={null} />)
    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()

    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Open right panel' }))

    const sep = screen.getByRole('separator', { name: 'Resize right panel' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.initial))
    fireEvent.keyDown(sep, { key: 'ArrowLeft' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.initial + 16))
    fireEvent.keyDown(sep, { key: 'Home' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.max))
    fireEvent.keyDown(sep, { key: 'End' })
    expect(sep).toHaveAttribute('aria-valuenow', String(PANEL.min))
    expect(screen.getByRole('complementary', { name: 'Ticket panel' }).style.width).toBe(`${PANEL.min}px`)
  })

  it('shows a visible non-colour cue in the top bar when disconnected', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="reconnecting" system={null} />)
    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()
    const header = screen.getByRole('banner', { name: 'Top bar' })
    const indicator = within(header).getByRole('status', { name: 'Connection' })
    expect(indicator).toHaveTextContent('Reconnecting…')
    expect(indicator.querySelector('svg')).not.toBeNull()
  })

  it('shows the workspace setup notice and opens Settings -> Providers and Settings -> Jira from its actions', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(notice).toHaveTextContent('Finish setup:')

    fireEvent.click(within(notice).getByRole('button', { name: 'Provider settings' }))
    expect(screen.getByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    const settingsNav = screen.getByRole('navigation', { name: 'Settings sections' })
    expect(within(settingsNav).getByRole('button', { name: 'Providers' })).toHaveAttribute('aria-current', 'location')
    expect(await screen.findByRole('heading', { name: 'Providers' })).toBeInTheDocument()

    fireEvent.click(within(notice).getByRole('button', { name: 'Connect Jira' }))
    expect(within(settingsNav).getByRole('button', { name: 'Jira' })).toHaveAttribute('aria-current', 'location')
    expect(await screen.findByRole('button', { name: 'Connect with Atlassian' })).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Project Jira settings' })).not.toBeInTheDocument()
  })

  it('opens the Jira Board source card when clicking the empty Backlog CTA while Jira is connected', async () => {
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
              cloudId: 'cloud-1',
              siteUrl: 'https://your-site.atlassian.net',
              sites: [{ cloudId: 'cloud-1', name: 'your-site', url: 'https://your-site.atlassian.net' }],
              authorizeUrl: null,
              error: null,
              lastTestedAt: 1,
            }),
          )
        }

        if (url.includes('/jira/board-source')) {
          return Promise.resolve(Response.json(null))
        }

        if (url.includes('/jira/projects')) {
          return Promise.resolve(Response.json([{ key: 'ABC', name: 'Alpha' }]))
        }

        if (url.endsWith('/jira')) {
          return Promise.resolve(
            Response.json({
              jiraProjectKey: null,
              acSource: { kind: 'heading', headings: ['Acceptance Criteria'] },
              requirementAuthors: [],
            }),
          )
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            Response.json({
              branch: 'main',
              detached: false,
              headSha: 'abc1234',
              upstream: 'origin/main',
              ahead: 0,
              behind: 0,
              hasCommits: true,
              lastFetchedAt: null,
              hasTrackedChanges: false,
              isClean: true,
              files: [],
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const cta = await screen.findByRole('button', { name: 'Load tickets from a Jira board' })
    fireEvent.click(cta)

    expect(await screen.findByRole('heading', { name: 'Board source' })).toBeInTheDocument()
  })
})
