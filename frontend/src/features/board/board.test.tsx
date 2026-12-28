import { act, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { HubConnectionState } from '@microsoft/signalr'
import type { TicketCard } from '../jira/jiraApi'
import { Realtime } from '../../lib/realtime'
import { moveTargets, skipTargets, stepsBetween, type WorkflowCard } from '../workflow/workflowApi'
import { useSyncTickets, useTicketsError, useTicketsList } from '../tickets/useTickets'
import { Board, relativeTime } from './Board'
import { resolveCardStatus } from './cardMeta'
import { useSyncWorkflowCards, useWorkflowCardsMap } from './useWorkflowCards'

function useLoadedTickets(projectId: string | null, rt: Realtime | null) {
  useSyncTickets(projectId, rt)
  return { tickets: useTicketsList(projectId), error: useTicketsError(projectId) }
}

function useLoadedCards(projectId: string | null, rt: Realtime | null) {
  useSyncWorkflowCards(projectId, rt)
  return useWorkflowCardsMap(projectId)
}

const ticket = (over: Partial<TicketCard> = {}): TicketCard => ({
  id: 't1',
  issueKey: 'PROJ-1',
  title: 'Sign in',
  type: 'Bug',
  priority: 'High',
  labels: [],
  jiraStatus: 'To Do',
  column: 'backlog',
  substate: null,
  version: 1,
  acCount: 2,
  acFound: true,
  lastActivityAt: Date.now(),
  ...over,
})

const card = (over: Partial<WorkflowCard> = {}): WorkflowCard => ({
  ticketId: 't1',
  column: 'codeReview',
  substate: 'blocked',
  reason: 'testEvidenceStale',
  revision: 1,
  branch: 'PROJ-1-sign-in',
  codeProvider: 'claudeCode',
  lastTest: 'passed',
  lastCodeReview: 'stale',
  updatedAt: Date.now(),
  ...over,
})

describe('Board', () => {
  it('labels a changed branch and distinguishes restored sign-in from expired auth', () => {
    const board = (value: WorkflowCard) => <Board tickets={[ticket()]} workflows={new Map([['t1', value]])} />
    const { rerender } = render(board(card({ reason: 'branch_changed' })))
    expect(screen.getByText('Branch changed')).toBeInTheDocument()
    rerender(board(card({ reason: 'authExpired' })))
    expect(screen.getByText('Sign-in expired')).toBeInTheDocument()
    rerender(board(card({ reason: 'authExpired', signInRestored: true })))
    expect(screen.getByText('Signed in · Retry')).toBeInTheDocument()
  })

  it('renders 7 column trays with a colored icon, count, and empty state without column overflow clutter', () => {
    const icon = (name: string) => within(screen.getByRole('region', { name })).getByRole('heading', { name }).parentElement?.querySelector('svg')?.getAttribute('class')
    render(<Board tickets={[ticket()]} />)

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    expect(backlog.className).toContain('bg-surface')
    expect(backlog.className).toContain('rounded-card')
    expect(icon('Backlog')).toContain('text-muted-foreground')
    expect(within(backlog).getByRole('heading', { name: 'Backlog' })).toBeInTheDocument()
    expect(within(backlog).getByLabelText('1 ticket')).toHaveTextContent('1')
    expect(within(backlog).queryByRole('button', { name: 'Backlog options' })).not.toBeInTheDocument()

    const explain = screen.getByRole('region', { name: 'Explain' })
    expect(icon('Explain')).toContain('text-column-explain')
    expect(within(explain).getByText('No tickets')).toBeInTheDocument()
    expect(within(explain).queryByRole('button', { name: 'Explain options' })).not.toBeInTheDocument()

    expect(icon('Plan')).toContain('text-column-plan')
    expect(screen.queryByRole('region', { name: 'Plan Review' })).not.toBeInTheDocument()
    expect(icon('Implement')).toContain('text-column-implement')
    expect(icon('Testing')).toContain('text-warning')
    expect(icon('Code Review')).toContain('text-running')
    expect(icon('Done')).toContain('text-success')
  })

  it('shows a calm card and moves secondary metadata to the tooltip and aria-label', () => {
    render(<Board tickets={[ticket({ version: 2 })]} workflows={new Map([['t1', card()]])} />)

    const column = screen.getByRole('region', { name: 'Code Review' })
    const button = within(column).getByRole('button', { name: /^PROJ-1 Sign in/ })

    // Line 1: key, type icon, High/Highest priority icon
    expect(column).toHaveTextContent('PROJ-1')
    expect(within(column).getByLabelText('Bug')).toBeInTheDocument()
    expect(within(column).getByLabelText('Priority High')).toBeInTheDocument()

    // Line 2: title
    expect(column).toHaveTextContent('Sign in')

    // Then one status (dot + text) and the agent
    expect(column).toHaveTextContent('Tests out of date')
    expect(within(column).getByLabelText('Agent Claude')).toBeInTheDocument()

    // Secondary metadata stays off the card visual body
    expect(column).not.toHaveTextContent('PROJ-1-sign-in')
    expect(column).not.toHaveTextContent('2 AC')
    expect(column).not.toHaveTextContent('Review stale')
    expect(column).not.toHaveTextContent('v2')
    expect(column).not.toHaveTextContent('To Do')

    // Full context remains accessible via aria-label and native tooltip
    expect(button).toHaveAccessibleName(
      /PROJ-1 Sign in, Code Review, blocked, Tests out of date, agent Claude, branch PROJ-1-sign-in, tests passed, code review stale, version 2, 2 AC/,
    )
    const tooltip = button.getAttribute('title') ?? ''
    expect(tooltip).toContain('Branch: PROJ-1-sign-in')
    expect(tooltip).toContain('Tests: passed')
    expect(tooltip).toContain('Code review: stale')
    expect(tooltip).toContain('Acceptance criteria: 2 AC')
    expect(tooltip).toContain('v2')
  })

  it('shows priority icons only for High and Highest priorities', () => {
    render(
      <Board
        tickets={[
          ticket({ id: 't1', issueKey: 'PROJ-1', priority: 'Highest' }),
          ticket({ id: 't2', issueKey: 'PROJ-2', priority: 'High' }),
          ticket({ id: 't3', issueKey: 'PROJ-3', priority: 'Medium' }),
          ticket({ id: 't4', issueKey: 'PROJ-4', priority: 'Low' }),
          ticket({ id: 't5', issueKey: 'PROJ-5', priority: 'Lowest' }),
        ]}
      />,
    )

    expect(screen.getByLabelText('Priority Highest')).toBeInTheDocument()
    expect(screen.getByLabelText('Priority High')).toBeInTheDocument()
    expect(screen.queryByLabelText('Priority Medium')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Priority Low')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Priority Lowest')).not.toBeInTheDocument()
  })

  it('shows Waiting on the chip and keeps waiting details in tooltip and aria-label', () => {
    const waiting = card({
      column: 'testing',
      substate: 'running',
      reason: null,
      waiting: 'workspaceBusy',
      waitingDetail: 'Waiting for the workspace: an agent session is writing in it.',
    })
    render(<Board tickets={[ticket()]} workflows={new Map([['t1', waiting]])} />)

    const column = screen.getByRole('region', { name: 'Testing' })
    expect(column).toHaveTextContent('Waiting')
    expect(column).not.toHaveTextContent('Running')
    expect(column).not.toHaveTextContent('an agent session is writing in it')
    const button = within(column).getByRole('button', { name: /PROJ-1 Sign in, Testing, waiting/ })
    expect(button).toHaveAccessibleName(/an agent session is writing in it/)
    expect(button.getAttribute('title')).toContain('an agent session is writing in it')
  })

  it('shows Running, Needs you, Blocked, and Idle status chips when no reason overrides them', () => {
    const tickets = [
      ticket({ id: 't1', issueKey: 'PROJ-1', title: 'Run step' }),
      ticket({ id: 't2', issueKey: 'PROJ-2', title: 'Approve plan' }),
      ticket({ id: 't3', issueKey: 'PROJ-3', title: 'Blocked step' }),
      ticket({ id: 't4', issueKey: 'PROJ-4', title: 'Idle active step' }),
    ]
    const workflows = new Map<string, WorkflowCard>([
      ['t1', card({ ticketId: 't1', column: 'implement', substate: 'running', reason: null })],
      ['t2', card({ ticketId: 't2', column: 'plan', substate: 'awaitingUser', reason: null })],
      ['t3', card({ ticketId: 't3', column: 'testing', substate: 'blocked', reason: null })],
      ['t4', card({ ticketId: 't4', column: 'explain', substate: 'idle', reason: null })],
    ])
    render(<Board tickets={tickets} workflows={workflows} />)

    expect(within(screen.getByRole('region', { name: 'Implement' })).getByText('Running')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Plan' })).getByText('Needs you')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Testing' })).getByText('Blocked')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Explain' })).getByText('Idle')).toBeInTheDocument()
  })

  it('shows the Git delivery Chip only on Done cards and keeps rich E2E aria-label', () => {
    const tickets = [
      ticket({ id: 't1', issueKey: 'PROJ-1', title: 'Delivered' }),
      ticket({ id: 't2', issueKey: 'PROJ-2', title: 'Add email validation' }),
      ticket({ id: 't3', issueKey: 'PROJ-3', title: 'Still implementing' }),
    ]
    const workflows = new Map<string, WorkflowCard>([
      ['t1', card({ ticketId: 't1', column: 'done', substate: 'idle', reason: null, delivery: 'pushed', codeProvider: 'codex' })],
      ['t2', card({ ticketId: 't2', column: 'done', substate: 'idle', reason: null, delivery: 'committed', codeProvider: 'claudeCode' })],
      ['t3', card({ ticketId: 't3', column: 'implement', substate: 'running', reason: null, delivery: 'uncommitted', codeProvider: 'claudeCode' })],
    ])
    render(<Board tickets={tickets} workflows={workflows} />)

    const done = screen.getByRole('region', { name: 'Done' })
    expect(within(done).getByText('Pushed')).toBeInTheDocument()
    expect(within(done).getByText('Committed')).toBeInTheDocument()
    expect(within(done).getByLabelText('Agent Codex')).toBeInTheDocument()
    expect(within(done).getByRole('button', { name: /^PROJ-2 .*Done/ })).toHaveAccessibleName(/delivery committed/)

    const implement = screen.getByRole('region', { name: 'Implement' })
    expect(implement).not.toHaveTextContent('Uncommitted')
  })

  it('highlights the selected card with the violet outline', () => {
    render(<Board tickets={[ticket({ id: 't1', issueKey: 'PROJ-1' }), ticket({ id: 't2', issueKey: 'PROJ-2', title: 'Other' })]} selectedId="t1" />)

    const selectedButton = screen.getByRole('button', { name: /^PROJ-1 Sign in/ })
    const unselectedButton = screen.getByRole('button', { name: /^PROJ-2 Other/ })

    expect(selectedButton).toHaveAttribute('aria-pressed', 'true')
    expect(selectedButton.parentElement).toHaveClass('card-selected', 'border', 'border-primary/70')

    expect(unselectedButton).toHaveAttribute('aria-pressed', 'false')
    expect(unselectedButton.parentElement).toHaveClass('border-transparent')
    expect(unselectedButton.parentElement).not.toHaveClass('card-selected')
  })

  it('moves a card with the Move to menu instead of dragging, closes on Escape, and opens the terminal with Enter', () => {
    const onMove = vi.fn()
    const onOpenTerminal = vi.fn()
    render(<Board tickets={[ticket()]} workflows={new Map([['t1', card()]])} onMove={onMove} onOpenTerminal={onOpenTerminal} />)

    const trigger = screen.getByRole('button', { name: 'Move PROJ-1 to…' })
    fireEvent.click(trigger)
    const menu = screen.getByRole('menu', { name: 'Move PROJ-1 to' })
    expect(within(menu).getAllByRole('menuitem').map((m) => m.textContent)).toEqual([
      'Backlog',
      'Explain',
      'Plan',
      'Implement',
      'Testing (run tests)',
      'Done',
    ])
    fireEvent.keyDown(menu, { key: 'Escape' })
    expect(screen.queryByRole('menu', { name: 'Move PROJ-1 to' })).not.toBeInTheDocument()
    expect(document.activeElement).toBe(trigger)

    fireEvent.click(trigger)
    const reopened = screen.getByRole('menu', { name: 'Move PROJ-1 to' })
    fireEvent.click(within(reopened).getByRole('menuitem', { name: 'Implement' }))
    expect(onMove).toHaveBeenCalledWith('t1', 'implement')

    fireEvent.keyDown(screen.getByRole('button', { name: /^PROJ-1 Sign in/ }), { key: 'Enter' })
    expect(onOpenTerminal).toHaveBeenCalledWith('t1')
  })

  it('scrolls sideways when the user drags empty space, but not when they drag a card', () => {
    render(<Board tickets={[ticket()]} />)
    const board = screen.getByLabelText('Kanban board')
    const drag = (from: Element) => {
      board.scrollLeft = 100
      fireEvent.pointerDown(from, { pointerType: 'mouse', button: 0, clientX: 500 })
      fireEvent.pointerMove(window, { clientX: 300 })
      const moved = board.scrollLeft
      fireEvent.pointerUp(window)
      fireEvent.pointerMove(window, { clientX: 0 })
      return [moved, board.scrollLeft]
    }

    expect(drag(screen.getAllByText('No tickets')[0]!)).toEqual([300, 300])
    expect(drag(screen.getByText('Sign in'))).toEqual([100, 100])
    expect(board).not.toHaveClass('cursor-grabbing')
  })

  it('moves focus between cards with J and K in column order', () => {
    render(
      <Board
        tickets={[ticket({ id: 'a', issueKey: 'A-1', title: 'Later' }), ticket({ id: 'b', issueKey: 'B-1', title: 'Earlier' })]}
        workflows={new Map([['a', card({ ticketId: 'a', column: 'done', substate: 'idle', reason: null })]])}
      />,
    )

    fireEvent.keyDown(window, { key: 'j' })
    expect(document.activeElement).toHaveAccessibleName(/^B-1 Earlier/)
    fireEvent.keyDown(window, { key: 'j' })
    expect(document.activeElement).toHaveAccessibleName(/^A-1 Later/)
    fireEvent.keyDown(window, { key: 'k' })
    expect(document.activeElement).toHaveAccessibleName(/^B-1 Earlier/)
  })

  it('offers only backward moves, plus Testing to re-run tests after Testing', () => {
    expect(moveTargets('plan', 'running')).toEqual(['backlog', 'explain'])
    expect(moveTargets('done', 'idle')).toEqual(['backlog', 'explain', 'plan', 'implement', 'testing'])
    expect(moveTargets('testing', 'running')).toEqual(['backlog', 'explain', 'plan', 'implement'])
    expect(relativeTime(0, 90_000)).toBe('2m ago')
  })

  it('offers later steps to skip to, and marks a Done ticket without tests as not verified', () => {
    expect(skipTargets('backlog')).toEqual(['plan', 'implement', 'testing', 'codeReview'])
    expect(skipTargets('explain')).toEqual(['plan', 'implement', 'testing', 'codeReview', 'done'])
    expect(skipTargets('done')).toEqual([])
    expect(stepsBetween('backlog', 'implement')).toEqual(['explain', 'plan'])
    expect(stepsBetween('testing', 'done')).toEqual(['testing', 'codeReview'])
    expect(stepsBetween('done', 'testing')).toEqual([])

    const done = card({ column: 'done', substate: 'idle', reason: null, delivery: 'pushed' })
    expect(resolveCardStatus('done', 'idle', done, null, null)?.label).toBe('Pushed')
    expect(resolveCardStatus('done', 'idle', { ...done, skippedSteps: ['plan'] }, null, null)?.label).toBe('Pushed')
    expect(resolveCardStatus('done', 'idle', { ...done, skippedSteps: ['testing'] }, null, null)?.label).toBe('Not verified')
  })

  it('shows the Jira board CTA only in an empty Backlog when Jira is connected', () => {
    const onLoadFromJira = vi.fn()
    const { rerender } = render(<Board tickets={[]} jiraConnected={true} onLoadFromJira={onLoadFromJira} />)

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    const cta = within(backlog).getByRole('button', { name: 'Load tickets from a Jira board' })
    expect(within(backlog).getByText('No tickets')).toBeInTheDocument()
    fireEvent.click(cta)
    expect(onLoadFromJira).toHaveBeenCalledTimes(1)

    // Never shown on other empty columns.
    const explain = screen.getByRole('region', { name: 'Explain' })
    expect(within(explain).queryByRole('button', { name: 'Load tickets from a Jira board' })).not.toBeInTheDocument()

    // Hidden when Jira is disconnected.
    rerender(<Board tickets={[]} jiraConnected={false} onLoadFromJira={onLoadFromJira} />)
    expect(screen.queryByRole('button', { name: 'Load tickets from a Jira board' })).not.toBeInTheDocument()

    // Hidden when Backlog already has tickets.
    rerender(<Board tickets={[ticket({ id: 't1', issueKey: 'ABC-123', column: 'backlog' })]} jiraConnected={true} onLoadFromJira={onLoadFromJira} />)
    expect(screen.queryByRole('button', { name: 'Load tickets from a Jira board' })).not.toBeInTheDocument()
  })

  it('shows Connect Jira CTA in an empty Backlog when disconnected and never offers local ticket creation', () => {
    const onConnectJira = vi.fn()
    render(<Board tickets={[]} jiraConnected={false} onConnectJira={onConnectJira} />)

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    expect(within(backlog).getByText('Connect Jira to import tickets into your Backlog.')).toBeInTheDocument()
    fireEvent.click(within(backlog).getByRole('button', { name: 'Connect Jira' }))
    expect(onConnectJira).toHaveBeenCalledTimes(1)
    expect(screen.queryByRole('button', { name: 'Create ticket' })).not.toBeInTheDocument()
  })
})

