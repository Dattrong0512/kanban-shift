import { act, render, renderHook, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { HubConnectionState } from '@microsoft/signalr'
import { formatAgentFooter, type AgentSummary } from '../agents/agentApi'
import type { TicketCard } from '../jira/jiraApi'
import { Realtime, type EventEnvelope } from '../../lib/realtime'
import type { WorkflowCard } from '../workflow/workflowApi'
import { Board, TicketCardView } from './Board'
import { useAgentSummariesMap, useSyncAgentSummaries } from './useAgentSummaries'

const ticket = (over: Partial<TicketCard> = {}): TicketCard => ({
  id: 't1',
  issueKey: 'SHOP-1054',
  title: 'Add discount codes to the cart',
  type: 'Story',
  priority: 'High',
  labels: [],
  jiraStatus: 'In Progress',
  column: 'implement',
  substate: 'running',
  version: 1,
  acCount: 3,
  acFound: true,
  lastActivityAt: Date.now(),
  ...over,
})

const workflow = (over: Partial<WorkflowCard> = {}): WorkflowCard => ({
  ticketId: 't1',
  column: 'implement',
  substate: 'running',
  reason: null,
  revision: 1,
  branch: 'SHOP-1054-map-statuses',
  codeProvider: 'claudeCode',
  lastTest: null,
  lastCodeReview: null,
  updatedAt: Date.now(),
  ...over,
})

const agent = (over: Partial<AgentSummary> = {}): AgentSummary => ({
  ticketId: 't1',
  projectId: 'p1',
  status: 'running',
  provider: 'claudeCode',
  model: 'claude-sonnet-5-6',
  effort: 'medium',
  lastLine: 'Edited DiscountRules.cs (+42 -8). Running dotnet build…',
  contextPercent: 61,
  needsUser: false,
  needsUserReason: null,
  updatedAt: Date.now(),
  activeRole: 'code',
  isTerminalPaused: false,
  ...over,
})

describe('TicketCardView agent enhancements', () => {
  it('shows one live status, the agent and the context bar, and keeps the last output line in the tooltip', () => {
    const { container } = render(
      <Board
        tickets={[ticket()]}
        workflows={new Map([['t1', workflow()]])}
        agentSummaries={new Map([['t1', agent()]])}
      />,
    )

    const implement = screen.getByRole('region', { name: 'Implement' })
    expect(within(implement).getAllByText('Running')).toHaveLength(1)
    expect(container.querySelectorAll('[data-card-status]')).toHaveLength(1)
    expect(container.querySelector('[data-card-status="running"] .agent-pulse')).not.toBeNull()
    expect(container.querySelector('[data-workflow-live="implement"]')).not.toBeNull()

    const line = 'Edited DiscountRules.cs (+42 -8). Running dotnet build…'
    expect(implement).not.toHaveTextContent(line)
    expect(within(implement).getByRole('button', { name: /^SHOP-1054/ }).getAttribute('title')).toContain(line)

    expect(implement).toHaveTextContent('Claude Code · Sonnet 5.6 · Medium')
    expect(within(implement).getByLabelText('Context 61%')).toHaveTextContent('61%')

    const bar = container.querySelector<HTMLElement>('[data-context-bar]')
    expect(bar).not.toBeNull()
    expect(bar?.dataset.hot).toBe('false')
    expect(bar?.className).toContain('bg-primary')
    expect(bar?.style.width).toBe('61%')

    // Strict check: zero checkboxes on cards.
    expect(container.querySelectorAll('input[type="checkbox"]').length).toBe(0)
  })

  it('switches context bar to warning color above 70% and shows why the ticket needs the user with an inset warning border', () => {
    const { container } = render(
      <TicketCardView
        ticket={ticket({ id: 't6', issueKey: 'SHOP-1040', title: 'Dark mode choice is not saved' })}
        workflow={workflow({ ticketId: 't6', column: 'implement', substate: 'running' })}
        agentSummary={agent({
          ticketId: 't6',
          status: 'needs_user',
          provider: 'claudeCode',
          model: 'claude-opus-5-6',
          effort: 'max',
          lastLine: 'Wants to run: git stash push -m "kanbanshift"',
          contextPercent: 78,
          needsUser: true,
          needsUserReason: 'Approval needed',
        })}
        selected={false}
      />,
    )

    const cardRoot = container.firstElementChild as HTMLElement
    expect(cardRoot.dataset.needsUser).toBe('true')
    expect(cardRoot.className).toContain('card-needs-user')
    expect(screen.getByText('Approval needed')).toBeInTheDocument()

    expect(container.querySelector('[data-card-status="warning"]')).toHaveTextContent('Approval needed')
    expect(container).not.toHaveTextContent('Wants to run')

    const bar = container.querySelector<HTMLElement>('[data-context-bar]')
    expect(bar?.dataset.hot).toBe('true')
    expect(bar?.className).toContain('bg-warning')
    expect(bar?.style.width).toBe('78%')
    expect(screen.getByLabelText('Context 78%')).toHaveTextContent('78%')
    expect(screen.queryByText('Running')).not.toBeInTheDocument()
    expect(container.querySelectorAll('input[type="checkbox"]').length).toBe(0)
  })

  it('shows dual Code -> Review footer when code agent and review agent differ', () => {
    const dual = agent({
      provider: 'claudeCode',
      model: 'Sonnet',
      effort: 'medium',
      codeProvider: 'claudeCode',
      codeModel: 'Sonnet',
      reviewProvider: 'codex',
      reviewModel: 'gpt-6.2-sol',
      activeRole: 'code',
      contextPercent: 45,
    })

    expect(formatAgentFooter(dual)).toBe('Claude Code · Sonnet → Codex review')

    render(
      <TicketCardView
        ticket={ticket()}
        workflow={workflow()}
        agentSummary={dual}
        selected={false}
      />,
    )

    expect(screen.getByText('Claude Code · Sonnet → Codex review')).toBeInTheDocument()
  })

  it('shows Terminal open · workflow paused when an editing terminal holds the workspace writer lease', () => {
    render(
      <TicketCardView
        ticket={ticket()}
        workflow={workflow({ waiting: 'workspaceBusy' })}
        agentSummary={agent({
          status: 'paused_terminal',
          isTerminalPaused: true,
          lastLine: 'Waiting at interactive prompt',
          contextPercent: 32,
        })}
        selected={false}
      />,
    )

    expect(screen.getByText('Terminal open · workflow paused')).toBeInTheDocument()
  })

  it('shows a short Failed status in Backlog and never the error text', () => {
    const { container, rerender } = render(
      <TicketCardView
        ticket={ticket({ column: 'backlog', substate: 'idle' })}
        workflow={null}
        agentSummary={agent({ status: 'failed', lastLine: 'Failed to authenticate: OAuth session expired', contextPercent: null })}
        selected={false}
      />,
    )

    expect(container.querySelector('[data-card-status="danger"]')).toHaveTextContent('Failed')
    expect(container).not.toHaveTextContent('Failed to authenticate')

    rerender(<TicketCardView ticket={ticket({ column: 'backlog', substate: 'idle' })} workflow={null} selected={false} />)
    expect(container.querySelector('[data-card-status]')).toBeNull()
  })

  it('shows exactly one visual icon inside StatusPill (no duplicate dot plus spinner)', () => {
    const { container } = render(
      <TicketCardView
        ticket={ticket()}
        workflow={workflow({ substate: 'running' })}
        agentSummary={agent({ status: 'running', needsUser: false })}
        selected={false}
      />,
    )

    const pill = container.querySelector('[data-card-status="running"]')
    expect(pill).not.toBeNull()
    expect(pill?.querySelectorAll('svg')).toHaveLength(1)
    expect(pill?.querySelector('.agent-pulse')).not.toBeNull()
    expect(pill?.querySelectorAll('span[aria-hidden="true"]')).toHaveLength(0)
  })

  it('maps raw workflow reason codes in agentSummary.needsUserReason to readable labels and renders compact age footer', () => {
    const now = Date.now()
    const { container } = render(
      <TicketCardView
        ticket={ticket({ id: 't-rq', issueKey: 'SHOP-102', lastActivityAt: now - 300_000 })}
        workflow={workflow({ ticketId: 't-rq', column: 'plan', substate: 'awaitingUser', reason: 'reviewQuestion', codeProvider: 'codex', updatedAt: now - 300_000 })}
        agentSummary={agent({
          ticketId: 't-rq',
          status: 'needs_user',
          provider: 'codex',
          model: 'gpt-5',
          effort: 'medium',
          needsUser: true,
          needsUserReason: 'reviewQuestion',
          updatedAt: now - 300_000,
        })}
        selected={false}
      />,
    )

    const pill = container.querySelector('[data-card-status="warning"]')
    expect(pill).toHaveTextContent('Question for you')
    expect(container.textContent).not.toContain('reviewQuestion')
    expect(container.querySelector('[data-card="t-rq"]')?.getAttribute('aria-label')).not.toContain('reviewQuestion')

    const footer = container.querySelector('[data-card-footer]')
    expect(footer).not.toBeNull()
    expect(footer).toHaveTextContent('Codex · gpt-5 · Medium')
    expect(footer).toHaveTextContent('5m')
  })
})

describe('agent summaries', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('fetches initial snapshot from GET /api/projects/{projectId}/agents and applies live AgentSummaryChanged events', async () => {
    const json = (body: unknown) => new Response(JSON.stringify(body), { status: 200, headers: { 'Content-Type': 'application/json' } })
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
      invoke: vi.fn(() => Promise.resolve()),
    }

    const rt = new Realtime('http://127.0.0.1/hubs/app', fakeConnection as never)
    let serverSnapshot: AgentSummary[] = [
      agent({ ticketId: 't1', projectId: 'p1', lastLine: 'Initial line', contextPercent: 20 }),
    ]

    const fetchMock = vi.fn((url: string) => {
      if (url === '/api/projects/p1/agents') {
        return Promise.resolve(json(serverSnapshot))
      }

      if (url === '/api/projects/p2/agents') {
        return Promise.resolve(json([]))
      }

      return Promise.resolve(json([]))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { result, rerender } = renderHook(
      ({ projectId }: { projectId: string | null }) => {
        useSyncAgentSummaries(projectId, rt)
        return useAgentSummariesMap(projectId)
      },
      { initialProps: { projectId: 'p1' as string | null } },
    )

    await waitFor(() => expect(result.current.get('t1')?.lastLine).toBe('Initial line'))
    const fetchesBeforeEvent = fetchMock.mock.calls.length

    // Live AgentSummaryChanged updates the map directly without re-fetching.
    act(() => {
      eventsHandler!([
        {
          id: 'evt-1',
          type: 'AgentSummaryChanged',
          at: Date.now(),
          projectId: 'p1',
          payload: agent({
            ticketId: 't1',
            projectId: 'p1',
            status: 'needs_user',
            needsUser: true,
            needsUserReason: 'Needs your answer',
            lastLine: 'Which layer should own the retry?',
            contextPercent: 74,
          }),
        },
        {
          id: 'evt-other-project',
          type: 'AgentSummaryChanged',
          at: Date.now(),
          projectId: 'other',
          payload: agent({ ticketId: 't99', projectId: 'other', lastLine: 'Ignored' }),
        },
      ])
    })

    expect(result.current.get('t1')?.needsUser).toBe(true)
    expect(result.current.get('t1')?.needsUserReason).toBe('Needs your answer')
    expect(result.current.get('t1')?.lastLine).toBe('Which layer should own the retry?')
    expect(result.current.get('t1')?.contextPercent).toBe(74)
    expect(result.current.has('t99')).toBe(false)
    expect(fetchMock.mock.calls.length).toBe(fetchesBeforeEvent)

    // Reconnect triggers a fresh snapshot fetch.
    serverSnapshot = [agent({ ticketId: 't1', projectId: 'p1', lastLine: 'After reconnect', contextPercent: 80 })]
    act(() => {
      reconnectedHandler!()
    })
    await waitFor(() => expect(result.current.get('t1')?.lastLine).toBe('After reconnect'))

    // Switching projects clears previous project summaries immediately.
    rerender({ projectId: 'p2' })
    expect(result.current.size).toBe(0)
    await waitFor(() => expect(fetchMock).toHaveBeenCalledWith('/api/projects/p2/agents', expect.anything()))
  })
})
