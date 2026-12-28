import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import type { TerminalDescriptor } from '../features/agents/terminalApi'
import type { Project } from '../lib/types'
import { loadTheme } from '../lib/theme'
import { resetDiffStore } from '../features/git/diffStore'
import { resetWorkspaceLayoutForTests } from '../features/workspace'
import { COLUMNS } from '../features/workflow/workflowApi'
import { AppShell, PANEL } from './AppShell'
import { BoardScreen, DockScreen } from './ticketScreens'

/** A ticket workspace without changed files, as `GET …/git/changes` returns it. */
const NO_CHANGES = {
  mode: 'current',
  baseRef: 'HEAD',
  mergeBaseSha: null,
  headSha: 'abc1234',
  generation: 1,
  totalFiles: 0,
  totalAdditions: 0,
  totalDeletions: 0,
  contentBudgetBytes: 8 * 1024 * 1024,
  contentUsedBytes: 0,
  files: [],
}

vi.mock('../features/agents/TerminalView', () => ({
  TerminalView: ({ terminal, active }: { terminal: TerminalDescriptor; active: boolean }) => (
    <div data-testid={`mock-term-${terminal.terminalId}`} data-active={active ? 'true' : 'false'}>
      Mock terminal {terminal.ticketKey}
    </div>
  ),
}))

const system = { version: '0.1.0', startedAt: 1_765_700_000_000, workingSetMb: 61.4, activeAgents: 2, queueLength: 1 }

const sampleProjects: Project[] = [
  { id: 'p1', name: 'shop-api', repoPath: 'C:\\src\\shop-api', currentBranch: 'main', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 2 },
  { id: 'p2', name: 'web-client', repoPath: 'C:\\src\\web-client', currentBranch: 'dev', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 1 },
]

interface StubOptions {
  terminals?: TerminalDescriptor[]
  workflows?: Array<{
    ticketId: string
    column: string
    substate: string
    reason: string | null
    revision: number
    branch: string | null
    codeProvider: string | null
    lastTest: string | null
    lastCodeReview: string | null
    updatedAt: number
  }>
}