describe('board realtime reconciliation', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('re-fetches tickets and workflow cards after SignalR reconnect finishes resubscribing (F-21)', async () => {
    const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
    let reconnectedHandler: (() => void) | null = null
    let resolveResub: (() => void) | null = null
    let subscribeCalls = 0
    const fakeConnection = {
      state: HubConnectionState.Connected,
      on: vi.fn(),
      onreconnecting: vi.fn(),
      onreconnected: vi.fn((cb: () => void) => {
        reconnectedHandler = cb
      }),
      onclose: vi.fn(),
      start: vi.fn(async () => undefined),
      stop: vi.fn(async () => undefined),
      invoke: vi.fn(() => {
        subscribeCalls += 1
        if (subscribeCalls === 2) {
          return new Promise<void>((resolve) => {
            resolveResub = resolve
          })
        }

        return Promise.resolve()
      }),
    }

    const rt = new Realtime('http://127.0.0.1/hubs/app', fakeConnection as never)
    let currentTickets = [ticket({ id: 't1', title: 'Initial title' })]
    let currentCards = [card({ ticketId: 't1', column: 'implement', substate: 'running' })]

    const fetchMock = vi.fn((url: string) => {
      if (url === '/api/projects/p1/tickets') {
        return Promise.resolve(json(currentTickets))
      }

      if (url === '/api/projects/p1/workflows') {
        return Promise.resolve(json(currentCards))
      }

      return Promise.resolve(json([]))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { result } = renderHook(() => ({
      tickets: useLoadedTickets('p1', rt),
      cards: useLoadedCards('p1', rt),
    }))

    await waitFor(() => expect(result.current.tickets.tickets[0]?.title).toBe('Initial title'))
    await waitFor(() => expect(result.current.cards.get('t1')?.column).toBe('implement'))
    const initialFetches = fetchMock.mock.calls.length

    // State changes on the server while disconnected.
    currentTickets = [ticket({ id: 't1', title: 'Updated while offline' })]
    currentCards = [card({ ticketId: 't1', column: 'done', substate: 'idle', reason: null })]

    // Reconnect starts resubscribing; refresh must wait until SubscribeProject finishes.
    act(() => {
      reconnectedHandler!()
    })
    await Promise.resolve()
    expect(fetchMock.mock.calls.length).toBe(initialFetches)

    await act(async () => {
      resolveResub!()
      await Promise.resolve()
    })

    await waitFor(() => expect(result.current.tickets.tickets[0]?.title).toBe('Updated while offline'))
    await waitFor(() => expect(result.current.cards.get('t1')?.column).toBe('done'))
  })

  it('clears previous project tickets and workflow cards immediately when switching projects while loading or failing (F-22)', async () => {
    const json = (body: unknown, status = 200) =>
      new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

    let resolveProjectBTickets: ((res: Response) => void) | null = null
    let resolveProjectBCards: ((res: Response) => void) | null = null

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/projects/pA/tickets') {
          return Promise.resolve(json([ticket({ id: 'tA', issueKey: 'A-1', title: 'Project A ticket' })]))
        }

        if (url === '/api/projects/pA/workflows') {
          return Promise.resolve(json([card({ ticketId: 'tA', column: 'implement', substate: 'running' })]))
        }

        if (url === '/api/projects/pB/tickets') {
          return new Promise<Response>((resolve) => {
            resolveProjectBTickets = resolve
          })
        }

        if (url === '/api/projects/pB/workflows') {
          return new Promise<Response>((resolve) => {
            resolveProjectBCards = resolve
          })
        }

        return Promise.resolve(json({ error: 'failed' }, 500))
      }),
    )

    const { result, rerender } = renderHook(
      ({ projectId }: { projectId: string | null }) => ({
        tickets: useLoadedTickets(projectId, null),
        cards: useLoadedCards(projectId, null),
      }),
      { initialProps: { projectId: 'pA' as string | null } },
    )

    await waitFor(() => expect(result.current.tickets.tickets.map((t) => t.id)).toEqual(['tA']))
    await waitFor(() => expect(result.current.cards.get('tA')?.column).toBe('implement'))

    // Switch to project B while requests are pending: project A data disappears immediately.
    rerender({ projectId: 'pB' })
    expect(result.current.tickets.tickets).toEqual([])
    expect(result.current.tickets.error).toBeNull()
    expect(result.current.cards.size).toBe(0)

    // When project B's fetches fail, project A data must remain cleared and B's error surfaces.
    await act(async () => {
      resolveProjectBTickets!(json({ error: 'Project B offline' }, 503))
      resolveProjectBCards!(json({ error: 'Project B offline' }, 503))
      await Promise.resolve()
    })

    await waitFor(() => expect(result.current.tickets.error).toBe('Project B offline'))
    expect(result.current.tickets.tickets).toEqual([])
    expect(result.current.cards.size).toBe(0)
  })

  it('shows an Open in Jira icon link on board cards with a safe jiraUrl without opening the ticket, and hides it when absent or unsafe', () => {
    const onSelect = vi.fn()
    const withSafe = { ...ticket({ id: 't1', issueKey: 'PROJ-1' }), jiraUrl: 'https://acme.atlassian.net/browse/PROJ-1' } as TicketCard
    const withoutUrl = ticket({ id: 't2', issueKey: 'PROJ-2', title: 'No Jira URL' })
    const withUnsafe = { ...ticket({ id: 't3', issueKey: 'PROJ-3', title: 'Unsafe URL' }), jiraUrl: 'javascript:alert(1)' } as TicketCard

    render(<Board tickets={[withSafe, withoutUrl, withUnsafe]} onSelect={onSelect} />)

    const jiraLink = screen.getByRole('link', { name: 'Open PROJ-1 in Jira' })
    expect(jiraLink).toHaveAttribute('href', 'https://acme.atlassian.net/browse/PROJ-1')
    expect(jiraLink).toHaveAttribute('target', '_blank')
    expect(jiraLink).toHaveAttribute('rel', 'noreferrer noopener')

    fireEvent.pointerDown(jiraLink)
    fireEvent.mouseDown(jiraLink)
    fireEvent.click(jiraLink)
    expect(onSelect).not.toHaveBeenCalled()

    expect(screen.queryByRole('link', { name: 'Open PROJ-2 in Jira' })).not.toBeInTheDocument()
    expect(screen.queryByRole('link', { name: 'Open PROJ-3 in Jira' })).not.toBeInTheDocument()
  })
})

