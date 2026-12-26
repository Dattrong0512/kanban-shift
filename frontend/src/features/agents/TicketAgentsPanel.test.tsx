import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { TeamPhaseLine } from '../workflow/TeamPhaseLine'
import type { TeamRun } from '../workflow/workflowApi'
import { TicketAgentsPanel } from './TicketAgentsPanel'
import type { TicketAgentsResponse } from './ticketAgentsApi'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

function makeRealtime() {
  const listeners = new Set<(batch: EventEnvelope[]) => void>()
  const realtime = {
    subscribeProject: () => () => undefined,
    subscribeTicket: () => () => undefined,
    subscribe(listener: (batch: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
  } as unknown as Realtime

  const emit = (event: EventEnvelope) => {
    act(() => {
      for (const listener of listeners) {
        listener([event])
      }
    })
  }

  return { realtime, emit }
}

const samplePayload: TicketAgentsResponse = {
  ticketId: 't1',
  revision: 1,
  column: 'implement',
  phase: 'workers',
  workers: { used: 2, limit: 4 },
  agents: [
    {
      id: 'split-1',
      stepRunId: 'run-impl',
      step: 'implement',
      role: 'split',
      position: 0,
      label: 'Lead',
      taskTitle: 'Divide the plan',
      taskInstructions: null,
      paths: [],
      provider: 'claudeCode',
      model: 'claude-sonnet-4-6',
      effort: 'high',
      status: 'succeeded',
      attempt: 1,
      startedAt: 1_000,
      endedAt: 16_000,
      contextTokens: 24_000,
      contextWindow: 200_000,
      contextPercent: 12,
      inputTokens: 20_000,
      outputTokens: 4_000,
      cachedTokens: 8_000,
      totalTokens: 24_000,
      estimatedCostUsd: 0.12,
      sessionId: 'sess-split',
      summary: 'Split into two tasks.',
      changedFiles: [],
      detail: null,
    },
    {
      id: 'worker-1',
      stepRunId: 'run-impl',
      step: 'implement',
      role: 'worker',
      position: 1,
      label: 'Worker 1',
      taskTitle: 'Build API handler',
      taskInstructions: 'Implement GET /agents endpoint.',
      paths: ['backend/Modules/Workflow/'],
      provider: 'codex',
      model: 'gpt-5.4',
      effort: 'medium',
      status: 'running',
      attempt: 1,
      startedAt: 20_000,
      endedAt: null,
      contextTokens: 50_000,
      contextWindow: 200_000,
      contextPercent: 25,
      inputTokens: 40_000,
      outputTokens: 10_000,
      cachedTokens: 12_000,
      totalTokens: 50_000,
      estimatedCostUsd: 0.25,
      sessionId: 'sess-w1',
      summary: 'Added endpoint and DTOs.',
      changedFiles: ['backend/Modules/Workflow/TicketAgentsQuery.cs'],
      detail: null,
    },
    {
      id: 'clarify-1',
      stepRunId: 'run-impl',
      step: 'implement',
      role: 'clarify',
      position: 1,
      label: 'Lead',
      taskTitle: 'Asked the Lead: Which field name should we use?',
      taskInstructions: null,
      paths: [],
      provider: 'claudeCode',
      model: 'claude-sonnet-4-6',
      effort: 'high',
      status: 'succeeded',
      attempt: 1,
      startedAt: 25_000,
      endedAt: 30_000,
      contextTokens: null,
      contextWindow: null,
      contextPercent: null,
      inputTokens: 2_000,
      outputTokens: 500,
      cachedTokens: 0,
      totalTokens: 2_500,
      estimatedCostUsd: 0.01,
      sessionId: 'sess-clarify',
      summary: 'Use userEmail.',
      changedFiles: [],
      detail: null,
    },
    {
      id: 'worker-2-fail',
      stepRunId: 'run-impl',
      step: 'implement',
      role: 'worker',
      position: 2,
      label: 'Worker 2',
      taskTitle: 'Build UI tree',
      taskInstructions: 'Render the agents tree.',
      paths: ['frontend/src/features/agents/'],
      provider: 'codex',
      model: 'custom-unpriced',
      effort: 'xhigh',
      status: 'failed',
      attempt: 1,
      startedAt: 20_000,
      endedAt: 40_000,
      contextTokens: null,
      contextWindow: null,
      contextPercent: null,
      inputTokens: 5_000,
      outputTokens: 1_000,
      cachedTokens: 0,
      totalTokens: 6_000,
      estimatedCostUsd: null,
      sessionId: 'sess-w2',
      summary: null,
      changedFiles: [],
      detail: 'Process exited with code 1.',
    },
  ],
  totals: {
    sessions: 4,
    inputTokens: 67_000,
    outputTokens: 15_500,
    cachedTokens: 20_000,
    totalTokens: 82_500,
    estimatedCostUsd: 0.38,
  },
  switches: [
    {
      id: 'sw-1',
      from: { provider: 'claudeCode', model: 'claude-sonnet-4-6', effort: 'high' },
      to: { provider: 'codex', model: 'gpt-5.4', effort: 'medium' },
      status: 'failed',
      detail: 'The new model timed out.',
      createdAt: 10_000,
      settledAt: 12_000,
      usageBefore: { sessions: 1, inputTokens: 10_000, outputTokens: 2_000, cachedTokens: 0, totalTokens: 12_000, estimatedCostUsd: 0.05 },
      usageAfter: { sessions: 1, inputTokens: 1_000, outputTokens: 200, cachedTokens: 0, totalTokens: 1_200, estimatedCostUsd: null },
    },
  ],
}

describe('TicketAgentsPanel', () => {
  it('shows loading, error with retry, and empty states', async () => {
    let fail = true
    vi.stubGlobal(
      'fetch',
      vi.fn(() => {
        if (fail) {
          return Promise.resolve(json({ error: 'Server unreachable' }, 500))
        }

        return Promise.resolve(
          json({
            ticketId: 't1',
            revision: 1,
            column: 'backlog',
            phase: null,
            workers: { used: 0, limit: 0 },
            agents: [],
            totals: { sessions: 0, inputTokens: 0, outputTokens: 0, cachedTokens: 0, totalTokens: 0, estimatedCostUsd: null },
            switches: [],
          }),
        )
      }),
    )

    render(<TicketAgentsPanel projectId="p1" ticketId="t1" realtime={null} />)
    expect(screen.getByRole('status')).toHaveTextContent('Loading agents')

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Server unreachable')

    fail = false
    fireEvent.click(within(alert).getByRole('button', { name: 'Try again' }))
    expect(await screen.findByText('No agents have run in this revision yet')).toBeInTheDocument()
  })

  it('renders Lead -> workers tree, clarifications, failed attempts, details with live log, model history, and totals', async () => {
    const { realtime, emit } = makeRealtime()
    let currentPayload = samplePayload

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/tickets/t1/agents') {
          return Promise.resolve(json(currentPayload))
        }

        if (url === '/api/sessions/sess-w1') {
          return Promise.resolve(
            json({
              session: { id: 'sess-w1', status: 'running' },
              messages: [],
              events: [
                { seq: 1, type: 'started', at: 20_500, data: { model: 'gpt-5.4' } },
                { seq: 2, type: 'toolStarted', at: 21_000, data: { callId: 'c1', name: 'Read', actionType: { kind: 'fileRead', path: 'src/app.ts' } } },
              ],
            }),
          )
        }

        return Promise.resolve(json({}))
      }),
    )

    render(<TicketAgentsPanel projectId="p1" ticketId="t1" realtime={realtime} />)

    const implRegion = await screen.findByRole('region', { name: 'Implement' })
    expect(within(implRegion).getByText('Divide the plan')).toBeInTheDocument()
    expect(within(implRegion).getByText('Build API handler')).toBeInTheDocument()
    expect(within(implRegion).getByText('Asked the Lead: Which field name should we use?')).toBeInTheDocument()
    expect(within(implRegion).getByText('Process exited with code 1.')).toBeInTheDocument()
    expect(within(implRegion).getByText('25%')).toBeInTheDocument()

    // Model history section with before/after usage and failure reason.
    const history = screen.getByRole('region', { name: 'Model history' })
    expect(within(history).getByText('The new model timed out.')).toBeInTheDocument()
    expect(within(history).getByText('Before: 12.0k tok · $0.05')).toBeInTheDocument()
    expect(within(history).getByText('After: 1.2k tok')).toBeInTheDocument()

    // Totals footer keeps "Estimated API cost" name and workers count.
    const totals = screen.getByRole('contentinfo', { name: 'Agent totals' })
    expect(totals).toHaveTextContent('Workers 2/4')
    expect(totals).toHaveTextContent('Estimated API cost')
    expect(totals).toHaveTextContent('$0.38')

    // Choosing Worker 1 opens details with task, paths, summary, changed files and streaming live log.
    fireEvent.click(within(implRegion).getByRole('button', { name: /Worker 1/ }))
    const details = await screen.findByRole('region', { name: 'Details for Worker 1' })
    expect(within(details).getByText('Implement GET /agents endpoint.')).toBeInTheDocument()
    expect(within(details).getByText('backend/Modules/Workflow/')).toBeInTheDocument()
    expect(within(details).getByText('Added endpoint and DTOs.')).toBeInTheDocument()
    expect(within(details).getByText('backend/Modules/Workflow/TicketAgentsQuery.cs')).toBeInTheDocument()
    expect(await within(details).findByText(/src\/app\.ts/)).toBeInTheDocument()

    // Live SignalR SessionEvent streams new activity into the log.
    emit({
      id: 'ev-1',
      type: 'SessionEvent',
      at: 22_000,
      projectId: 'p1',
      ticketId: 't1',
      sessionId: 'sess-w1',
      payload: {
        seq: 3,
        type: 'toolStarted',
        at: 22_000,
        data: { callId: 'c2', name: 'Edit', actionType: { kind: 'fileEdit', path: 'src/done.ts' } },
      },
    })
    expect(await within(details).findByText(/src\/done\.ts/)).toBeInTheDocument()

    // WorkflowChanged triggers a fresh fetch without polling.
    currentPayload = {
      ...samplePayload,
      workers: { used: 3, limit: 4 },
    }
    emit({
      id: 'ev-2',
      type: 'WorkflowChanged',
      at: 23_000,
      projectId: 'p1',
      ticketId: 't1',
      payload: {},
    })
    await waitFor(() => expect(screen.getByRole('contentinfo', { name: 'Agent totals' })).toHaveTextContent('Workers 3/4'))
  })
})

