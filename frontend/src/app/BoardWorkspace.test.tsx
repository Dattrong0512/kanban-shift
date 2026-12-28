import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { HubConnectionState } from '@microsoft/signalr'
import type { AgentSummary } from '../features/agents/agentApi'
import { useSyncAgentSummaries } from '../features/board/useAgentSummaries'
import { useSyncWorkflowCards } from '../features/board/useWorkflowCards'
import type { TicketCard } from '../features/jira/jiraApi'
import { useSyncTickets } from '../features/tickets/useTickets'
import { COLUMNS, type WorkflowCard } from '../features/workflow/workflowApi'
import { mainModeOf, getTicketLayout, getWorkspaceLayoutState } from '../features/workspace/workspaceLayoutStore'
import { changeLanguage, resetLanguageForTests } from '../lib/i18n'
import { Realtime, type EventEnvelope } from '../lib/realtime'
import viCatalog from '../../locales/vi.json'
import { BoardWorkspace } from './BoardWorkspace'

const TICKET = {
  id: 't1',
  issueKey: 'PROJ-1',
  title: 'Sign in with email',
  type: 'Bug',
  priority: 'High',
  labels: [],
  jiraStatus: 'To Do',
  column: 'backlog',
  substate: null,
  version: 1,
  acCount: 2,
  acFound: true,
  lastActivityAt: 1,
}

function BoardHost() {
  useSyncTickets('p-load', null)
  return (
    <BoardWorkspace
      projectId="p-load"
      currentProject={null}
      mainTab="board"
      onMainTabChange={vi.fn()}
      selectedTicketId={null}
      boardError={null}
      onDismissBoardError={vi.fn()}
      panelOpen={false}
      onTogglePanel={vi.fn()}
      jiraConnected
      jiraDisconnected={false}
      onSelectTicket={vi.fn()}
      onOpenTerminal={vi.fn()}
      onMoveTicket={vi.fn()}
      onLoadFromJira={vi.fn()}
      onConnectJira={vi.fn()}
    />
  )
}

afterEach(() => {
  vi.unstubAllGlobals()
  resetLanguageForTests()
})

it('says when tickets could not be loaded and loads them again on request', async () => {
  let failing = true
  const ticketRequests = vi.fn()
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      if (String(input).endsWith('/projects/p-load/tickets')) {
        ticketRequests()
        return Promise.resolve(failing ? Response.json({ error: 'The database is busy.' }, { status: 500 }) : Response.json([TICKET]))
      }

      return Promise.resolve(Response.json([]))
    }),
  )

  render(<BoardHost />)
  expect(await screen.findByRole('alert')).toHaveTextContent('The database is busy.')

  failing = false
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  expect(ticketRequests).toHaveBeenCalledTimes(2)
  expect(screen.getByText('Sign in with email')).toBeInTheDocument()
})

function makeTicket(index: number, over: Partial<TicketCard> = {}): TicketCard {
  const column = COLUMNS[index % COLUMNS.length]!.id
  return {
    id: `t-${index}`,
    issueKey: `KS-${index}`,
    title: `Ticket item ${index}`,
    type: 'Task',
    priority: index === 1 ? 'High' : 'Medium',
    labels: [],
    jiraStatus: 'In Progress',
    column,
    substate: 'idle',
    version: 1,
    acCount: 2,
    acFound: true,
    lastActivityAt: 1000 + index,
    ...over,
  }
}

function makeWorkflow(ticketId: string, over: Partial<WorkflowCard> = {}): WorkflowCard {
  return {
    ticketId,
    column: 'plan',
    substate: 'idle',
    reason: null,
    revision: 1,
    branch: `${ticketId}-branch`,
    codeProvider: 'claudeCode',
    lastTest: null,
    lastCodeReview: null,
    updatedAt: 1000,
    ...over,
  }
}

function makeAgent(ticketId: string, projectId: string, over: Partial<AgentSummary> = {}): AgentSummary {
  return {
    ticketId,
    projectId,
    status: 'running',
    provider: 'claudeCode',
    model: 'claude-sonnet-5-6',
    effort: 'medium',
    lastLine: 'Working…',
    contextPercent: 40,
    needsUser: false,
    needsUserReason: null,
    updatedAt: 1000,
    ...over,
  }
}