describe('board redesign requirements', () => {
  it('BOARD-01: shows a status icon and text plus a concise next step on cards', () => {
    const { container } = render(
      <Board
        tickets={[
          ticket({ id: 't1', issueKey: 'PROJ-1', title: 'Review plan', column: 'plan', substate: 'awaitingUser' }),
          ticket({ id: 't2', issueKey: 'PROJ-2', title: 'Fix tests', column: 'testing', substate: 'blocked' }),
        ]}
        workflows={
          new Map([
            ['t1', card({ ticketId: 't1', column: 'plan', substate: 'awaitingUser', reason: 'approveImplementation' })],
            ['t2', card({ ticketId: 't2', column: 'testing', substate: 'blocked', reason: 'testsFailed' })],
          ])
        }
      />,
    )

    const statuses = container.querySelectorAll('[data-card-status]')
    expect(statuses).toHaveLength(2)
    expect(statuses[0]?.querySelector('svg')).not.toBeNull()
    expect(statuses[0]).toHaveTextContent('Approve plan')
    expect(statuses[1]?.querySelector('svg')).not.toBeNull()
    expect(statuses[1]).toHaveTextContent('Tests failed')

    expect(within(screen.getByRole('region', { name: 'Plan' })).getByText(/Next: Approve plan/)).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Testing' })).getByText(/Next: Re-run tests/)).toBeInTheDocument()
  })

  it('BOARD-02: distinguishes empty Backlog with active tickets elsewhere from a truly empty repository', () => {
    const onLoadFromJira = vi.fn()
    render(
      <Board
        tickets={[ticket({ id: 't1', issueKey: 'PROJ-1', column: 'implement' })]}
        totalTicketCount={1}
        isFiltered={false}
        jiraConnected
        onLoadFromJira={onLoadFromJira}
      />,
    )

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    expect(within(backlog).getByText('No tickets')).toBeInTheDocument()
    expect(within(backlog).queryByRole('button', { name: 'Load tickets from a Jira board' })).not.toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Implement' })).getByLabelText('1 ticket')).toHaveTextContent('1')
  })

  it('BOARD-02: hides the empty-repo Jira CTA and shows Clear filter when filtered to zero tickets', () => {
    const onResetFilters = vi.fn()
    const onLoadFromJira = vi.fn()
    render(
      <Board
        tickets={[]}
        totalTicketCount={3}
        isFiltered
        onResetFilters={onResetFilters}
        jiraConnected
        onLoadFromJira={onLoadFromJira}
      />,
    )

    expect(screen.queryByRole('button', { name: 'Load tickets from a Jira board' })).not.toBeInTheDocument()
    const clearBtn = screen.getByRole('button', { name: 'Clear filter' })
    fireEvent.click(clearBtn)
    expect(onResetFilters).toHaveBeenCalledTimes(1)
  })

  it('BOARD-03: deduplicates duplicate ticket ids so reconnect races never render duplicate cards', () => {
    const dup = ticket({ id: 't-dup', issueKey: 'PROJ-9', title: 'Reconnect ticket', column: 'implement' })
    render(<Board tickets={[dup, { ...dup }]} />)

    expect(screen.getAllByRole('button', { name: /^PROJ-9 Reconnect ticket/ })).toHaveLength(1)
    expect(within(screen.getByRole('region', { name: 'Implement' })).getByLabelText('1 ticket')).toHaveTextContent('1')
  })
})
