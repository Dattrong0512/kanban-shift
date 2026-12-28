import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { resetDiffStore } from '../features/git/diffStore'
import { resetWorkspaceLayoutForTests } from '../features/workspace'
import type { Project } from '../lib/types'
import { AppShell } from './AppShell'
import { BoardScreen, DockScreen } from './ticketScreens'

const sampleProjects: Project[] = [
  { id: 'p1', name: 'shop-api', repoPath: 'C:\\src\\shop-api', currentBranch: 'main', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 2 },
  { id: 'p2', name: 'web-client', repoPath: 'C:\\src\\web-client', currentBranch: 'dev', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 1 },
]

function stubShellApi() {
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

      if (url.endsWith('/tickets/t1')) {
        return Promise.resolve(
          Response.json({
            id: 't1',
            projectId: 'p1',
            issueKey: 'PROJ-42',
            title: 'Add audit trail',
            type: 'Story',
            priority: 'Medium',
            labels: [],
            jiraStatus: 'To Do',
            jiraUrl: null,
            column: 'implement',
            substate: 'running',
            version: 1,
            description: 'Track user changes.',
            acFound: true,
            acceptanceCriteria: [{ key: 'AC-1', text: 'Log writes', state: 'active' }],
            versions: [{ number: 1, changeSummary: 'Imported from Jira.', createdAt: 1 }],
            lastRefreshedAt: 1,
            createdAt: 1,
            links: [],
            commentCount: 0,
          }),
        )
      }

      if (url.endsWith('/tickets/t1/workflow')) {
        return Promise.resolve(
          Response.json({
            ticketId: 't1',
            projectId: 'p1',
            column: 'implement',
            substate: 'running',
            reason: null,
            detail: null,
            revision: 1,
            budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
            workspacePath: null,
            workspaceMode: null,
            branch: null,
            codeProvider: null,
            reviewProvider: null,
            steps: [],
            acceptanceCriteria: null,
            plan: null,
            reviews: [],
            tests: [],
            allowedActions: [],
          }),
        )
      }

      if (url.includes('/projects/p1/tickets')) {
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
              column: 'implement',
              substate: 'running',
              version: 1,
              acCount: 2,
              acFound: true,
              lastActivityAt: 100,
            },
          ]),
        )
      }

      if (url.includes('/projects/p2/tickets')) {
        return Promise.resolve(
          Response.json([
            {
              id: 't2',
              issueKey: 'WEB-7',
              title: 'Polish header spacing',
              type: 'Task',
              priority: 'Low',
              labels: [],
              jiraStatus: 'To Do',
              column: 'backlog',
              substate: null,
              version: 1,
              acCount: 0,
              acFound: true,
              lastActivityAt: 50,
            },
          ]),
        )
      }

      if (url.includes('/memory')) {
        return Promise.resolve(
          Response.json({ items: [], totalCount: 0, pendingCount: 0, verifiedCount: 0, archivedCount: 0 }),
        )
      }

      if (url.includes('/api/usage?')) {
        return Promise.resolve(
          Response.json({
            days: 30,
            generatedAt: 1,
            summary: {
              tokensToday: 0,
              turnsToday: 0,
              ticketsToday: 0,
              tokens7Days: 0,
              previous7DaysTokens: 0,
              tokens7DaysDeltaPercent: null,
              reportedCost7DaysUsd: 0,
              agentsRunning: 0,
              agentsWaiting: 0,
            },
            daily: [],
            byTicket: [],
            quotas: [],
          }),
        )
      }

      return Promise.resolve(Response.json([]))
    }),
  )
}

