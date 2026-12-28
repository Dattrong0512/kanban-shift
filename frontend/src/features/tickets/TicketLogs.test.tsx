import { act, render, screen, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { TicketLogs } from './TicketLogs'

const getWorkflowMock = vi.fn()
const listTicketSessionsMock = vi.fn()
const listResumableSessionsMock = vi.fn()
const getSessionMock = vi.fn()

vi.mock('../workflow/workflowApi', async () => {
  const actual = await vi.importActual<typeof import('../workflow/workflowApi')>('../workflow/workflowApi')
  return {
    ...actual,
    getWorkflow: (...args: unknown[]) => getWorkflowMock(...args),
  }
})

vi.mock('../agents/sessionApi', async () => {
  const actual = await vi.importActual<typeof import('../agents/sessionApi')>('../agents/sessionApi')
  return {
    ...actual,
    listTicketSessions: (...args: unknown[]) => listTicketSessionsMock(...args),
    getSession: (...args: unknown[]) => getSessionMock(...args),
  }
})

vi.mock('../agents/terminalApi', async () => {
  const actual = await vi.importActual<typeof import('../agents/terminalApi')>('../agents/terminalApi')
  return {
    ...actual,
    listResumableSessions: (...args: unknown[]) => listResumableSessionsMock(...args),
  }
})

function createMockRealtime() {
  const listeners = new Set<(batch: EventEnvelope[]) => void>()
  const realtime = {
    subscribe: (listener: (batch: EventEnvelope[]) => void) => {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    subscribeProject: () => () => undefined,
    subscribeTicket: () => () => undefined,
    onReconnected: () => () => undefined,
  } as unknown as Realtime

  return {
    realtime,
    push: (events: EventEnvelope[]) => {
      for (const listener of listeners) {
        listener(events)
      }
    },
  }
}

describe('TicketLogs', () => {
  beforeEach(() => {
    getWorkflowMock.mockReset()
    listTicketSessionsMock.mockReset()
    listResumableSessionsMock.mockReset()
    getSessionMock.mockReset()
  })

  it('shows the recorded failure detail and attempt for Explain', async () => {
    const detail = "Explain expected 'questions' to be an array of strings."
    getWorkflowMock.mockResolvedValue({
      column: 'explain',
      substate: 'blocked',
      steps: [{
        id: 'run-2',
        step: 'explain',
        attempt: 2,
        status: 'failed',
        sessionId: null,
        outcomeCode: 'invalidStructuredOutput',
        outcomeDetail: detail,
        startedAt: 1000,
        endedAt: 2000,
      }],
      reviews: [],
    })
    listTicketSessionsMock.mockResolvedValue([])
    listResumableSessionsMock.mockResolvedValue([])

    render(<TicketLogs ticketId="t1" projectId="p1" realtime={null} terminalErrors={['The terminal could not start.']} />)

    expect(await screen.findByText(detail)).toBeInTheDocument()
    expect(screen.getByText('invalidStructuredOutput')).toBeInTheDocument()
    expect(screen.getByText(/Attempt 2/)).toBeInTheDocument()
    expect(screen.getByText('The terminal could not start.')).toBeInTheDocument()
  })

  it('streams readable Explain Summary and Open questions live inside dock Logs before completion', async () => {
    getWorkflowMock.mockResolvedValue({
      ticketId: 't1',
      projectId: 'p1',
      column: 'explain',
      substate: 'running',
      reason: null,
      detail: null,
      revision: 1,
      budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
      workspacePath: 'C:/wt/SYNTH-1',
      workspaceMode: 'worktree',
      branch: 'SYNTH-1-explain',
      codeProvider: 'claudeCode',
      reviewProvider: null,
      steps: [
        {
          id: 'run-1',
          step: 'explain',
          attempt: 1,
          revision: 1,
          ticketVersion: 1,
          planVersion: null,
          status: 'running',
          sessionId: 'sess-live-1',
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
      waiting: 'agentSlot',
      waitingDetail: 'Waiting for a free agent slot',
    })
    listTicketSessionsMock.mockResolvedValue([])
    listResumableSessionsMock.mockResolvedValue([])
    getSessionMock.mockResolvedValue({
      session: { id: 'sess-live-1' },
      messages: [],
      events: [],
    })

    const rt = createMockRealtime()
    render(<TicketLogs ticketId="t1" ticketKey="SYNTH-1" projectId="p1" realtime={rt.realtime} />)

    expect(await screen.findByText('Explain running')).toBeInTheDocument()
    expect(screen.getByText('Waiting for a free agent slot')).toBeInTheDocument()
    await waitFor(() => expect(getSessionMock).toHaveBeenCalledWith('sess-live-1'))

    act(() => {
      rt.push([
        {
          id: 'ev-1',
          type: 'SessionEvent',
          at: 1001,
          ticketId: 't1',
          sessionId: 'sess-live-1',
          seq: 1,
          payload: {
            seq: 1,
            type: 'delta',
            at: 1001,
            data: { text: '{"summary":"Synthetic checkout retry flow.","questions":["Retry on HTTP 429?"]}' },
          },
        },
      ])
    })

    expect(await screen.findByText('Synthetic checkout retry flow.')).toBeInTheDocument()
    expect(screen.getByText('Retry on HTTP 429?')).toBeInTheDocument()
  })

  it('refreshes workflow on matching SessionChanged so live Explain deltas appear after empty initial steps', async () => {
    const baseWorkflow = {
      ticketId: 't1',
      projectId: 'p1',
      column: 'explain',
      substate: 'running',
      reason: null,
      detail: null,
      revision: 1,
      budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
      workspacePath: 'C:/wt/SYNTH-2',
      workspaceMode: 'worktree',
      branch: 'SYNTH-2-explain',
      codeProvider: 'claudeCode',
      reviewProvider: null,
      acceptanceCriteria: null,
      plan: null,
      reviews: [],
      tests: [],
      allowedActions: ['cancel'],
      waiting: null,
      waitingDetail: null,
    }

    getWorkflowMock.mockResolvedValue({ ...baseWorkflow, steps: [] })
    listTicketSessionsMock.mockResolvedValue([])
    listResumableSessionsMock.mockResolvedValue([])
    getSessionMock.mockResolvedValue({
      session: { id: 'sess-race-1' },
      messages: [],
      events: [],
    })

    const rt = createMockRealtime()
    render(<TicketLogs ticketId="t1" ticketKey="SYNTH-2" projectId="p1" realtime={rt.realtime} />)

    expect(await screen.findByText('Explain running')).toBeInTheDocument()
    expect(getWorkflowMock).toHaveBeenCalledTimes(1)

    act(() => {
      rt.push([
        { id: 'ev-term', type: 'TerminalChanged', at: 1001, projectId: 'p1', ticketId: 't1', payload: {} },
        { id: 'ev-other', type: 'SessionChanged', at: 1002, projectId: 'p1', ticketId: 't2', sessionId: 'sess-other', payload: {} },
      ])
    })

    expect(getWorkflowMock).toHaveBeenCalledTimes(1)

    getWorkflowMock.mockResolvedValue({
      ...baseWorkflow,
      steps: [
        {
          id: 'run-2',
          step: 'explain',
          attempt: 1,
          revision: 1,
          ticketVersion: 1,
          planVersion: null,
          status: 'running',
          sessionId: 'sess-race-1',
          note: null,
          outcomeCode: null,
          outcomeDetail: null,
          startedAt: 1003,
          endedAt: null,
          openFindings: [],
          findingResponses: [],
        },
      ],
    })

    act(() => {
      rt.push([
        { id: 'ev-sess', type: 'SessionChanged', at: 1003, projectId: 'p1', ticketId: 't1', sessionId: 'sess-race-1', payload: {} },
      ])
    })

    await waitFor(() => {
      expect(getWorkflowMock).toHaveBeenCalledTimes(2)
      expect(getSessionMock).toHaveBeenCalledWith('sess-race-1')
    })

    act(() => {
      rt.push([
        {
          id: 'ev-delta',
          type: 'SessionEvent',
          at: 1004,
          ticketId: 't1',
          sessionId: 'sess-race-1',
          seq: 1,
          payload: {
            seq: 1,
            type: 'delta',
            at: 1004,
            data: { text: '{"summary":"Linked live explain summary.","questions":[]}' },
          },
        },
      ])
    })

    expect(await screen.findByText('Linked live explain summary.')).toBeInTheDocument()
  })
})
