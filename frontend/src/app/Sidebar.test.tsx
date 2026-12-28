import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import viCatalog from '../../locales/vi.json'
import type { AgentSummary } from '../features/agents/agentApi'
import { getAgentSummariesStore } from '../features/board/useAgentSummaries'
import type { TicketCard } from '../features/jira/jiraApi'
import { getTicketsStore } from '../features/tickets/useTickets'
import { ticketStatusMeta } from '../features/workflow/WorkflowBadge'
import { changeLanguage, resetLanguageForTests } from '../lib/i18n'
import type { Project } from '../lib/types'
import { Sidebar } from './Sidebar'

vi.mock('../features/workflow/WorkflowBadge', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../features/workflow/WorkflowBadge')>()
  return { ...actual, ticketStatusMeta: vi.fn(actual.ticketStatusMeta) }
})

const PROJECTS: Project[] = [
  { id: 'side', name: 'shop-api', repoPath: 'C:\\src\\shop-api', currentBranch: 'main', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 2 },
  { id: 'other', name: 'web-client', repoPath: 'C:\\src\\web-client', currentBranch: 'dev', inSyncedFolder: false, createdAt: 1, lastOpenedAt: 1 },
]

const ticket = (id: string, title: string, over: Partial<TicketCard> = {}): TicketCard => ({
  id,
  issueKey: `SHOP-${id}`,
  title,
  type: 'Task',
  priority: null,
  labels: [],
  jiraStatus: 'To Do',
  column: 'backlog',
  substate: null,
  version: 1,
  acCount: 0,
  acFound: true,
  lastActivityAt: 1,
  ...over,
})

function setup() {
  getTicketsStore('side').setState((prev) => ({
    ...prev,
    tickets: [
      ticket('1', 'Waits in the backlog'),
      ticket('2', 'Older work', { column: 'implement', substate: 'running', lastActivityAt: 10 }),
      ticket('3', 'Newer work', { column: 'testing', substate: 'running', lastActivityAt: 20 }),
      ticket('4', 'Asks a question', { column: 'plan', substate: 'running' }),
      ticket('5', 'Shipped', { column: 'done' }),
    ],
  }))
  const summary = { ticketId: '4', projectId: 'side', needsUser: true, codeProvider: 'codex', reviewProvider: 'claudeCode', updatedAt: 1 } as AgentSummary
  getAgentSummariesStore('side').setState({ summaries: new Map([['4', summary]]) })

  const props = {
    onSelectProject: vi.fn(),
    onAddProject: vi.fn(),
    onManageProjects: vi.fn(),
    onSelectTicket: vi.fn(),
    onClose: vi.fn(),
    onSelectView: vi.fn(),
  }
  render(<Sidebar view="chat" projects={PROJECTS} currentProject={PROJECTS[0]!} activeTicketId="3" {...props} />)
  return props
}

function openTicketsInSidebar() {
  const select = screen.getByLabelText('Project', { selector: 'select' })
  fireEvent.change(select, { target: { value: '__toggleTickets' } })
  return select
}

const group = (name: string) => screen.getByRole('region', { name })

beforeEach(() => {
  localStorage.clear()
  resetLanguageForTests()
})

afterEach(() => {
  getTicketsStore('side').setState((prev) => ({ ...prev, tickets: [] }))
  getAgentSummariesStore('side').setState({ summaries: new Map() })
  resetLanguageForTests()
})

