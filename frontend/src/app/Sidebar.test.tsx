import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AgentSummary } from '../features/agents/agentApi'
import { getAgentSummariesStore } from '../features/board/useAgentSummaries'
import type { TicketCard } from '../features/jira/jiraApi'
import { getTicketsStore } from '../features/tickets/useTickets'
import { ticketStatusMeta } from '../features/workflow/WorkflowBadge'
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
    onOpenPalette: vi.fn(),
    onSelectTicket: vi.fn(),
    onClose: vi.fn(),
  }
  render(<Sidebar projects={PROJECTS} currentProject={PROJECTS[0]!} activeTicketId="3" {...props} />)
  return props
}

const group = (name: string) => screen.getByRole('region', { name })

afterEach(() => {
  getTicketsStore('side').setState((prev) => ({ ...prev, tickets: [] }))
  getAgentSummariesStore('side').setState({ summaries: new Map() })
})

describe('Sidebar', () => {
  it('groups the tickets by what they need, newest first, and marks the open one', () => {
    const { onSelectTicket } = setup()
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
    vi.mocked(ticketStatusMeta).mockClear()
    const running = { ticketId: '2', projectId: 'side', needsUser: false, codeProvider: 'claudeCode', updatedAt: 2 } as AgentSummary
    act(() => getAgentSummariesStore('side').setState((prev) => ({ summaries: new Map(prev.summaries).set('2', running) })))
    expect(ticketStatusMeta).toHaveBeenCalledTimes(1)
  })

  it('keeps Done closed until asked', () => {
    setup()
    expect(within(group('Done')).queryByRole('listitem')).toBeNull()
    fireEvent.click(within(group('Done')).getByRole('button', { name: /^Done/ }))
    expect(within(group('Done')).getByRole('listitem')).toHaveTextContent('Shipped')
  })

  it('switches, adds and manages projects, opens the search, and closes', () => {
    const props = setup()
    const select = screen.getByLabelText('Project', { selector: 'select' })
    fireEvent.change(select, { target: { value: 'other' } })
    expect(props.onSelectProject).toHaveBeenCalledWith('other')
    fireEvent.change(select, { target: { value: '__add' } })
    expect(props.onAddProject).toHaveBeenCalledOnce()
    fireEvent.change(select, { target: { value: '__manage' } })
    expect(props.onManageProjects).toHaveBeenCalledOnce()

    fireEvent.click(screen.getByRole('button', { name: /Open command palette/ }))
    expect(props.onOpenPalette).toHaveBeenCalledOnce()
    fireEvent.click(screen.getByRole('button', { name: 'Close sidebar' }))
    expect(props.onClose).toHaveBeenCalledOnce()
  })
})