describe('TeamPhaseLine', () => {
  const makeRun = (phase: TeamRun['phase'], agents: TeamRun['agents'] = []): TeamRun => ({
    stepRunId: 'r1',
    step: phase === 'review' || phase === 'combine' ? 'codeReview' : 'implement',
    phase,
    agents,
    conflicts: [],
    maxWorkers: 4,
    note: null,
  })

  it.each([
    ['split', 'Dividing the work'],
    ['integrate', 'Merging'],
    ['finish', 'Finishing'],
    ['review', 'Reviewing'],
    ['combine', 'Combining'],
  ] as const)('formats %s phase in plain words', (phase, expected) => {
    render(<TeamPhaseLine teamRun={makeRun(phase)} running />)
    expect(screen.getByRole('status', { name: 'Agent team status' })).toHaveTextContent(expected)
    expect(screen.getByText('Workers 0/4')).toBeInTheDocument()
  })

  it('formats active worker count and limit', () => {
    const teamRun = makeRun('workers', [
      { id: 'w1', role: 'worker', position: 1, attempt: 1, label: 'Worker 1', agent: { provider: 'claudeCode' }, status: 'running', sessionId: 's1', title: 'Part 1', summary: null, detail: null, startedAt: 1, endedAt: null },
      { id: 'w2', role: 'worker', position: 2, attempt: 1, label: 'Worker 2', agent: { provider: 'codex' }, status: 'running', sessionId: 's2', title: 'Part 2', summary: null, detail: null, startedAt: 1, endedAt: null },
      { id: 'w3', role: 'worker', position: 3, attempt: 1, label: 'Worker 3', agent: { provider: 'claudeCode' }, status: 'succeeded', sessionId: 's3', title: 'Part 3', summary: null, detail: null, startedAt: 1, endedAt: 2 },
    ])
    render(<TeamPhaseLine teamRun={teamRun} running />)
    expect(screen.getByText('2 of 3 workers running')).toBeInTheDocument()
    expect(screen.getByText('Workers 3/4')).toBeInTheDocument()
  })
})