function createFakeRealtime() {
  let eventsHandler: ((batch: EventEnvelope[]) => void) | null = null
  let reconnectedHandler: (() => void) | null = null
  const fakeConnection = {
    state: HubConnectionState.Connected,
    on: vi.fn((event: string, cb: (batch: EventEnvelope[]) => void) => {
      if (event === 'events') {
        eventsHandler = cb
      }
    }),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn((cb: () => void) => {
      reconnectedHandler = cb
    }),
    onclose: vi.fn(),
    start: vi.fn(async () => undefined),
    stop: vi.fn(async () => undefined),
    invoke: vi.fn(async () => undefined),
  }
  const rt = new Realtime('http://127.0.0.1/hubs/app', fakeConnection as never)
  return {
    rt,
    emit(batch: EventEnvelope[]) {
      eventsHandler?.(batch)
    },
    reconnect() {
      reconnectedHandler?.()
    },
  }
}

function RedesignHost({
  projectId,
  rt,
  jiraConnected = true,
  jiraDisconnected = false,
  onSelectTicket = vi.fn(),
  onLoadFromJira = vi.fn(),
  onConnectJira = vi.fn(),
}: {
  projectId: string
  rt: Realtime | null
  jiraConnected?: boolean
  jiraDisconnected?: boolean
  onSelectTicket?: (ticketId: string, open?: boolean) => void
  onLoadFromJira?: () => void
  onConnectJira?: () => void
}) {
  useSyncTickets(projectId, rt)
  useSyncWorkflowCards(projectId, rt)
  useSyncAgentSummaries(projectId, rt)

  return (
    <BoardWorkspace
      projectId={projectId}
      currentProject={null}
      mainTab="board"
      onMainTabChange={vi.fn()}
      selectedTicketId={null}
      boardError={null}
      onDismissBoardError={vi.fn()}
      panelOpen={false}
      onTogglePanel={vi.fn()}
      jiraConnected={jiraConnected}
      jiraDisconnected={jiraDisconnected}
      onSelectTicket={onSelectTicket}
      onOpenTerminal={vi.fn()}
      onMoveTicket={vi.fn()}
      onLoadFromJira={onLoadFromJira}
      onConnectJira={onConnectJira}
    />
  )
}

function stubProjectFetch(
  projectId: string,
  state: {
    tickets: TicketCard[]
    workflows: WorkflowCard[]
    agents?: AgentSummary[]
  },
) {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      const url = String(input)
      if (url.endsWith(`/projects/${projectId}/tickets`)) {
        return Promise.resolve(Response.json(state.tickets))
      }

      if (url.endsWith(`/projects/${projectId}/workflows`)) {
        return Promise.resolve(Response.json(state.workflows))
      }

      if (url.endsWith(`/projects/${projectId}/agents`)) {
        return Promise.resolve(Response.json(state.agents ?? []))
      }

      return Promise.resolve(Response.json([]))
    }),
  )
}