describe('Sidebar', () => {
  it('shows only the 6 primary destinations and hides the ticket list and empty state by default', () => {
    setup()
    const primaryNav = screen.getByRole('navigation', { name: 'Main' })
    const pinnedNav = screen.getByRole('navigation', { name: 'Pinned navigation' })

    expect(within(primaryNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Chat',
      'Jira',
      'Board (1 needing attention)',
      'Agents',
    ])
    expect(within(pinnedNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Usage',
      'Settings',
    ])
    expect(screen.queryByRole('navigation', { name: 'Tickets' })).not.toBeInTheDocument()
    expect(screen.queryByText('No tickets yet.')).not.toBeInTheDocument()
    expect(screen.queryByRole('region')).not.toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Show tickets' })).toHaveValue('__toggleTickets')
  })

  it('toggles the ticket list explicitly from the project menu without losing the selected project', () => {
    const props = setup()
    const select = openTicketsInSidebar()

    expect(select).toHaveValue('side')
    expect(props.onSelectProject).not.toHaveBeenCalled()
    expect(screen.getByRole('navigation', { name: 'Tickets' })).toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Hide tickets' })).toHaveValue('__toggleTickets')

    fireEvent.change(select, { target: { value: '__toggleTickets' } })
    expect(select).toHaveValue('side')
    expect(screen.queryByRole('navigation', { name: 'Tickets' })).not.toBeInTheDocument()
    expect(screen.getByRole('option', { name: 'Show tickets' })).toHaveValue('__toggleTickets')
  })

  it('groups the tickets by what they need, newest first, and marks the open one', () => {
    const { onSelectTicket } = setup()
    openTicketsInSidebar()
    expect(screen.getAllByRole('region').map((region) => region.getAttribute('aria-label'))).toEqual(['Needs you', 'In progress', 'Backlog', 'Done'])

    const rows = within(group('In progress')).getAllByRole('listitem')
    expect(rows[0]).toHaveTextContent('Newer work')
    expect(rows[1]).toHaveTextContent('Older work')
    expect(within(rows[0]!).getByRole('button')).toHaveAttribute('aria-current', 'true')

    const waiting = within(group('Needs you')).getByRole('button', { name: /Asks a question/ })
    expect(waiting.querySelectorAll('svg')).toHaveLength(3)
    fireEvent.click(waiting)
    expect(onSelectTicket).toHaveBeenCalledWith('4')
  })

  it('draws only the ticket that an agent reports about', () => {
    setup()
    openTicketsInSidebar()
    vi.mocked(ticketStatusMeta).mockClear()
    const running = { ticketId: '2', projectId: 'side', needsUser: false, codeProvider: 'claudeCode', updatedAt: 2 } as AgentSummary
    act(() => getAgentSummariesStore('side').setState((prev) => ({ summaries: new Map(prev.summaries).set('2', running) })))
    expect(ticketStatusMeta).toHaveBeenCalledTimes(1)
  })

  it('keeps Done closed until asked', () => {
    setup()
    openTicketsInSidebar()
    expect(within(group('Done')).queryByRole('listitem')).toBeNull()
    fireEvent.click(within(group('Done')).getByRole('button', { name: /^Done/ }))
    expect(within(group('Done')).getByRole('listitem')).toHaveTextContent('Shipped')
  })

  it('hides the empty state message in normal view and shows it when tickets are toggled on', () => {
    getTicketsStore('empty').setState((prev) => ({ ...prev, tickets: [] }))
    const emptyProject: Project = {
      id: 'empty',
      name: 'empty-repo',
      repoPath: 'C:\\src\\empty-repo',
      currentBranch: 'main',
      inSyncedFolder: false,
      createdAt: 1,
      lastOpenedAt: 2,
    }
    render(
      <Sidebar
        view="chat"
        projects={[emptyProject]}
        currentProject={emptyProject}
        activeTicketId={null}
        onManageProjects={vi.fn()}
        onSelectTicket={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    expect(screen.queryByText('No tickets yet.')).not.toBeInTheDocument()
    openTicketsInSidebar()
    expect(screen.getByText('No tickets yet.')).toBeInTheDocument()
  })

  it('switches, adds and manages projects, navigates primary destinations without Find/New Session, and closes', () => {
    const props = setup()
    const primaryNav = screen.getByRole('navigation', { name: 'Main' })
    const pinnedNav = screen.getByRole('navigation', { name: 'Pinned navigation' })

    expect(within(primaryNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Chat',
      'Jira',
      'Board (1 needing attention)',
      'Agents',
    ])
    expect(within(pinnedNav).getAllByRole('button').map((b) => b.getAttribute('aria-label'))).toEqual([
      'Usage',
      'Settings',
    ])
    expect(screen.queryByRole('button', { name: /^Find/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /New session/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Open command palette/ })).not.toBeInTheDocument()

    const select = screen.getByLabelText('Project', { selector: 'select' })
    fireEvent.change(select, { target: { value: 'other' } })
    expect(props.onSelectProject).toHaveBeenCalledWith('other')
    fireEvent.change(select, { target: { value: '__add' } })
    expect(props.onAddProject).toHaveBeenCalledOnce()
    fireEvent.change(select, { target: { value: '__manage' } })
    expect(props.onManageProjects).toHaveBeenCalledOnce()

    fireEvent.click(within(primaryNav).getByRole('button', { name: 'Jira' }))
    expect(props.onSelectView).toHaveBeenCalledWith('jira')
    fireEvent.click(within(pinnedNav).getByRole('button', { name: 'Settings' }))
    expect(props.onSelectView).toHaveBeenCalledWith('settings')
    fireEvent.click(screen.getByRole('button', { name: 'Close sidebar' }))
    expect(props.onClose).toHaveBeenCalledOnce()
  })

  it('switches navigation, group headings, and aria-labels to Vietnamese live', async () => {
    setup()
    openTicketsInSidebar()
    await act(async () => {
      await changeLanguage('vi')
    })

    expect(screen.getByRole('complementary', { name: viCatalog['nav.workspacesAria'] })).toBeInTheDocument()
    const primaryNav = screen.getByRole('navigation', { name: viCatalog['nav.mainAria'] })
    expect(within(primaryNav).getByRole('button', { name: viCatalog['nav.chat'] })).toBeInTheDocument()
    expect(
      within(primaryNav).getByRole('button', {
        name: viCatalog['nav.attentionLabel'].replace('{label}', viCatalog['nav.board']).replace('{count}', '1'),
      }),
    ).toBeInTheDocument()

    const pinnedNav = screen.getByRole('navigation', { name: viCatalog['nav.pinnedAria'] })
    expect(within(pinnedNav).getByRole('button', { name: viCatalog['nav.settings'] })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: viCatalog['nav.closeSidebar'] })).toBeInTheDocument()
    expect(screen.getAllByRole('region').map((region) => region.getAttribute('aria-label'))).toEqual([
      viCatalog['sidebar.group.needsYou'],
      viCatalog['sidebar.group.active'],
      viCatalog['sidebar.group.backlog'],
      viCatalog['sidebar.group.done'],
    ])
  })
})