describe('AppShell redesign navigation and layout', () => {
  beforeAll(async () => {
    await Promise.all([
      BoardScreen.preload(),
      DockScreen.preload(),
      import('../features/memory/MemoryView'),
      import('../features/settings/SettingsView'),
      import('./TicketWorkspaceOverlay'),
    ])
  }, 15000)

  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
    window.history.replaceState(null, '', '/')
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 })
    resetDiffStore()
    resetWorkspaceLayoutForTests()
    stubShellApi()
  })

  afterEach(() => {
    window.history.replaceState(null, '', '/')
    vi.unstubAllGlobals()
  })

  it('defaults to Chat on fresh open with exactly 6 primary destinations and no Find/New Session', async () => {
    render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)

    expect(await screen.findByRole('heading', { name: 'Chat' })).toBeInTheDocument()

    const primaryNav = screen.getByRole('navigation', { name: 'Main' })
    const pinnedNav = screen.getByRole('navigation', { name: 'Pinned navigation' })

    expect(within(primaryNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Chat',
      'Jira',
      'Board',
      'Agents',
    ])
    expect(within(pinnedNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Usage',
      'Settings',
    ])

    expect(within(primaryNav).getByRole('button', { name: 'Chat' })).toHaveAttribute('aria-current', 'page')
    expect(screen.queryByRole('navigation', { name: 'Tickets' })).not.toBeInTheDocument()
    expect(screen.queryByText('No tickets yet.')).not.toBeInTheDocument()
    expect(screen.getByRole('main').querySelector('[data-chat-canvas="true"]')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Find/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /New session/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Teams/i })).not.toBeInTheDocument()
    expect(within(primaryNav).queryByRole('button', { name: 'Memory' })).not.toBeInTheDocument()

    // Memory remains accessible in context from Chat via the top bar.
    const topBar = screen.getByRole('banner', { name: 'Workspace top bar' })
    fireEvent.click(within(topBar).getByRole('button', { name: 'Memory' }))
    expect(await screen.findByRole('heading', { name: 'Memory' })).toBeInTheDocument()
  })

  it('collapses into the 6-destination icon rail and expands back from the top bar', async () => {
    render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)

    fireEvent.click(screen.getByRole('button', { name: 'Close sidebar' }))

    expect(screen.queryByRole('complementary', { name: 'Workspaces' })).not.toBeInTheDocument()
    const rail = screen.getByRole('navigation', { name: 'Main' })
    expect(within(rail).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Chat',
      'Jira',
      'Board',
      'Agents',
      'Usage',
      'Settings',
    ])

    const topBar = screen.getByRole('banner', { name: 'Workspace top bar' })
    fireEvent.click(within(topBar).getByRole('button', { name: 'Open sidebar' }))
    expect(screen.getByRole('complementary', { name: 'Workspaces' })).toBeInTheDocument()
  })

  it('supports keyboard ArrowDown, ArrowUp, Home, and End navigation across primary destinations', () => {
    render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const sidebar = screen.getByRole('complementary', { name: 'Workspaces' })
    const chatBtn = within(sidebar).getByRole('button', { name: 'Chat' })
    const jiraBtn = within(sidebar).getByRole('button', { name: 'Jira' })
    const usageBtn = within(sidebar).getByRole('button', { name: 'Usage' })
    const settingsBtn = within(sidebar).getByRole('button', { name: 'Settings' })

    chatBtn.focus()
    fireEvent.keyDown(chatBtn, { key: 'ArrowDown' })
    expect(jiraBtn).toHaveFocus()
    fireEvent.keyDown(jiraBtn, { key: 'End' })
    expect(settingsBtn).toHaveFocus()
    fireEvent.keyDown(settingsBtn, { key: 'ArrowUp' })
    expect(usageBtn).toHaveFocus()
    fireEvent.keyDown(usageBtn, { key: 'Home' })
    expect(chatBtn).toHaveFocus()
  })

  it('preserves valid deep links on mount and falls back to Chat for invalid links', async () => {
    window.history.replaceState(null, '', '/?view=board')
    const { unmount } = render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)
    expect(screen.getByRole('tablist', { name: 'Board view' })).toBeInTheDocument()
    unmount()

    window.history.replaceState(null, '', '/#/memory')
    const memoryRender = render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)
    expect(await screen.findByRole('heading', { name: 'Memory' })).toBeInTheDocument()
    memoryRender.unmount()

    window.history.replaceState(null, '', '/?view=settings&section=jira')
    const settingsRender = render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)
    expect(await screen.findByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'Connect with Atlassian' })).toBeInTheDocument()
    settingsRender.unmount()

    window.history.replaceState(null, '', '/?view=invalid')
    render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)
    expect(await screen.findByRole('heading', { name: 'Chat' })).toBeInTheDocument()
  })

  it('switches workspace cleanly and preserves project tickets', async () => {
    const onSelectProject = vi.fn()
    const { rerender } = render(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={onSelectProject}
      />,
    )

    const sidebar = screen.getByRole('complementary', { name: 'Workspaces' })
    expect(within(sidebar).queryByRole('navigation', { name: 'Tickets' })).not.toBeInTheDocument()
    const select = within(sidebar).getByLabelText('Project', { selector: 'select' })
    fireEvent.change(select, { target: { value: '__toggleTickets' } })
    expect(await within(sidebar).findByRole('button', { name: /PROJ-42/ })).toBeInTheDocument()
    fireEvent.change(select, { target: { value: 'p2' } })
    expect(onSelectProject).toHaveBeenCalledWith('p2')

    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[1]}
        onSelectProject={onSelectProject}
      />,
    )

    expect(await within(sidebar).findByRole('button', { name: /WEB-7/ })).toBeInTheDocument()
    fireEvent.change(select, { target: { value: '__toggleTickets' } })
    expect(within(sidebar).queryByRole('navigation', { name: 'Tickets' })).not.toBeInTheDocument()
  })

  it('renders real ProjectChat on fresh open without interim ticket dashboard or Jira claim', async () => {
    const onSelectProject = vi.fn()
    const onAddProject = vi.fn()

    render(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={onSelectProject}
        onAddProject={onAddProject}
      />,
    )

    expect(await screen.findByRole('heading', { name: 'Chat' })).toBeInTheDocument()
    expect(screen.getByTestId('project-chat-composer')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Message agent' })).toBeInTheDocument()
    expect(screen.getByTestId('project-folder-trigger')).toHaveTextContent('shop-api')
    expect(screen.queryByRole('region', { name: 'Recent ticket chats' })).not.toBeInTheDocument()
    expect(screen.queryByText(/Import tickets from Jira/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Open Jira' })).not.toBeInTheDocument()

    // Selecting another project through ProjectChat's folder menu passes the project id to AppShell.
    fireEvent.click(screen.getByTestId('project-folder-trigger'))
    const picker = screen.getByRole('dialog', { name: 'Select repository' })
    fireEvent.click(within(picker).getByRole('option', { name: /web-client/ }))
    expect(onSelectProject).toHaveBeenCalledWith('p2')
  })

  it('shows a clear Open folder state with no Jira requirement when no project is selected', () => {
    const onAddProject = vi.fn()

    render(
      <AppShell
        connection="connected"
        projects={[]}
        currentProject={null}
        onAddProject={onAddProject}
      />,
    )

    expect(screen.getByRole('heading', { name: 'Chat' })).toBeInTheDocument()
    expect(screen.queryByTestId('project-chat-composer')).not.toBeInTheDocument()
    expect(screen.queryByText(/Jira/i, { selector: 'main p, main button' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Open folder' }))
    expect(onAddProject).toHaveBeenCalledOnce()
  })

  it('keeps per-project chat draft and restores session when switching views and projects', async () => {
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

        if (url.endsWith('/api/projects/p1/sessions')) {
          return Promise.resolve(
            Response.json([
              {
                id: 's1',
                projectId: 'p1',
                ticketId: null,
                workflowStep: null,
                provider: 'claudeCode',
                mode: 'ask',
                status: 'idle',
                createdAt: 100,
              },
            ]),
          )
        }

        if (url.endsWith('/api/projects/p1/sessions/s1')) {
          return Promise.resolve(
            Response.json({
              session: {
                id: 's1',
                projectId: 'p1',
                ticketId: null,
                workflowStep: null,
                provider: 'claudeCode',
                mode: 'ask',
                status: 'idle',
                createdAt: 100,
              },
              messages: [
                {
                  id: 'm1',
                  seq: 1,
                  seqLast: 1,
                  role: 'assistant',
                  content: 'Restored session for shop-api',
                  status: 'complete',
                  createdAt: 101,
                  completedAt: 102,
                },
              ],
              events: [],
            }),
          )
        }

        if (url.endsWith('/api/projects/p2/sessions')) {
          return Promise.resolve(Response.json([]))
        }

        if (url.endsWith('/api/providers')) {
          return Promise.resolve(Response.json([]))
        }

        if (url.includes('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    const { rerender } = render(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(await screen.findByText('Restored session for shop-api')).toBeInTheDocument()
    const input = screen.getByRole('textbox', { name: 'Message agent' })
    fireEvent.change(input, { target: { value: 'Draft for shop-api' } })
    expect(input).toHaveValue('Draft for shop-api')

    // Switch to Board and back to Chat: draft and session both restore.
    const primaryNav = screen.getByRole('navigation', { name: 'Main' })
    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Board' }))
    expect(screen.getByRole('tablist', { name: 'Board view' })).toBeInTheDocument()
    expect(screen.queryByTestId('project-chat-composer')).not.toBeInTheDocument()
    expect(screen.getByRole('main').querySelector('[data-chat-canvas="true"]')).not.toBeInTheDocument()

    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Chat' }))
    expect(screen.getByRole('main').querySelector('[data-chat-canvas="true"]')).toBeInTheDocument()
    expect(await screen.findByText('Restored session for shop-api')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Message agent' })).toHaveValue('Draft for shop-api')

    // Switch to p2: p1 draft does not leak into p2.
    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[1]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(screen.getByRole('textbox', { name: 'Message agent' })).toHaveValue('')
    fireEvent.change(screen.getByRole('textbox', { name: 'Message agent' }), { target: { value: 'Draft for web-client' } })

    // Switch back to p1: p1 draft and session return cleanly.
    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(await screen.findByText('Restored session for shop-api')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Message agent' })).toHaveValue('Draft for shop-api')
  })

  it('opens a URL ticket deep link once when the project is loaded immediately and never reopens after close, project switch, or navigation', async () => {
    window.history.replaceState(null, '', '/?ticket=t1')

    const { rerender } = render(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    const overlay = await screen.findByRole('dialog')
    const overlayHeader = overlay.querySelector('header[aria-label="Workspace navigation"]')
    expect(overlayHeader).not.toBeNull()
    expect(within(overlayHeader as HTMLElement).getByText('PROJ-42')).toBeInTheDocument()

    // Close the overlay and confirm unrelated rerenders do not reopen it.
    fireEvent.click(within(overlay).getByRole('button', { name: 'Back to board' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    rerender(
      <AppShell
        connection="reconnecting"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    // Switching to another project and back must not reopen the deep-linked ticket.
    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[1]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    // Navigating away to Chat and back to Board must not reopen it.
    const primaryNav = screen.getByRole('navigation', { name: 'Main' })
    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Chat' }))
    expect(await screen.findByTestId('project-chat-composer')).toBeInTheDocument()
    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Board' }))
    expect(screen.getByRole('tablist', { name: 'Board view' })).toBeInTheDocument()
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('opens a URL ticket deep link once when the project loads later, scoped only to that first project', async () => {
    window.history.replaceState(null, '', '/?ticket=t1')

    const { rerender } = render(
      <AppShell
        connection="connected"
        projects={[]}
        currentProject={null}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    // First project arrives later: ticket deep link opens once for p1.
    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    const overlay = await screen.findByRole('dialog')
    const overlayHeader = overlay.querySelector('header[aria-label="Workspace navigation"]')
    expect(overlayHeader).not.toBeNull()
    expect(within(overlayHeader as HTMLElement).getByText('PROJ-42')).toBeInTheDocument()

    // Switching directly to p2 hides p1's ticket overlay and does not open t1 on p2.
    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[1]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()

    // Closing or returning to p1 after navigation must not reopen t1.
    const primaryNav = screen.getByRole('navigation', { name: 'Main' })
    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Chat' }))
    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Board' }))

    rerender(
      <AppShell
        connection="connected"
        projects={sampleProjects}
        currentProject={sampleProjects[0]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })
})
