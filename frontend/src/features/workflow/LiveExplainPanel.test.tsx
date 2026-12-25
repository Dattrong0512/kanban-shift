import { act, render, screen, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { LiveStepStream } from './LiveExplainPanel'
import type { Workflow } from './workflowApi'

const getSessionMock = vi.fn()

vi.mock('../agents/sessionApi', async () => {
  const actual = await vi.importActual<typeof import('../agents/sessionApi')>('../agents/sessionApi')
  return {
    ...actual,
    getSession: (...args: unknown[]) => getSessionMock(...args),
  }
})

function createMockRealtime() {
  const listeners = new Set<(batch: EventEnvelope[]) => void>()
  const reconnected = new Set<() => void>()
  const subscribedTickets: string[] = []
  const unsubscribedTickets: string[] = []

  const realtime = {
    subscribe: (listener: (batch: EventEnvelope[]) => void) => {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    subscribeTicket: (ticketId: string) => {
      subscribedTickets.push(ticketId)
      return () => {
        unsubscribedTickets.push(ticketId)
      }
    },
    onReconnected: (listener: () => void) => {
      reconnected.add(listener)
      return () => {
        reconnected.delete(listener)
      }
    },
  } as unknown as Realtime

  return {
    realtime,
    subscribedTickets,
    unsubscribedTickets,
    push: (events: EventEnvelope[]) => {
      for (const listener of listeners) {
        listener(events)
      }
    },
    reconnect: () => {
      for (const listener of reconnected) {
        listener()
      }
    },
  }
}

function makeWorkflow(): Workflow {
  return {
    ticketId: 't1',
    projectId: 'p1',
    column: 'explain',
    substate: 'running',
    reason: null,
    detail: null,
    revision: 1,
    budget: {
      planReviewUsed: 0,
      testingUsed: 0,
      codeReviewUsed: 0,
      implementationUsed: 0,
      limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 },
    },
    workspacePath: 'C:/wt/PROJ-1',
    workspaceMode: 'worktree',
    branch: 'PROJ-1-test',
    codeProvider: 'claudeCode',
    reviewProvider: null,
    steps: [
      {
        id: 'run1',
        step: 'explain',
        attempt: 1,
        revision: 1,
        ticketVersion: 1,
        planVersion: null,
        status: 'running',
        sessionId: 'sess-1',
        note: null,
        outcomeCode: null,
        outcomeDetail: null,
        startedAt: 1000,
        endedAt: null,
        openFindings: [],
        findingResponses: [],
      },
    ],
    acceptanceCriteria: null,
    plan: null,
    reviews: [],
    tests: [],
    allowedActions: ['cancel'],
  }
}

function envelope(seq: number, type: string, data: Record<string, unknown>, sessionId?: string): EventEnvelope {
  return {
    id: `ev-${seq}`,
    type: 'SessionEvent',
    at: 1000 + seq,
    payload: { seq, type, at: 1000 + seq, data },
    ticketId: 't1',
    sessionId,
    seq,
  }
}

describe('LiveStepStream', () => {
  beforeEach(() => {
    getSessionMock.mockReset()
  })

  it('joins the ticket group, reads toolStarted.name, enforces exact sessionId, and cleans up on unmount', async () => {
    let resolveSnapshot!: (value: unknown) => void
    getSessionMock.mockImplementationOnce(
      () =>
        new Promise((resolve) => {
          resolveSnapshot = resolve
        }),
    )

    const rt = createMockRealtime()
    const { unmount } = render(<LiveStepStream ticketId="t1" workflow={makeWorkflow()} realtime={rt.realtime} />)

    expect(rt.subscribedTickets).toEqual(['t1'])

    // Events with missing or mismatched sessionId must be ignored.
    act(() => {
      rt.push([
        envelope(1, 'delta', { text: '{"summary":"Wrong missing"}' }, undefined),
        envelope(2, 'delta', { text: '{"summary":"Wrong other"}' }, 'sess-other'),
        envelope(3, 'toolStarted', { name: 'kanbanshift_get_ticket_context' }, 'sess-1'),
        envelope(4, 'delta', { text: '   ```json\n{"summary":"Streaming from linked API' }, 'sess-1'),
      ])
    })

    const log = await screen.findByRole('log', { name: 'What the agent is doing' })
    expect(log).toHaveTextContent('Uses get ticket context')
    expect(screen.getByText('Streaming from linked API')).toBeInTheDocument()
    expect(screen.queryByText(/Wrong/)).not.toBeInTheDocument()
    expect(screen.queryByText(/```json/)).not.toBeInTheDocument()
    expect(screen.queryByText(/"summary"/)).not.toBeInTheDocument()

    // An older snapshot resolving later must NOT overwrite newer live deltas.
    await act(async () => {
      resolveSnapshot({
        session: { id: 'sess-1' },
        messages: [{ id: 'm1', seq: 1, seqLast: 2, role: 'assistant', content: '{"summary":"Stale snapshot"}', status: 'partial', createdAt: 1, completedAt: null }],
        events: [
          { seq: 3, type: 'toolStarted', at: 1003, data: { name: 'kanbanshift_get_ticket_context' } },
          { seq: 4, type: 'delta', at: 1004, data: { text: '   ```json\n{"summary":"Streaming from linked API' } },
        ],
      })
    })

    expect(screen.getByText('Streaming from linked API')).toBeInTheDocument()
    expect(screen.queryByText(/Stale snapshot/)).not.toBeInTheDocument()

    // Reconnect resyncs the snapshot. Finished actions stay in the list.
    getSessionMock.mockResolvedValueOnce({
      session: { id: 'sess-1' },
      messages: [],
      events: [
        { seq: 4, type: 'delta', at: 1004, data: { text: '   ```json\n{"summary":"Streaming from linked API' } },
        { seq: 5, type: 'delta', at: 1005, data: { text: ' and OIDC details"}' } },
        { seq: 6, type: 'toolCompleted', at: 1006, data: { isError: false } },
      ],
    })

    act(() => {
      rt.reconnect()
    })

    await waitFor(() => expect(getSessionMock).toHaveBeenCalledTimes(2))
    expect(await screen.findByText('Streaming from linked API and OIDC details')).toBeInTheDocument()
    expect(log).toHaveTextContent('Uses get ticket context')

    unmount()
    expect(rt.unsubscribedTickets).toEqual(['t1'])
  })
})