describe('BoardWorkspace redesign (BOARD-01, BOARD-02, BOARD-03)', () => {
  it.each([0, 1, 5, 6, 12])('BOARD-01: renders all 7 lanes with exact counts and simple filter tabs for %i tickets', async (count) => {
    const projectId = `p-count-${count}`
    const tickets = Array.from({ length: count }, (_, idx) => makeTicket(idx + 1))
    const workflows = tickets.map((t, idx) =>
      makeWorkflow(t.id, {
        column: t.column as WorkflowCard['column'],
        substate: idx === 0 && count > 0 ? 'awaitingUser' : 'idle',
        reason: idx === 0 && count > 0 ? 'approveImplementation' : null,
      }),
    )
    stubProjectFetch(projectId, { tickets, workflows })

    render(<RedesignHost projectId={projectId} rt={null} />)

    if (count > 0) {
      await screen.findAllByText('Ticket item 1')
    } else {
      await screen.findByRole('button', { name: 'Load tickets from a Jira board' })
    }

    // Always 7 columns with exact counts.
    for (const col of COLUMNS) {
      const region = screen.getByRole('region', { name: col.label })
      const expected = tickets.filter((t) => t.column === col.id).length
      expect(within(region).getByLabelText(`${expected} ${expected === 1 ? 'ticket' : 'tickets'}`)).toHaveTextContent(String(expected))
    }

    // Simple filter tabs with counts (no KPI tiles).
    const filterTabs = screen.getByRole('tablist', { name: 'Ticket filters' })
    expect(within(filterTabs).getByRole('tab', { name: /All/ })).toHaveTextContent(String(count))
    const expectedNeeds = count > 0 ? 1 : 0
    expect(within(filterTabs).getByRole('tab', { name: /Needs you/ })).toHaveTextContent(String(expectedNeeds))
    expect(within(filterTabs).getByRole('tab', { name: /Running/ })).toHaveTextContent('0')
    const expectedDone = tickets.filter((t) => t.column === 'done').length
    expect(within(filterTabs).getByRole('tab', { name: /Done/ })).toHaveTextContent(String(expectedDone))

    // Header has Board heading and Import from Jira action.
    expect(screen.getByRole('heading', { name: 'Board' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Import from Jira' })).toBeInTheDocument()

    // Needs you section below appears ONLY for 1..5 visible tickets with >= 1 pending action.
    const needsSection = screen.queryByRole('region', { name: 'Needs you' })
    if (count >= 1 && count <= 5) {
      expect(needsSection).toBeInTheDocument()
      expect(within(needsSection!).getByText('KS-1')).toBeInTheDocument()
    } else {
      expect(needsSection).not.toBeInTheDocument()
    }
  })

  it('BOARD-01: hides the Needs you list and updates tab count when the last pending request is approved', async () => {
    const projectId = 'p-approve'
    const fake = createFakeRealtime()
    const state = {
      tickets: [
        makeTicket(1, { column: 'plan', substate: 'awaitingUser' }),
        makeTicket(2, { column: 'implement', substate: 'running' }),
      ],
      workflows: [
        makeWorkflow('t-1', { column: 'plan', substate: 'awaitingUser', reason: 'approveImplementation' }),
        makeWorkflow('t-2', { column: 'implement', substate: 'running', reason: null }),
      ],
    }
    stubProjectFetch(projectId, state)

    render(<RedesignHost projectId={projectId} rt={fake.rt} />)
    await screen.findAllByText('Ticket item 1')

    const filterTabs = screen.getByRole('tablist', { name: 'Ticket filters' })
    expect(within(filterTabs).getByRole('tab', { name: /Needs you/ })).toHaveTextContent('1')
    expect(screen.getByRole('region', { name: 'Needs you' })).toBeInTheDocument()

    // Simulate approval completing on the server and arriving over SignalR.
    state.workflows = [
      makeWorkflow('t-1', { column: 'implement', substate: 'running', reason: null }),
      makeWorkflow('t-2', { column: 'implement', substate: 'running', reason: null }),
    ]
    act(() => {
      fake.emit([{ id: 'e1', type: 'WorkflowChanged', at: Date.now(), projectId, payload: null }])
    })

    await waitFor(() => expect(within(filterTabs).getByRole('tab', { name: /Needs you/ })).toHaveTextContent('0'))
    expect(within(filterTabs).getByRole('tab', { name: /Running/ })).toHaveTextContent('2')
    expect(screen.queryByRole('region', { name: 'Needs you' })).not.toBeInTheDocument()
  })

  it('BOARD-02: shows Clear filter when a repo has tickets but the active filter matches none', async () => {
    const projectId = 'p-filtered-empty'
    stubProjectFetch(projectId, {
      tickets: [makeTicket(1, { column: 'backlog', substate: 'idle' })],
      workflows: [],
    })

    render(<RedesignHost projectId={projectId} rt={null} />)
    await screen.findByText('Ticket item 1')

    const filterTabs = screen.getByRole('tablist', { name: 'Ticket filters' })
    fireEvent.click(within(filterTabs).getByRole('tab', { name: /Running/ }))

    expect(screen.queryByText('Ticket item 1')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Load tickets from a Jira board' })).not.toBeInTheDocument()
    const clearBtn = screen.getByRole('button', { name: 'Clear filter' })
    fireEvent.click(clearBtn)

    expect(await screen.findByText('Ticket item 1')).toBeInTheDocument()
  })

  it('BOARD-02: shows Jira import CTA for an empty repo when connected and no local ticket creation UI', async () => {
    const projectId = 'p-empty-jira-only'
    const onLoadFromJira = vi.fn()
    stubProjectFetch(projectId, { tickets: [], workflows: [] })

    render(
      <RedesignHost
        projectId={projectId}
        rt={null}
        jiraConnected
        jiraDisconnected={false}
        onLoadFromJira={onLoadFromJira}
      />,
    )

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    fireEvent.click(await within(backlog).findByRole('button', { name: 'Load tickets from a Jira board' }))
    expect(onLoadFromJira).toHaveBeenCalledTimes(1)

    expect(screen.getByRole('button', { name: 'Import from Jira' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Create ticket' })).not.toBeInTheDocument()
    expect(screen.queryByRole('dialog', { name: 'Create local ticket' })).not.toBeInTheDocument()
  })

  it('BOARD-02: shows Connect Jira CTA for an empty repo when disconnected and no local ticket creation UI', async () => {
    const projectId = 'p-empty-disconnected'
    const onConnectJira = vi.fn()
    stubProjectFetch(projectId, { tickets: [], workflows: [] })

    render(
      <RedesignHost
        projectId={projectId}
        rt={null}
        jiraConnected={false}
        jiraDisconnected
        onConnectJira={onConnectJira}
      />,
    )

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    expect(within(backlog).getByText('Connect Jira to import tickets into your Backlog.')).toBeInTheDocument()
    fireEvent.click(await within(backlog).findByRole('button', { name: 'Connect Jira' }))
    expect(onConnectJira).toHaveBeenCalledTimes(1)

    expect(screen.queryByRole('button', { name: 'Create ticket' })).not.toBeInTheDocument()
    expect(screen.queryByRole('dialog', { name: 'Create local ticket' })).not.toBeInTheDocument()
  })

  it('BOARD-03: opens quick view via keyboard and pointer, closes on Escape restoring focus, opens Plan/Verification tab, and stays synced without losing filter or duplicating cards on reconnect', async () => {
    const projectId = 'p-quick'
    const fake = createFakeRealtime()
    const onSelectTicket = vi.fn()
    const state = {
      tickets: [
        makeTicket(1, { column: 'plan', substate: 'awaitingUser' }),
        makeTicket(2, { column: 'testing', substate: 'blocked' }),
        makeTicket(3, { column: 'backlog', substate: 'idle' }),
      ],
      workflows: [
        makeWorkflow('t-1', { column: 'plan', substate: 'awaitingUser', reason: 'approveImplementation' }),
        makeWorkflow('t-2', { column: 'testing', substate: 'blocked', reason: 'testsFailed' }),
      ],
      agents: [makeAgent('t-1', projectId, { status: 'needs_user', needsUser: true, needsUserReason: 'Approve plan' })],
    }
    stubProjectFetch(projectId, state)

    render(<RedesignHost projectId={projectId} rt={fake.rt} onSelectTicket={onSelectTicket} />)
    await screen.findAllByText('Ticket item 1')

    // Apply Needs you filter first; t-3 should be hidden.
    const filterTabs = screen.getByRole('tablist', { name: 'Ticket filters' })
    fireEvent.click(within(filterTabs).getByRole('tab', { name: /Needs you/ }))
    expect(screen.queryByText('Ticket item 3')).not.toBeInTheDocument()

    // Open quick view via keyboard on t-1 card button ('q').
    const card1 = screen.getByRole('button', { name: /^KS-1 Ticket item 1/ })
    card1.focus()
    fireEvent.keyDown(card1, { key: 'q' })

    const quickView = screen.getByRole('region', { name: 'Quick view: KS-1' })
    expect(quickView).toBeInTheDocument()
    expect(within(quickView).getByText('Approve plan')).toBeInTheDocument()

    // Live update arrives while quick view is open: updates status in place, stays on KS-1, keeps filter!
    state.workflows = [
      makeWorkflow('t-1', { column: 'plan', substate: 'awaitingUser', reason: 'reviewQuestion' }),
      makeWorkflow('t-2', { column: 'testing', substate: 'blocked', reason: 'testsFailed' }),
    ]
    state.agents = [makeAgent('t-1', projectId, { status: 'needs_user', needsUser: true, needsUserReason: 'Answer question' })]
    act(() => {
      fake.emit([
        { id: 'w1', type: 'WorkflowChanged', at: Date.now(), projectId, payload: null },
        {
          id: 'a1',
          type: 'AgentSummaryChanged',
          at: Date.now(),
          projectId,
          payload: makeAgent('t-1', projectId, { status: 'needs_user', needsUser: true, needsUserReason: 'Answer question' }),
        },
      ])
    })

    await waitFor(() => expect(within(quickView).getByText('Answer question')).toBeInTheDocument())
    expect(screen.getByRole('region', { name: 'Quick view: KS-1' })).toBeInTheDocument()
    expect(within(filterTabs).getByRole('tab', { name: /Needs you/ })).toHaveAttribute('aria-selected', 'true')
    expect(screen.queryByText('Ticket item 3')).not.toBeInTheDocument()

    // Reconnect returns duplicate ticket entry: no duplicate card, filter preserved.
    state.tickets = [state.tickets[0]!, state.tickets[0]!, state.tickets[1]!, state.tickets[2]!]
    act(() => {
      fake.reconnect()
    })
    await waitFor(() => {
      expect(screen.getAllByRole('button', { name: /^KS-1 Ticket item 1/ })).toHaveLength(1)
    })
    expect(screen.queryByText('Ticket item 3')).not.toBeInTheDocument()

    // Open Plan tab for the exact ticket.
    fireEvent.click(within(quickView).getByRole('button', { name: 'Open Plan' }))
    expect(mainModeOf(getTicketLayout(getWorkspaceLayoutState(), 't-1'))).toBe('plan')
    expect(onSelectTicket).toHaveBeenCalledWith('t-1', true)

    // Press Escape to close quick view and return focus to the card.
    fireEvent.keyDown(window, { key: 'Escape' })
    expect(screen.queryByRole('region', { name: 'Quick view: KS-1' })).not.toBeInTheDocument()
    expect(document.activeElement).toBe(card1)

    // Open quick view via pointer button on t-2 card inside Testing and open Verification tab.
    fireEvent.click(within(screen.getByRole('region', { name: 'Testing' })).getByRole('button', { name: 'Quick view KS-2' }))
    const quickView2 = screen.getByRole('region', { name: 'Quick view: KS-2' })
    fireEvent.click(within(quickView2).getByRole('button', { name: 'Open Verification' }))
    expect(mainModeOf(getTicketLayout(getWorkspaceLayoutState(), 't-2'))).toBe('test')
    expect(onSelectTicket).toHaveBeenCalledWith('t-2', true)
  })
})

describe('BoardWorkspace Jira-only ticket source', () => {
  it('never exposes local ticket creation UI or calls POST /projects/:id/tickets', async () => {
    const projectId = 'p-jira-only'
    const postCalls: string[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        if (method === 'POST' && url.endsWith(`/projects/${projectId}/tickets`)) {
          postCalls.push(url)
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <RedesignHost
        projectId={projectId}
        rt={null}
        jiraConnected
      />,
    )

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    expect(await within(backlog).findByRole('button', { name: 'Load tickets from a Jira board' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Import from Jira' })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Create ticket' })).not.toBeInTheDocument()
    expect(screen.queryByRole('dialog', { name: 'Create local ticket' })).not.toBeInTheDocument()
    expect(screen.queryByRole('status', { name: 'Created ticket' })).not.toBeInTheDocument()
    expect(postCalls).toHaveLength(0)
  })
})

describe('BoardWorkspace visual, enum, sparse layout, and i18n regressions', () => {
  it('avoids duplicate visible Board labels in the header while keeping heading and tablist roles', async () => {
    const projectId = 'p-header-dedupe'
    stubProjectFetch(projectId, {
      tickets: [makeTicket(1, { column: 'backlog', substate: 'idle' })],
      workflows: [],
    })

    const { container } = render(<RedesignHost projectId={projectId} rt={null} />)
    await screen.findByText('Ticket item 1')

    expect(screen.getByRole('heading', { name: 'Board' })).toBeInTheDocument()
    const boardTabs = screen.getByRole('tablist', { name: 'Board view' })
    expect(within(boardTabs).getAllByRole('tab').map((t) => t.textContent)).toEqual(['Board', 'Changes'])

    const header = container.querySelector('.ks-board-header')
    expect(header).not.toBeNull()
    const visibleBoardTexts = Array.from(header!.querySelectorAll('h1, [role="tab"]')).filter((el) => {
      return el.textContent?.trim() === 'Board' && !el.classList.contains('sr-only')
    })
    expect(visibleBoardTexts).toHaveLength(1)
  })

  it('maps raw reviewQuestion enum values in both card and Needs you rows, and uses sparse layout with owner rows for <= 5 tickets', async () => {
    const projectId = 'p-sparse-enum'
    const tickets = [
      makeTicket(1, { issueKey: 'SHOP-102', title: 'Tighten webhook retry backoff', column: 'plan', substate: 'awaitingUser' }),
      makeTicket(2, { issueKey: 'SHOP-101', title: 'Add idempotency key validation', column: 'implement', substate: 'running' }),
    ]
    const workflows = [
      makeWorkflow('t-1', { column: 'plan', substate: 'awaitingUser', reason: 'reviewQuestion', codeProvider: 'codex' }),
      makeWorkflow('t-2', { column: 'implement', substate: 'running', reason: null, codeProvider: 'claudeCode' }),
    ]
    const agents = [
      makeAgent('t-1', projectId, {
        status: 'needs_user',
        provider: 'codex',
        model: 'gpt-5',
        effort: 'medium',
        needsUser: true,
        needsUserReason: 'reviewQuestion',
        contextPercent: 22,
      }),
      makeAgent('t-2', projectId, {
        status: 'running',
        provider: 'claudeCode',
        model: 'claude-sonnet-4-6',
        effort: 'high',
        needsUser: false,
        needsUserReason: null,
        contextPercent: 34,
      }),
    ]
    stubProjectFetch(projectId, { tickets, workflows, agents })

    const { container } = render(<RedesignHost projectId={projectId} rt={null} />)
    await screen.findAllByText('Tighten webhook retry backoff')

    // Never render raw enum identifier anywhere on the page or in accessible names.
    expect(container.textContent).not.toContain('reviewQuestion')
    const cardButton = within(screen.getByRole('region', { name: 'Plan' })).getByRole('button', { name: /^SHOP-102/ })
    expect(cardButton.getAttribute('aria-label')).not.toContain('reviewQuestion')
    expect(cardButton.getAttribute('title')).not.toContain('reviewQuestion')

    // Human-readable label appears on both the card and the Needs you row.
    expect(within(screen.getByRole('region', { name: 'Plan' })).getByText('Question for you')).toBeInTheDocument()
    const needsSection = screen.getByRole('region', { name: 'Needs you' })
    expect(within(needsSection).getByText('Question for you')).toBeInTheDocument()
    expect(within(needsSection).getByText('Codex')).toBeInTheDocument()
    expect(needsSection.querySelector('[data-needs-you-layout="rows"]')).not.toBeNull()

    // Sparse board marker for <= 5 visible tickets.
    const stage = container.querySelector('.ks-board-stage')
    expect(stage?.getAttribute('data-board-density')).toBe('sparse')
  })

  it('scrolls the columns sideways when the user drags the empty space below a sparse board', async () => {
    const projectId = 'p-sparse-pan'
    stubProjectFetch(projectId, {
      tickets: [makeTicket(1, { column: 'plan', substate: 'awaitingUser' })],
      workflows: [makeWorkflow('t-1', { column: 'plan', substate: 'awaitingUser', reason: 'reviewQuestion' })],
    })

    const { container } = render(<RedesignHost projectId={projectId} rt={null} />)
    const needsYou = await screen.findByRole('region', { name: 'Needs you' })
    const stage = container.querySelector('.ks-board-stage')!
    const columns = screen.getByLabelText('Kanban board')
    const drag = (from: Element) => {
      columns.scrollLeft = 100
      fireEvent.pointerDown(from, { pointerType: 'mouse', button: 0, clientX: 500 })
      fireEvent.pointerMove(window, { clientX: 300 })
      const moved = columns.scrollLeft
      fireEvent.pointerUp(window)
      fireEvent.pointerMove(window, { clientX: 0 })
      return [moved, columns.scrollLeft]
    }

    expect(drag(stage)).toEqual([300, 300])
    expect(drag(needsYou)).toEqual([100, 100])
    expect(stage).not.toHaveClass('cursor-grabbing')
    expect(columns).not.toHaveClass('cursor-grabbing')
  })

  it('switches Board density to dense when more than 5 tickets are visible', async () => {
    const projectId = 'p-dense-layout'
    const tickets = Array.from({ length: 6 }, (_, idx) => makeTicket(idx + 1))
    stubProjectFetch(projectId, { tickets, workflows: [] })

    const { container } = render(<RedesignHost projectId={projectId} rt={null} />)
    await screen.findByText('Ticket item 1')

    const stage = container.querySelector('.ks-board-stage')
    expect(stage?.getAttribute('data-board-density')).toBe('dense')
  })

  it('localizes Board header, tabs, filters, columns, card statuses, and Needs you section into Vietnamese live', async () => {
    const projectId = 'p-i18n-vi'
    const tickets = [
      makeTicket(1, { issueKey: 'SHOP-102', title: 'Tighten webhook retry backoff', column: 'plan', substate: 'awaitingUser' }),
      makeTicket(2, { issueKey: 'SHOP-101', title: 'Add idempotency key validation', column: 'implement', substate: 'running' }),
    ]
    const workflows = [
      makeWorkflow('t-1', { column: 'plan', substate: 'awaitingUser', reason: 'reviewQuestion', codeProvider: 'codex' }),
      makeWorkflow('t-2', { column: 'implement', substate: 'running', reason: null, codeProvider: 'claudeCode' }),
    ]
    const agents = [
      makeAgent('t-1', projectId, {
        status: 'needs_user',
        provider: 'codex',
        model: 'gpt-5',
        effort: 'medium',
        needsUser: true,
        needsUserReason: 'reviewQuestion',
      }),
      makeAgent('t-2', projectId, {
        status: 'running',
        provider: 'claudeCode',
        model: 'claude-sonnet-4-6',
        effort: 'high',
      }),
    ]
    stubProjectFetch(projectId, { tickets, workflows, agents })

    render(<RedesignHost projectId={projectId} rt={null} />)
    await screen.findAllByText('Tighten webhook retry backoff')

    await act(async () => {
      await changeLanguage('vi')
    })

    expect(screen.getByRole('heading', { name: viCatalog['board.title'] })).toBeInTheDocument()
    const viewTabs = screen.getByRole('tablist', { name: viCatalog['board.viewTabsAria'] })
    expect(within(viewTabs).getAllByRole('tab').map((tab) => tab.textContent)).toEqual([
      viCatalog['board.tab.board'],
      viCatalog['board.tab.changes'],
    ])
    expect(screen.getByRole('button', { name: viCatalog['board.action.importFromJira'] })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'T\u1ea1o ticket' })).not.toBeInTheDocument()

    const planRegion = screen.getByRole('region', { name: viCatalog['board.column.plan'] })
    expect(within(planRegion).getByText(viCatalog['board.reason.reviewQuestion'])).toBeInTheDocument()
    const implRegion = screen.getByRole('region', { name: viCatalog['board.column.implement'] })
    expect(within(implRegion).getByText(viCatalog['board.status.running'])).toBeInTheDocument()

    const needsRegion = screen.getByRole('region', { name: viCatalog['board.needsYou.title'] })
    expect(within(needsRegion).getByText(viCatalog['board.reason.reviewQuestion'])).toBeInTheDocument()
    expect(within(needsRegion).getByRole('button', { name: 'Xem nhanh SHOP-102' })).toBeInTheDocument()
  })
})