function stubEmptyApiFetch(opts: StubOptions = {}) {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if (url.includes('/git/changes')) {
        return Promise.resolve(Response.json(NO_CHANGES))
      }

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

      if (url.includes('/api/usage?')) {
        return Promise.resolve(
          Response.json({
            days: 30,
            generatedAt: system.startedAt,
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

      if (url.includes('/terminals')) {
        return Promise.resolve(Response.json(opts.terminals ?? []))
      }

      if (url.includes('/workflows')) {
        return Promise.resolve(Response.json(opts.workflows ?? []))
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
            column: 'backlog',
            substate: null,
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

      if (url.includes('/projects/') && url.endsWith('/tickets')) {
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
  beforeAll(async () => {
    await Promise.all([
      BoardScreen.preload(),
      DockScreen.preload(),
      import('../features/agents/TerminalLaunchDialog'),
      import('../features/agents/TerminalTabPanel'),
      import('../features/chat/TicketChatPane'),
      import('../features/git/MultiFileDiffFeed'),
      import('../features/jira/JiraView'),
      import('../features/memory/MemoryView'),
      import('../features/settings/SettingsView'),
      import('../features/tickets/TicketPanel'),
      import('../features/usage/UsageView'),
      import('../features/workflow/StartTicketModal'),
      import('./ChangesWorkspace'),
      import('./TicketWorkspaceOverlay'),
    ])
  }, 15000)

  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 })
    resetDiffStore()
    resetWorkspaceLayoutForTests()
    document.documentElement.classList.remove('dark')
    delete document.documentElement.dataset.theme
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('keeps Memory open on a resume conflict and restores the same hidden terminal on request', async () => {
    const background = {
      terminalId: 'keep-me', projectId: 'p1', ticketId: 't1', ticketKey: 'PROJ-42',
      provider: 'claudeCode', status: 'running', role: 'code', permissionMode: 'acceptEdits',
      hiddenAt: 123, holdsWorkspaceLease: true, createdAt: 1, startedAt: 1, endedAt: null,
    }
    const conversation = {
      conversationId: 'c1', id: 'c1', ticketId: 't1', ticketKey: 'PROJ-42', ticketTitle: 'Add audit trail',
      provider: 'claudeCode', cliSessionId: 'older', source: 'terminal', updatedAt: 10, canResume: true,
      turnCount: 1, snippet: 'Earlier discussion', highlights: [], turns: [],
    }
    stubEmptyApiFetch()
    const fallback = fetch
    const requests: string[] = []
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {

      if (url.includes('/git/changes')) {
        return Promise.resolve(Response.json(NO_CHANGES))
      }

      requests.push(url)
      if (url.endsWith('/conversations/c1')) {
        return Promise.resolve(Response.json(conversation))
      }
      if (url.includes('/conversations')) {
        return Promise.resolve(Response.json({
          groups: [{ ...conversation, matchCount: 1, conversations: [conversation] }],
          totalConversations: 1, limit: 20, offset: 0, indexingEnabled: true,
        }))
      }
      if (url === '/api/projects/p1/terminals?includeEnded=true' || url === '/api/projects/p1/terminals') {
        return Promise.resolve(Response.json([background]))
      }
      if (url === '/api/tickets/t1/terminals') {
        return Promise.resolve(Response.json({
          code: 'terminal_already_open', error: 'Already open', activeTerminalId: 'keep-me',
        }, { status: 409 }))
      }
      if (url === '/api/terminals/keep-me/show') {
        return Promise.resolve(Response.json({ ...background, hiddenAt: null }))
      }
      if (url.includes('/memory')) {
        return Promise.resolve(Response.json({ items: [], totalCount: 0, pendingCount: 0, verifiedCount: 0, archivedCount: 0 }))
      }
      return fallback(url, init)
    }))
    render(<AppShell connection="connected" initialView="memory" projects={sampleProjects} currentProject={sampleProjects[0]} />)
    fireEvent.click(await screen.findByRole('tab', { name: 'Conversations' }, { timeout: 5000 }))
    fireEvent.click(await screen.findByText('Earlier discussion'))
    fireEvent.click(await screen.findByRole('button', { name: 'Resume in terminal' }))
    const dialog = await screen.findByRole('alertdialog', { name: 'Another terminal is open' })
    expect(screen.getByRole('tab', { name: 'Conversations' })).toHaveAttribute('aria-selected', 'true')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Go to open terminal' }))
    expect(await screen.findByRole('tab', { name: /PROJ-42 · Claude Code/ }, { timeout: 5000 })).toHaveAttribute('aria-selected', 'true')
    expect(requests.filter((url) => url === '/api/tickets/t1/terminals')).toHaveLength(1)
    expect(requests).toContain('/api/terminals/keep-me/show')
  })

  it('makes one Jira connection request for both the board and the setup notice', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" projects={sampleProjects} currentProject={sampleProjects[0]} />)

    await screen.findByRole('region', { name: 'Setup notice' })
    expect(vi.mocked(fetch).mock.calls.filter(([url]) => String(url).endsWith('/api/jira/connection'))).toHaveLength(1)
  })

  it('renders the 6 primary destinations (Chat, Jira, Board, Agents; Usage, Settings pinned), the sidebar, the Board · Changes toolbar with its branch, and the status bar', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const mainNav = screen.getByRole('navigation', { name: 'Main' })
    const pinnedNav = screen.getByRole('navigation', { name: 'Pinned navigation' })
    expect(within(mainNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Chat',
      'Jira',
      'Board',
      'Agents',
    ])
    expect(within(pinnedNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Usage',
      'Settings',
    ])
    for (const button of [...within(mainNav).getAllByRole('button'), ...within(pinnedNav).getAllByRole('button')]) {
      expect(button).toHaveAttribute('title')
    }

    // Board toolbar has only Board · Changes tabs and Filter button (no Chat tab and no Search board input; global Ctrl+K palette remains).
    const boardTabs = screen.getByRole('tablist', { name: 'Board view' })
    expect(within(boardTabs).getAllByRole('tab').map((t) => t.textContent)).toEqual(['Board', 'Changes'])
    for (const tab of within(boardTabs).getAllByRole('tab')) {
      const panel = document.getElementById(tab.getAttribute('aria-controls')!)
      expect(panel).toHaveAttribute('aria-labelledby', tab.id)
    }
    expect(screen.queryByPlaceholderText('Search board…')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Filter' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Prompt agents/i })).not.toBeInTheDocument()

    // All 8 workflow columns render.
    for (const c of COLUMNS) {
      expect(screen.getByRole('heading', { name: c.label })).toBeInTheDocument()
    }

    // Board stays unobstructed: right sidebar is closed, bottom terminal dock is hidden by default, and no floating pill appears with 0 terminals.
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(screen.queryByTestId('running-terminals-pill')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Model ·/ })).not.toBeInTheDocument()

    const sidebar = screen.getByRole('complementary', { name: 'Workspaces' })
    expect(within(sidebar).getByLabelText('Project', { selector: 'select' })).toHaveValue('p1')
    expect(within(sidebar).getByRole('option', { name: 'Manage projects…' })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: /main/ })).toBeInTheDocument()

    const statusBar = screen.getByRole('contentinfo', { name: 'Status bar' })
    const indicator = within(statusBar).getByRole('status', { name: 'Connection' })
    expect(indicator).toHaveTextContent('Connected')
    expect(indicator).toHaveAttribute('title', 'Connected')
    expect(screen.queryByText('RAM 61 MB')).not.toBeInTheDocument()
  })

  it('shows warning badge count on Board nav when tickets need attention, hides right panel off Board, and logo returns to Chat', async () => {
    stubEmptyApiFetch({
      workflows: [
        {
          ticketId: 't1',
          column: 'plan',
          substate: 'awaitingUser',
          reason: 'reviewQuestion',
          revision: 1,
          branch: 'PROJ-42-audit',
          codeProvider: 'claudeCode',
          lastTest: null,
          lastCodeReview: null,
          updatedAt: 1,
        },
      ],
    })
    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    expect(await screen.findByTestId('board-attention-badge')).toHaveTextContent('1')

    // Open right panel on Board.
    fireEvent.click(screen.getByRole('button', { name: 'Open right panel' }))
    expect(screen.getByRole('complementary', { name: 'Ticket panel' })).toBeInTheDocument()

    // Switching to Usage hides right panel and renders Usage view.
    fireEvent.click(screen.getByRole('button', { name: 'Usage' }))
    expect(await screen.findByRole('heading', { name: 'Usage' })).toBeInTheDocument()
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()

    // Clicking KanbanShift brand logo returns to the default Chat view.
    fireEvent.click(screen.getByRole('button', { name: 'KanbanShift' }))
    expect(await screen.findByRole('heading', { name: 'Chat' })).toBeInTheDocument()

    // Returning to Board restores the saved right panel.
    fireEvent.click(within(screen.getByRole('navigation', { name: 'Main' })).getByRole('button', { name: /Board/ }))
    expect(screen.getByRole('region', { name: 'Agent terminals' })).toBeInTheDocument()
    expect(screen.getByRole('complementary', { name: 'Ticket panel' })).toBeInTheDocument()
  })

  it('shows slim running-terminals pill on Board, opens workspace overlay on card double-click without Board Model control or auto-opening Ticket panel', async () => {
    const openTerm: TerminalDescriptor = {
      terminalId: 'term-42',
      projectId: 'p1',
      ticketId: 't1',
      ticketKey: 'PROJ-42',
      provider: 'claudeCode',
      profileId: null,
      model: 'sonnet',
      effort: 'medium',
      role: 'code',
      isReadOnly: false,
      permissionMode: 'acceptEdits',
      cliSessionId: 'cli-42',
      resumedFromSessionId: null,
      workspacePath: 'C:/wt/PROJ-42',
      codexHomePath: null,
      status: 'running',
      waitingCode: null,
      waitingDetail: null,
      holdsWorkspaceLease: true,
      exitCode: null,
      errorDetail: null,
      cols: 80,
      rows: 24,
      createdAt: 1000,
      startedAt: 1001,
      endedAt: null,
    }

    stubEmptyApiFetch({ terminals: [openTerm] })
    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    expect(screen.queryByPlaceholderText('Search board…')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Model ·/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()

    // Compact floating pill surfaces active background PTYs while full bottom dock stays hidden on Board.
    const runningPill = await screen.findByTestId('running-terminals-pill')
    expect(runningPill).toHaveTextContent('1 terminal running')

    const cardBtn = await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    fireEvent.doubleClick(cardBtn)

    const overlay = await screen.findByRole('dialog')
    expect(within(overlay).getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true')
    expect(within(overlay).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(overlay).getByRole('tab', { name: 'Logs' })).toHaveAttribute('aria-selected', 'false')

    // Board toolbar still has no duplicate Model control, and Board right sidebar stays closed.
    expect(screen.queryByRole('button', { name: /^Model ·/ })).not.toBeInTheDocument()
    expect(screen.getAllByRole('complementary', { name: 'Ticket panel' })).toHaveLength(1)
    expect(within(overlay).getByRole('complementary', { name: 'Ticket panel' })).toBeInTheDocument()
  })

  it('opens Projects management when selecting Manage projects from the sidebar', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    expect(await screen.findByRole('button', { name: /main/ })).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Project', { selector: 'select' }), { target: { value: '__manage' } })

    expect(await screen.findByRole('heading', { name: 'Settings' })).toBeInTheDocument()
    const projectsCard = screen.getByRole('region', { name: 'Projects' })
    expect(within(projectsCard).getByRole('heading', { name: 'Projects' })).toBeInTheDocument()
    expect(within(projectsCard).getByText('shop-api')).toBeInTheDocument()
  })

  it('moves RAM, Agents, and Queue telemetry into Settings -> Diagnostics', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} />)

    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Settings' }))
    const settingsNav = await screen.findByRole('navigation', { name: 'Settings sections' })
    fireEvent.click(within(settingsNav).getByRole('button', { name: 'Diagnostics' }))

    expect(screen.getByText('RAM 61 MB')).toBeInTheDocument()
    expect(screen.getByText('Agents: 2')).toBeInTheDocument()
    expect(screen.getByText('Queue: 1')).toBeInTheDocument()
    expect(screen.getByText('v0.1.0')).toBeInTheDocument()
  })

  it('opens the command palette from the sidebar search button and Ctrl+K to reach every page, settings section, theme, and ticket', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const initialTheme = loadTheme()
    expect(document.documentElement.dataset.theme).toBe(initialTheme)
    if (initialTheme === 'dark') {
      expect(document.documentElement).toHaveClass('dark')
    } else {
      expect(document.documentElement).not.toHaveClass('dark')
    }

    fireEvent.click(screen.getByRole('button', { name: /Open command palette/ }))
    const dialog = screen.getByRole('dialog', { name: 'Command palette' })
    const searchInput = within(dialog).getByRole('combobox', { name: /command or ticket key/ })
    expect(searchInput).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Go to Board/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Go to Jira/ })).toBeInTheDocument()
    expect(within(dialog).getByRole('option', { name: /Go to Usage/ })).toBeInTheDocument()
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

    // Switch themes via Ctrl+K (dark default -> light -> dark -> system).
    for (const theme of ['light', 'dark']) {
      fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
      const input = screen.getByRole('combobox', { name: /command or ticket key/ })
      fireEvent.change(input, { target: { value: `${theme} theme` } })
      fireEvent.keyDown(input, { key: 'Enter' })

      expect(screen.queryByRole('dialog', { name: 'Command palette' })).not.toBeInTheDocument()
      expect(document.documentElement.classList.contains('dark')).toBe(theme === 'dark')
      expect(document.documentElement.dataset.theme).toBe(theme)
    }

    fireEvent.keyDown(window, { key: 'k', ctrlKey: true })
    const secondInput = screen.getByRole('combobox', { name: /command or ticket key/ })
    expect(secondInput).toHaveValue('')
    fireEvent.change(secondInput, { target: { value: 'system theme' } })
    fireEvent.keyDown(secondInput, { key: 'Enter' })

    expect(document.documentElement.dataset.theme).toBe('system')
  })

  it('resizes the right panel from the keyboard within Warm Paper limits (480px default, 360-760px)', async () => {
    stubEmptyApiFetch()
    expect(PANEL).toEqual({ min: 360, max: 760, initial: 480 })
    render(<AppShell connection="connected" initialView="board" system={null} />)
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

  it('shows a visible non-colour cue in the status bar when disconnected', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="reconnecting" system={null} />)
    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()
    const indicator = within(screen.getByRole('contentinfo', { name: 'Status bar' })).getByRole('status', { name: 'Connection' })
    expect(indicator).toHaveTextContent('Reconnecting…')
    expect(indicator.querySelector('svg')).not.toBeNull()
  })

  it('shows the workspace setup notice and opens Settings -> Providers and Settings -> Jira from its actions', async () => {
    stubEmptyApiFetch()
    render(<AppShell connection="connected" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(notice).toHaveTextContent('Finish setup:')

    fireEvent.click(within(notice).getByRole('button', { name: 'Provider settings' }))
    expect(await screen.findByRole('heading', { name: 'Settings' })).toBeInTheDocument()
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

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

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

    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    const cta = await screen.findByRole('button', { name: 'Load tickets from a Jira board' })
    fireEvent.click(cta)

    expect(await screen.findByRole('heading', { name: 'Board source' })).toBeInTheDocument()
  })

  it('gates Backlog tickets behind the centered Setup Modal on Move to…, Open terminal, Start, and Enter, then starts Explain without auto-locking the workspace', async () => {
    const calls: string[] = []
    const bodies: Record<string, unknown> = {}
    let started = false

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push(`${method} ${url}`)

        if (init?.body) {
          bodies[`${method} ${url}`] = JSON.parse(String(init.body))
        }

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

        if (url.includes('/git/branches')) {
          return Promise.resolve(Response.json({ local: [{ name: 'main' }], remote: [{ name: 'origin/main' }] }))
        }

        if (url === '/api/providers') {
          return Promise.resolve(
            Response.json([
              {
                kind: 'claudeCode',
                displayName: 'Claude Code',
                installed: true,
                executablePath: 'claude.exe',
                pathOverridden: false,
                version: '2.1.346',
                verifiedVersion: '2.1.346',
                versionVerified: true,
                auth: { state: 'loggedIn', method: 'subscription', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
                models: [{ id: 'sonnet', displayName: 'Sonnet', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'medium' }],
                profiles: [{ id: 'pr1', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
                loginCommand: 'claude auth login',
                installHint: 'npm install -g @anthropic-ai/claude-code',
                sandboxStatus: null,
                detectedAt: 1,
              },
            ]),
          )
        }

        if (url.endsWith('/workflow/start/preview')) {
          return Promise.resolve(
            Response.json({
              branch: 'PROJ-42-Add-audit-trail',
              path: 'C:\\src\\shop-api.worktrees\\PROJ-42',
              baseBranch: 'origin/main',
              branchExists: false,
              canReuse: false,
              commands: ['git worktree add ...'],
              problems: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/tickets/t1/terminals')) {
          return Promise.resolve(
            Response.json({
              terminalId: 'term-live-1',
              projectId: 'p1',
              ticketId: 't1',
              ticketKey: 'PROJ-42',
              provider: 'claudeCode',
              profileId: null,
              model: 'sonnet',
              effort: 'medium',
              role: 'code',
              isReadOnly: false,
              permissionMode: 'acceptEdits',
              cliSessionId: 'cli-live-1',
              resumedFromSessionId: null,
              workspacePath: 'C:\\src\\shop-api.worktrees\\PROJ-42',
              codexHomePath: null,
              status: 'running',
              waitingCode: null,
              waitingDetail: null,
              holdsWorkspaceLease: true,
              exitCode: null,
              errorDetail: null,
              cols: 80,
              rows: 24,
              createdAt: 1000,
              startedAt: 1001,
              endedAt: null,
            }),
          )
        }

        if (url.endsWith('/projects/p1/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: true, fullAccessConfirmedAt: 1, providers: [] }))
        }

        if (method === 'POST' && url.endsWith('/workflow/start')) {
          started = true
          return Promise.resolve(
            Response.json({
              ticketId: 't1',
              projectId: 'p1',
              column: 'explain',
              substate: 'running',
              reason: null,
              detail: null,
              revision: 1,
              budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
              workspacePath: 'C:\\src\\shop-api.worktrees\\PROJ-42',
              workspaceMode: 'worktree',
              branch: 'PROJ-42-Add-audit-trail',
              codeProvider: 'claudeCode',
              reviewProvider: null,
              steps: [],
              acceptanceCriteria: null,
              plan: null,
              reviews: [],
              tests: [],
              allowedActions: ['cancel'],
            }),
          )
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json(
              started
                ? [
                    {
                      ticketId: 't1',
                      column: 'explain',
                      substate: 'running',
                      reason: null,
                      revision: 1,
                      branch: 'PROJ-42-Add-audit-trail',
                      codeProvider: 'claudeCode',
                      lastTest: null,
                      lastCodeReview: null,
                      updatedAt: 2,
                    },
                  ]
                : [],
            ),
          )
        }

        if (url.endsWith('/tickets/t1/workflow')) {
          return Promise.resolve(
            Response.json({
              ticketId: 't1',
              projectId: 'p1',
              column: started ? 'explain' : 'backlog',
              substate: started ? 'running' : 'idle',
              reason: null,
              detail: null,
              revision: started ? 1 : 0,
              budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
              workspacePath: started ? 'C:\\src\\shop-api.worktrees\\PROJ-42' : null,
              workspaceMode: started ? 'worktree' : null,
              branch: started ? 'PROJ-42-Add-audit-trail' : null,
              codeProvider: started ? 'claudeCode' : null,
              reviewProvider: null,
              steps: [],
              acceptanceCriteria: null,
              plan: null,
              reviews: [],
              tests: [],
              allowedActions: started ? ['cancel'] : ['start'],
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
              column: started ? 'explain' : 'backlog',
              substate: started ? 'running' : null,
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

        if (url.includes('/projects/') && url.endsWith('/tickets')) {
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
                column: started ? 'explain' : 'backlog',
                substate: started ? 'running' : null,
                version: 1,
                acCount: 1,
                acFound: true,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    // Pressing Enter on a Backlog card opens the Setup Gate Modal (not TerminalLaunchDialog).
    const cardBtn = await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    fireEvent.keyDown(cardBtn, { key: 'Enter' })
    const setupFromEnter = await screen.findByRole('dialog', { name: /Start PROJ-42/ })
    expect(setupFromEnter).toHaveAttribute('aria-modal', 'true')
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: /Start PROJ-42/ })).not.toBeInTheDocument()

    // Move to… on Backlog opens the compact Worktree / Local branch quick-start modal and never calls /drag.
    fireEvent.click(screen.getByRole('button', { name: 'Move PROJ-42 to…' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Start…' }))
    const setupDialog = await screen.findByRole('dialog', { name: /Start PROJ-42/ })
    expect(calls.some((c) => c.includes('/drag'))).toBe(false)
    expect(within(setupDialog).getByRole('button', { name: /Worktree/ })).toHaveAttribute('aria-pressed', 'true')
    expect(within(setupDialog).getByRole('button', { name: /Local branch/ })).toHaveAttribute('aria-pressed', 'false')

    // Live editable Branch name renders inside the compact modal, and submitting Start Explain unlocks the ticket and opens the workspace overlay.
    const branchInput = within(setupDialog).getByLabelText('Branch name') as HTMLInputElement
    await waitFor(() => expect(branchInput.value).toBe('PROJ-42-Add-audit-trail'))
    const startBtn = within(setupDialog).getByRole('button', { name: 'Start Explain' })
    await waitFor(() => expect(startBtn).not.toBeDisabled())
    const terminalToggle = within(setupDialog).getByRole('checkbox', { name: 'Open live interactive terminal' })
    expect(terminalToggle).toBeChecked()
    fireEvent.click(terminalToggle)
    fireEvent.click(startBtn)

    await waitFor(() => expect(screen.queryByRole('dialog', { name: /Start PROJ-42/ })).not.toBeInTheDocument())
    expect(calls).toContain('POST /api/tickets/t1/workflow/start')
    expect(bodies['POST /api/tickets/t1/workflow/start']).toMatchObject({
      workspaceMode: 'worktree',
      codeProvider: 'claudeCode',
    })
    expect((bodies['POST /api/tickets/t1/workflow/start'] as { openTerminal?: boolean }).openTerminal).not.toBe(true)
    expect(calls.some((c) => c.endsWith('/tickets/t1/terminals'))).toBe(false)
    const workspace = await screen.findByRole('dialog')
    expect(within(workspace).getByRole('tablist', { name: 'Ticket workspace' })).toBeInTheDocument()
    expect(within(workspace).getByRole('tab', { name: 'Logs' })).toHaveAttribute('aria-selected', 'false')
  })

  it('does not re-open setup for a configured ticket returned to Backlog on click, Enter, or Move menu', async () => {
    const calls: string[] = []
    stubEmptyApiFetch({
      workflows: [
        {
          ticketId: 't1',
          column: 'backlog',
          substate: 'idle',
          reason: null,
          revision: 2,
          branch: 'PROJ-42-Add-audit-trail',
          codeProvider: 'claudeCode',
          lastTest: null,
          lastCodeReview: null,
          updatedAt: 2,
        },
      ],
    })
    const fallback = fetch
    vi.stubGlobal('fetch', vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if (url.includes('/git/changes')) {
        return Promise.resolve(Response.json(NO_CHANGES))
      }

      const method = (init?.method ?? 'GET').toUpperCase()
      calls.push(`${method} ${url}`)

      if (method === 'POST' && url.endsWith('/workflow/drag')) {
        return Promise.resolve(
          Response.json({
            ticketId: 't1',
            projectId: 'p1',
            column: 'explain',
            substate: 'running',
            reason: null,
            detail: null,
            revision: 3,
            budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
            workspacePath: 'C:\\src\\shop-api.worktrees\\PROJ-42',
            workspaceMode: 'worktree',
            branch: 'PROJ-42-Add-audit-trail',
            codeProvider: 'claudeCode',
            reviewProvider: null,
            steps: [],
            acceptanceCriteria: null,
            plan: null,
            reviews: [],
            tests: [],
            allowedActions: ['cancel'],
          }),
        )
      }

      return fallback(input, init)
    }))

    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    // Wait for workflow card to hydrate before interacting.
    const cardBtn = await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Move PROJ-42 to…' })).toBeInTheDocument())
    fireEvent.doubleClick(cardBtn)
    const overlay = await screen.findByRole('dialog')
    expect(within(overlay).getByRole('button', { name: 'Back to board' })).toBeInTheDocument()
    expect(screen.queryByRole('dialog', { name: /Start PROJ-42/ })).not.toBeInTheDocument()
    fireEvent.click(within(overlay).getByRole('button', { name: 'Back to board' }))

    // Move menu shows Explain and calls /drag directly without opening setup.
    fireEvent.click(screen.getByRole('button', { name: 'Move PROJ-42 to…' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Explain' }))
    await waitFor(() => expect(calls).toContain('POST /api/tickets/t1/workflow/drag'))
    expect(screen.queryByRole('dialog', { name: /Start PROJ-42/ })).not.toBeInTheDocument()
  })

  it('focuses the ticket terminal inside the workspace overlay when clicking the floating running-terminals pill or card, without auto-opening Board sidebar', async () => {
    const openTerm: TerminalDescriptor = {
      terminalId: 'term-42',
      projectId: 'p1',
      ticketId: 't1',
      ticketKey: 'PROJ-42',
      provider: 'claudeCode',
      profileId: null,
      model: 'sonnet',
      effort: 'medium',
      role: 'code',
      isReadOnly: false,
      permissionMode: 'acceptEdits',
      cliSessionId: 'cli-42',
      resumedFromSessionId: null,
      workspacePath: 'C:/wt/PROJ-42',
      codexHomePath: null,
      status: 'running',
      waitingCode: null,
      waitingDetail: null,
      holdsWorkspaceLease: true,
      exitCode: null,
      errorDetail: null,
      cols: 80,
      rows: 24,
      createdAt: 1000,
      startedAt: 1001,
      endedAt: null,
    }

    stubEmptyApiFetch({
      terminals: [openTerm],
      workflows: [
        {
          ticketId: 't1',
          column: 'implement',
          substate: 'running',
          reason: null,
          revision: 1,
          branch: 'PROJ-42-Add-audit-trail',
          codeProvider: 'claudeCode',
          lastTest: null,
          lastCodeReview: null,
          updatedAt: 1,
        },
      ],
    })

    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)
    const runningPill = await screen.findByTestId('running-terminals-pill')
    expect(runningPill).toHaveTextContent('1 terminal running')

    fireEvent.click(runningPill)
    const overlay = await screen.findByRole('dialog')
    // Logs is a sibling of Terminal, which shows only this ticket's terminal.
    const workspaceTabs = within(overlay).getByRole('tablist', { name: 'Ticket workspace' })
    expect(within(workspaceTabs).getAllByRole('tab')).toHaveLength(6)
    fireEvent.click(within(overlay).getByRole('tab', { name: /^Terminal/ }))
    const termTab = await within(overlay).findByRole('tab', { name: /PROJ-42 · Claude Code/ })
    expect(termTab).toHaveAttribute('aria-selected', 'true')
    expect(within(overlay).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(workspaceTabs).getByRole('tab', { name: 'Logs' })).toHaveAttribute('aria-selected', 'false')

    // The Ticket tab shows the ticket without tabs of its own.
    expect(within(overlay).queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    fireEvent.click(within(overlay).getByRole('tab', { name: 'Ticket' }))
    const ticketAside = within(overlay).getByRole('complementary', { name: 'Ticket panel' })
    expect(within(ticketAside).queryAllByRole('tab')).toHaveLength(0)

    // Closing overlay returns to unobstructed Board with right sidebar closed and floating pill intact.
    fireEvent.click(within(overlay).getByRole('button', { name: 'Back to board' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(screen.getByTestId('running-terminals-pill')).toHaveTextContent('1 terminal running')
  })

  it('opens the compact Worktree / Local branch quick-start modal on Backlog move even when project defaults exist, and starts cleanly on confirm', async () => {
    const calls: string[] = []
    const startBodies: unknown[] = []
    let started = false

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push(`${method} ${url}`)

        if (url.endsWith('/workflow-defaults')) {
          return Promise.resolve(
            Response.json({
              codeProvider: 'claudeCode',
              codeProfileId: 'prof-code',
              reviewProvider: 'codex',
              reviewProfileId: 'prof-review',
            }),
          )
        }

        if (url.endsWith('/projects/p1/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: true, fullAccessConfirmedAt: 1, providers: [] }))
        }

        if (method === 'POST' && url.endsWith('/tickets/t1/workflow/start')) {
          const parsed = JSON.parse(String(init?.body ?? '{}')) as { workspaceMode?: string }
          startBodies.push(parsed)
          started = true

          return Promise.resolve(
            Response.json({
              ticketId: 't1',
              projectId: 'p1',
              column: 'explain',
              substate: 'running',
              reason: null,
              detail: null,
              revision: 1,
              budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
              workspacePath: parsed.workspaceMode === 'localBranch' ? 'C:\\src\\shop-api' : 'C:\\src\\shop-api.worktrees\\PROJ-42',
              workspaceMode: parsed.workspaceMode ?? 'worktree',
              branch: 'PROJ-42-Add-audit-trail',
              codeProvider: 'claudeCode',
              reviewProvider: 'codex',
              steps: [],
              acceptanceCriteria: null,
              plan: null,
              reviews: [],
              tests: [],
              allowedActions: ['cancel'],
            }),
          )
        }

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

        if (url.includes('/git/branches')) {
          return Promise.resolve(Response.json({ current: 'main', local: [{ name: 'main', isCurrent: true }], remote: [{ name: 'origin/main' }] }))
        }

        if (url === '/api/providers') {
          return Promise.resolve(
            Response.json([
              {
                kind: 'claudeCode',
                displayName: 'Claude Code',
                installed: true,
                executablePath: 'claude.exe',
                pathOverridden: false,
                version: '2.1.346',
                verifiedVersion: '2.1.346',
                versionVerified: true,
                auth: { state: 'loggedIn', method: 'subscription', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
                models: [{ id: 'sonnet', displayName: 'Sonnet', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'medium' }],
                profiles: [{ id: 'prof-code', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
                loginCommand: 'claude auth login',
                installHint: 'npm install -g @anthropic-ai/claude-code',
                sandboxStatus: null,
                detectedAt: 1,
              },
              {
                kind: 'codex',
                displayName: 'Codex',
                installed: true,
                executablePath: 'codex.exe',
                pathOverridden: false,
                version: '0.1.0',
                verifiedVersion: '0.1.0',
                versionVerified: true,
                auth: { state: 'loggedIn', method: 'subscription', plan: 'plus', account: 'dev@example.com', detail: null, checkedAt: 1 },
                models: [{ id: 'gpt-5', displayName: 'GPT-5', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'medium' }],
                profiles: [{ id: 'prof-review', provider: 'codex', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
                loginCommand: 'codex login',
                installHint: 'npm install -g @openai/codex',
                sandboxStatus: null,
                detectedAt: 1,
              },
            ]),
          )
        }

        if (url.endsWith('/workflow/start/preview')) {
          const parsed = JSON.parse(String(init?.body ?? '{}')) as { workspaceMode?: string }
          return Promise.resolve(
            Response.json({
              branch: 'PROJ-42-Add-audit-trail',
              path: parsed.workspaceMode === 'localBranch' ? 'C:\\src\\shop-api' : 'C:\\src\\shop-api.worktrees\\PROJ-42',
              mode: parsed.workspaceMode ?? 'worktree',
              baseBranch: 'origin/main',
              branchExists: false,
              pathExists: false,
              branchCheckedOutAt: null,
              canReuse: false,
              mainTreeDirty: false,
              commands: ['git worktree add ...'],
              problems: [],
            }),
          )
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json(
              started
                ? [
                    {
                      ticketId: 't1',
                      column: 'explain',
                      substate: 'running',
                      reason: null,
                      revision: 1,
                      branch: 'PROJ-42-Add-audit-trail',
                      codeProvider: 'claudeCode',
                      reviewProvider: 'codex',
                      lastTest: null,
                      lastCodeReview: null,
                      updatedAt: 2,
                    },
                  ]
                : [],
            ),
          )
        }

        if (url.endsWith('/tickets/t1/workflow')) {
          return Promise.resolve(
            Response.json({
              ticketId: 't1',
              projectId: 'p1',
              column: started ? 'explain' : 'backlog',
              substate: started ? 'running' : 'idle',
              reason: null,
              detail: null,
              revision: 1,
              budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
              workspacePath: started ? 'C:\\src\\shop-api' : null,
              workspaceMode: started ? 'localBranch' : null,
              branch: started ? 'PROJ-42-Add-audit-trail' : null,
              codeProvider: started ? 'claudeCode' : null,
              reviewProvider: started ? 'codex' : null,
              steps: [],
              acceptanceCriteria: null,
              plan: null,
              reviews: [],
              tests: [],
              allowedActions: started ? ['cancel'] : ['start'],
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
              column: started ? 'explain' : 'backlog',
              substate: started ? 'running' : null,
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

        if (url.includes('/projects/') && url.endsWith('/tickets')) {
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
                column: started ? 'explain' : 'backlog',
                substate: started ? 'running' : null,
                version: 1,
                acCount: 1,
                acFound: true,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(<AppShell connection="connected" initialView="board" system={system} projects={sampleProjects} currentProject={sampleProjects[0]} />)

    await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    fireEvent.click(screen.getByRole('button', { name: 'Move PROJ-42 to…' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Start…' }))

    // Opens the compact Worktree / Local branch quick-start modal instead of silently starting.
    const compactDialog = await screen.findByRole('dialog', { name: /Start PROJ-42/ })
    expect(startBodies).toHaveLength(0)

    const worktreeBtn = within(compactDialog).getByRole('button', { name: /Worktree/ })
    const localBranchBtn = within(compactDialog).getByRole('button', { name: /Local branch/ })
    expect(worktreeBtn).toHaveAttribute('aria-pressed', 'true')
    expect(localBranchBtn).toHaveAttribute('aria-pressed', 'false')

    // User picks Local branch and confirms Start Explain.
    fireEvent.click(localBranchBtn)
    expect(localBranchBtn).toHaveAttribute('aria-pressed', 'true')

    const startBtn = within(compactDialog).getByRole('button', { name: 'Start Explain' })
    await waitFor(() => expect(startBtn).not.toBeDisabled())
    fireEvent.click(within(compactDialog).getByRole('checkbox', { name: 'Open live interactive terminal' }))
    fireEvent.click(startBtn)

    await waitFor(() => expect(startBodies).toHaveLength(1))
    expect(screen.queryByRole('dialog', { name: /Start PROJ-42/ })).not.toBeInTheDocument()
    expect(startBodies[0]).toMatchObject({
      workspaceMode: 'localBranch',
      reuseExisting: false,
      codeProvider: 'claudeCode',
      codeProfileId: 'prof-code',
      reviewProvider: 'codex',
      reviewProfileId: 'prof-review',
    })
    expect((startBodies[0] as { openTerminal?: boolean }).openTerminal).not.toBe(true)
    expect(calls.some((c) => c.endsWith('/tickets/t1/terminals'))).toBe(false)
  })

  it('opens the ticket workspace overlay from a card double-click, preserves active terminal on Escape/Back to board, and reuses one dock', async () => {
    const project: Project = { ...sampleProjects[0]!, id: 'p-ws-open' }
    const calls: string[] = []
    const openTerm: TerminalDescriptor = {
      terminalId: 'term-ws-42',
      projectId: project.id,
      ticketId: 't1',
      ticketKey: 'PROJ-42',
      provider: 'claudeCode',
      profileId: null,
      model: 'sonnet',
      effort: 'medium',
      role: 'code',
      isReadOnly: false,
      permissionMode: 'acceptEdits',
      cliSessionId: 'cli-42',
      resumedFromSessionId: null,
      workspacePath: 'C:/wt/PROJ-42',
      codexHomePath: null,
      status: 'running',
      waitingCode: null,
      waitingDetail: null,
      holdsWorkspaceLease: true,
      exitCode: null,
      errorDetail: null,
      cols: 80,
      rows: 24,
      createdAt: 1000,
      startedAt: 1001,
      endedAt: null,
    }

    stubEmptyApiFetch({
      terminals: [openTerm],
      workflows: [
        {
          ticketId: 't1',
          column: 'implement',
          substate: 'running',
          reason: null,
          revision: 1,
          branch: 'PROJ-42-audit',
          codeProvider: 'claudeCode',
          lastTest: null,
          lastCodeReview: null,
          updatedAt: 1,
        },
      ],
    })
    const fallback = fetch
    vi.stubGlobal('fetch', vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if (url.includes('/git/changes')) {
        return Promise.resolve(Response.json(NO_CHANGES))
      }

      const method = (init?.method ?? 'GET').toUpperCase()
      calls.push(`${method} ${url}`)
      return fallback(input, init)
    }))

    render(<AppShell connection="connected" initialView="board" system={system} projects={[project]} currentProject={project} />)

    const cardBtn = await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    await waitFor(() => expect(screen.getByTestId('running-terminals-pill')).toBeInTheDocument())
    fireEvent.doubleClick(cardBtn)

    const overlay = await screen.findByRole('dialog')
    // The sidebar and the status bar stay usable; only the page behind is off.
    expect(overlay).not.toHaveAttribute('aria-modal')
    expect(cardBtn.closest('[inert]')).not.toBeNull()
    expect(within(overlay).getByRole('button', { name: 'Back to board' })).toBeInTheDocument()
    // The Changes tab fits a ticket in Implement; no Activity or Logs tabs.
    expect(within(overlay).queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(within(overlay).getByRole('region', { name: 'Workspace changes' })).toBeInTheDocument()
    expect(within(overlay).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(overlay).getByRole('tab', { name: 'Logs' })).toHaveAttribute('aria-selected', 'false')
    expect(screen.queryByRole('region', { name: 'Agent terminals' })).not.toBeInTheDocument()

    // Demoted Custom launch… inside ⋯ overflow menu opens TerminalLaunchDialog when explicitly requested.
    fireEvent.click(within(overlay).getByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Custom launch…' }))
    const launchModal = await screen.findByRole('dialog', { name: /Open terminal for PROJ-42/ })
    expect(within(launchModal).getByText('CLI permission mode')).toBeInTheDocument()
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: /Open terminal for PROJ-42/ })).not.toBeInTheDocument()
    expect(screen.getByRole('dialog')).toBe(overlay)

    // Closing overlay via Back to board returns to clean Board, restores focus to the card trigger, and preserves active terminal without stop/delete calls.
    fireEvent.click(within(overlay).getByRole('button', { name: 'Back to board' }))
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(cardBtn).toHaveFocus()
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(screen.getByTestId('running-terminals-pill')).toHaveTextContent('1 terminal running')
    expect(screen.getAllByRole('region', { name: 'Agent terminals' })).toHaveLength(1)
    expect(calls.some((c) => c.includes('/stop') || c.startsWith('DELETE '))).toBe(false)
  })

  it('never auto-launches terminals on card double-click, isolates other tickets terminals, keeps the theme switch, and launches a workspace shell on demand', async () => {
    const project: Project = { ...sampleProjects[0]!, id: 'p-ws-auto' }
    const startBodies: unknown[] = []
    const otherTicketTerminal: TerminalDescriptor = {
      terminalId: 'term-other-1051',
      projectId: project.id,
      ticketId: 't-other',
      ticketKey: 'SHOP-1051',
      provider: 'codex',
      kind: 'agent',
      profileId: null,
      model: 'gpt-5.3-codex',
      effort: 'high',
      role: 'review',
      isReadOnly: true,
      permissionMode: 'readOnly',
      cliSessionId: 'cli-other',
      resumedFromSessionId: null,
      workspacePath: 'C:/wt/SHOP-1051',
      codexHomePath: null,
      status: 'running',
      waitingCode: null,
      waitingDetail: null,
      holdsWorkspaceLease: false,
      exitCode: null,
      errorDetail: null,
      cols: 80,
      rows: 24,
      createdAt: 900,
      startedAt: 901,
      endedAt: null,
    }
    const workflowRow = {
      ticketId: 't1',
      column: 'done',
      substate: 'idle',
      reason: null as string | null,
      revision: 1,
      branch: 'PROJ-42-audit',
      codeProvider: 'claudeCode',
      codeModel: 'sonnet',
      codeEffort: 'high',
      lastTest: 'passed',
      lastCodeReview: 'passed',
      updatedAt: 1,
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

        const method = (init?.method ?? 'GET').toUpperCase()

        if (url.includes('/settings/concurrency')) {
          return Promise.resolve(Response.json({ maxConcurrentAgents: 3, maxPerSubscription: 3, updatedAt: 1 }))
        }

        if (url === '/api/providers') {
          return Promise.resolve(
            Response.json([
              {
                kind: 'claudeCode',
                displayName: 'Claude Code',
                installed: true,
                executablePath: 'claude.exe',
                pathOverridden: false,
                version: '2.1.346',
                verifiedVersion: '2.1.346',
                versionVerified: true,
                auth: { state: 'loggedIn', method: 'subscription', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
                models: [{ id: 'sonnet', displayName: 'Sonnet', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'medium' }],
                profiles: [{ id: 'pr1', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
                loginCommand: 'claude auth login',
                installHint: 'npm install -g @anthropic-ai/claude-code',
                sandboxStatus: null,
                detectedAt: 1,
              },
            ]),
          )
        }

        if (method === 'POST' && url.endsWith('/tickets/t1/terminals')) {
          const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
          startBodies.push(body)
          return Promise.resolve(
            Response.json({
              terminalId: 'term-shell-1',
              projectId: project.id,
              ticketId: 't1',
              ticketKey: 'PROJ-42',
              provider: 'claudeCode',
              kind: 'shell',
              profileId: null,
              model: null,
              effort: null,
              role: 'shell',
              isReadOnly: false,
              permissionMode: 'default',
              cliSessionId: null,
              resumedFromSessionId: null,
              workspacePath: 'C:/wt/PROJ-42',
              codexHomePath: null,
              status: 'running',
              waitingCode: null,
              waitingDetail: null,
              holdsWorkspaceLease: false,
              exitCode: null,
              errorDetail: null,
              cols: 80,
              rows: 24,
              createdAt: 1000,
              startedAt: 1001,
              endedAt: null,
            }),
          )
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(Response.json([workflowRow]))
        }

        if (url.includes('/terminals')) {
          return Promise.resolve(Response.json([otherTicketTerminal]))
        }

        if (url.includes('/projects/') && url.endsWith('/tickets')) {
          return Promise.resolve(
            Response.json([
              {
                id: 't1',
                issueKey: 'PROJ-42',
                title: 'Add audit trail',
                type: 'Story',
                priority: 'Medium',
                labels: [],
                jiraStatus: 'Done',
                column: 'done',
                substate: 'idle',
                version: 1,
                acCount: 1,
                acFound: true,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        if (url.endsWith('/tickets/t1')) {
          return Promise.resolve(
            Response.json({
              id: 't1',
              projectId: project.id,
              issueKey: 'PROJ-42',
              title: 'Add audit trail',
              type: 'Story',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'Done',
              jiraUrl: null,
              column: 'done',
              substate: 'idle',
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

    render(<AppShell connection="connected" initialView="board" system={system} projects={[project]} currentProject={project} />)

    const cardBtn = await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Move PROJ-42 to…' })).toBeInTheDocument())
    fireEvent.doubleClick(cardBtn)

    const overlay = await screen.findByRole('dialog')
    // Card click NEVER auto-launches terminals and ALWAYS defaults Right-Main to Changes (even with 0 changes).
    expect(startBodies).toHaveLength(0)
    await waitFor(() => {
      expect(within(overlay).getByRole('region', { name: 'Workspace changes' })).toHaveTextContent('No changes yet')
    })

    // Zero other-ticket terminal leakage (SHOP-1051 MUST NOT appear inside PROJ-42 workspace!).
    expect(within(overlay).queryByText(/SHOP-1051/)).not.toBeInTheDocument()
    expect(within(overlay).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(overlay).getByRole('tab', { name: 'Logs' })).toHaveAttribute('aria-selected', 'false')

    // The theme switch of the status bar works over an open workspace: dark -> system -> light -> dark.
    expect(document.documentElement).toHaveClass('dark')
    fireEvent.click(screen.getByRole('button', { name: 'Use system theme' }))
    fireEvent.click(screen.getByRole('button', { name: 'Switch to light theme' }))
    expect(document.documentElement).not.toHaveClass('dark')
    fireEvent.click(screen.getByRole('button', { name: 'Switch to dark theme' }))
    expect(document.documentElement).toHaveClass('dark')

    // The Terminal tab launches a per-ticket workspace shell (kind: 'shell').
    fireEvent.click(within(overlay).getByRole('tab', { name: 'Terminal' }))
    fireEvent.click(within(overlay).getByRole('button', { name: 'New workspace shell' }))
    await waitFor(() => expect(startBodies).toEqual([{ kind: 'shell' }]))
    expect(await within(overlay).findByRole('tab', { name: 'PROJ-42 · Shell' })).toBeInTheDocument()
    expect(within(overlay).queryByText(/SHOP-1051/)).not.toBeInTheDocument()
  })

  it('opens workspace cleanly on configured cards in awaitingUser without auto-launching terminals or false workflow paused banners', async () => {
    const planProject: Project = { ...sampleProjects[0]!, id: 'p-ws-plan' }
    const startBodies: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'POST' && url.endsWith('/tickets/t1/terminals')) {
          startBodies.push(JSON.parse(String(init?.body ?? '{}')))
          return Promise.resolve(Response.json({}))
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                ticketId: 't1',
                column: 'plan',
                substate: 'awaitingUser',
                reason: 'reviewQuestion',
                revision: 1,
                branch: 'PROJ-42-audit',
                codeProvider: 'claudeCode',
                codeModel: 'sonnet',
                codeEffort: 'high',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1,
              },
            ]),
          )
        }

        if (url.includes('/terminals')) {
          return Promise.resolve(Response.json([]))
        }

        if (url.includes('/projects/') && url.endsWith('/tickets')) {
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
                column: 'plan',
                substate: 'awaitingUser',
                version: 1,
                acCount: 1,
                acFound: true,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        if (url.endsWith('/tickets/t1')) {
          return Promise.resolve(
            Response.json({
              id: 't1',
              projectId: planProject.id,
              issueKey: 'PROJ-42',
              title: 'Add audit trail',
              type: 'Story',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'To Do',
              jiraUrl: null,
              column: 'plan',
              substate: 'awaitingUser',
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

    render(<AppShell connection="connected" initialView="board" system={system} projects={[planProject]} currentProject={planProject} />)
    const planCard = await screen.findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    await waitFor(() => expect(screen.getByRole('button', { name: 'Move PROJ-42 to…' })).toBeInTheDocument())
    fireEvent.doubleClick(planCard)

    const overlay = await screen.findByRole('dialog')
    expect(within(overlay).getByRole('tab', { name: 'Plan' })).toHaveAttribute('aria-selected', 'true')
    expect(startBodies).toHaveLength(0)
    expect(screen.queryByRole('dialog', { name: /Open terminal for PROJ-42/ })).not.toBeInTheDocument()
    expect(screen.queryByText(/Workflow paused/i)).not.toBeInTheDocument()
    expect(screen.queryByText(/Ticket needs workflow attention/i)).not.toBeInTheDocument()
  })

  it('refreshes workflow cards and tickets immediately after a non-backlog move and opens the moved card workspace while running', async () => {
    const project: Project = { ...sampleProjects[0]!, id: 'p-ws-move' }
    let movedToPlan = false

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'POST' && url.endsWith('/tickets/t1/workflow/drag')) {
          movedToPlan = true
          return Promise.resolve(
            Response.json({
              ticketId: 't1',
              projectId: project.id,
              column: 'plan',
              substate: 'running',
              reason: null,
              detail: null,
              revision: 1,
              budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
              workspacePath: 'C:/wt/PROJ-42',
              workspaceMode: 'worktree',
              branch: 'PROJ-42-audit',
              codeProvider: 'claudeCode',
              reviewProvider: null,
              steps: [],
              acceptanceCriteria: null,
              plan: null,
              reviews: [],
              tests: [],
              allowedActions: ['cancel'],
            }),
          )
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                ticketId: 't1',
                column: movedToPlan ? 'plan' : 'implement',
                substate: movedToPlan ? 'running' : 'idle',
                reason: null,
                revision: 1,
                branch: 'PROJ-42-audit',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: movedToPlan ? 2 : 1,
              },
            ]),
          )
        }

        if (url.includes('/projects/') && url.endsWith('/tickets')) {
          return Promise.resolve(
            Response.json([
              {
                id: 't1',
                issueKey: 'PROJ-42',
                title: 'Add audit trail',
                type: 'Story',
                priority: 'Medium',
                labels: [],
                jiraStatus: 'In Progress',
                column: movedToPlan ? 'plan' : 'implement',
                substate: movedToPlan ? 'running' : 'idle',
                version: 1,
                acCount: 1,
                acFound: true,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        if (url.endsWith('/tickets/t1')) {
          return Promise.resolve(
            Response.json({
              id: 't1',
              projectId: project.id,
              issueKey: 'PROJ-42',
              title: 'Add audit trail',
              type: 'Story',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'In Progress',
              jiraUrl: null,
              column: movedToPlan ? 'plan' : 'implement',
              substate: movedToPlan ? 'running' : 'idle',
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

    // Render without SignalR (realtime=null) to prove moveTicket refreshes the board directly on HTTP 200.
    render(<AppShell connection="connected" initialView="board" system={system} projects={[project]} currentProject={project} />)

    const implementColumn = screen.getByRole('region', { name: 'Implement' })
    await within(implementColumn).findByRole('button', { name: /^PROJ-42 Add audit trail/ })

    fireEvent.click(screen.getByRole('button', { name: 'Move PROJ-42 to…' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Plan' }))

    const planColumn = screen.getByRole('region', { name: 'Plan' })
    const movedCard = await within(planColumn).findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    expect(within(implementColumn).queryByRole('button', { name: /^PROJ-42 Add audit trail/ })).not.toBeInTheDocument()

    // Double-clicking the moved card while its step is running opens TicketWorkspaceOverlay immediately.
    fireEvent.doubleClick(movedCard)
    const overlay = await screen.findByRole('dialog')
    expect(within(overlay).getByRole('button', { name: 'Back to board' })).toBeInTheDocument()
  })

  it('asks once before a move that skips steps, and Cancel leaves the ticket where it is', async () => {
    const project: Project = { ...sampleProjects[0]!, id: 'p-ws-skip' }
    const moves: unknown[] = []
    const card = { column: 'plan', substate: 'awaitingUser', updatedAt: 1 }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (init?.method === 'POST' && url.endsWith('/tickets/t1/workflow/drag')) {
          const body = JSON.parse(String(init.body)) as { skip?: boolean }
          moves.push(body)

          if (!body.skip) {
            return Promise.resolve(Response.json({ code: 'forward_drag', error: 'This skips Implement. Confirm to continue.' }, { status: 409 }))
          }

          card.column = 'testing'
          card.updatedAt = 2
          return Promise.resolve(Response.json({}))
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([{ ticketId: 't1', ...card, reason: null, revision: 1, branch: 'b', codeProvider: 'claudeCode', lastTest: null, lastCodeReview: null }]),
          )
        }

        if (url.includes('/projects/') && url.endsWith('/tickets')) {
          return Promise.resolve(
            Response.json([
              {
                id: 't1',
                issueKey: 'PROJ-42',
                title: 'Add audit trail',
                type: 'Story',
                priority: 'Medium',
                labels: [],
                jiraStatus: 'In Progress',
                column: card.column,
                substate: card.substate,
                version: 1,
                acCount: 1,
                acFound: true,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(<AppShell connection="connected" initialView="board" system={system} projects={[project]} currentProject={project} />)
    await within(screen.getByRole('region', { name: 'Plan' })).findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    const skipToTesting = () => {
      fireEvent.click(screen.getByRole('button', { name: 'Move PROJ-42 to…' }))
      fireEvent.click(screen.getByRole('menuitem', { name: 'Skip to Testing' }))
    }

    skipToTesting()
    const dialog = await screen.findByRole('alertdialog', { name: 'Move PROJ-42 to Testing?' })
    expect(dialog).toHaveTextContent('This skips Plan, Implement.')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(moves).toHaveLength(1)

    skipToTesting()
    fireEvent.click(await screen.findByRole('button', { name: 'Skip and move' }))
    await within(screen.getByRole('region', { name: 'Testing' })).findByRole('button', { name: /^PROJ-42 Add audit trail/ })
    expect(moves.at(-1)).toMatchObject({ skip: true })
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
  })
})
