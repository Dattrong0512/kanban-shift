import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { api } from '../../lib/api'
import type { TicketWorkflow } from '../workflow/useTicketWorkflow'
import type { TestResult } from '../workflow/workflowApi'
import type { FormalCheck, FormalRun, FormalVerification } from './formalApi'
import { FormalPanel } from './FormalPanel'
import { formalResult, NOT_RUN, overall, SETUP_REQUIRED, testsResult, verificationOverall } from './testLanes'
import { TestingSummary } from './TestingSummary'

vi.mock('../../lib/api', async (original) => ({
  ...(await original<typeof import('../../lib/api')>()),
  api: vi.fn(),
}))

const apiMock = vi.mocked(api)

const check = (over: Partial<FormalCheck> = {}): FormalCheck => ({
  number: 1,
  title: 'Limit',
  rule: 'An export has at most 100 rows.',
  source: 'export.ts:20',
  result: 'holds',
  counterexample: [],
  script: '(check-sat)',
  ...over,
})

const violated = check({
  number: 2,
  title: 'Export',
  criterion: 'AC-1',
  rule: 'Only a premium user can export.',
  source: 'export.ts:12',
  result: 'violated',
  counterexample: [
    { name: 'role', value: 'Default' },
    { name: 'exported', value: 'true' },
  ],
  explanation: 'A default user opens the export link directly.',
})

const run = (over: Partial<FormalRun> = {}): FormalRun => ({
  id: 'r1',
  status: 'completed',
  phase: 'solving',
  checks: [check(), violated],
  revision: 1,
  stale: false,
  startedAt: 1,
  endedAt: 2,
  ...over,
})

const state = (over: Partial<FormalVerification> = {}): FormalVerification => ({ solverFound: true, solverVersion: '5.5.0', automatic: false, run: run(), ...over })

function show(formal: FormalVerification) {
  apiMock.mockImplementation((path) => Promise.resolve(path.endsWith('/settings') ? { automatic: true } : formal) as never)
  const ticket: TicketWorkflow = {
    workflow: { workspacePath: 'C:\\work', allowedActions: ['changeCode'] } as unknown as TicketWorkflow['workflow'],
    loadError: null,
    busy: false,
    error: null,
    run: vi.fn(async (action) => {
      await action()
      return true
    }),
  }
  render(<FormalPanel projectId="p1" ticketId="t1" ticket={ticket} realtime={null} />)
}

beforeEach(() => {
  apiMock.mockReset()
})

describe('Formal verification panel', () => {
  it('shows broken rules first and sends one to the agent', async () => {
    show(state())
    const rules = within(await screen.findByRole('list', { name: 'Rules' })).getAllByRole('listitem')
    expect(within(rules[0]!).getByText('Can break')).toBeInTheDocument()
    expect(within(rules[0]!).getByText('A default user opens the export link directly.')).toBeInTheDocument()
    expect(within(rules[1]!).getByText('Holds')).toBeInTheDocument()
    expect(screen.getByText(/doesn't prove the code itself/)).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Send to agent: Export' }))
    await waitFor(() => expect(screen.getByRole('button', { name: 'Send to agent: Export' })).toBeDisabled())
    const sent = apiMock.mock.calls.find(([path]) => path.endsWith('/workflow/changeCode'))!
    expect(JSON.stringify(sent[1]?.body)).toContain('Case: role = Default, exported = true')
  })

  it('does not send a result of older code', async () => {
    show(state({ run: run({ stale: true }) }))
    expect(await screen.findByText(/The code changed after this check/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Send to agent: Export' })).toBeDisabled()
  })

  it('starts a check, tells about the download and saves the setting', async () => {
    show(state({ solverFound: false, run: null }))
    expect(await screen.findByText(/downloads Z3 5.5.0/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Check the rules' }))
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith('/api/tickets/t1/formal/run', { method: 'POST' }))
    fireEvent.click(screen.getByRole('checkbox', { name: 'Run with every Testing step of this project' }))
    await waitFor(() => expect(screen.getByRole('checkbox')).toBeChecked())
    expect(apiMock).toHaveBeenCalledWith('/api/projects/p1/formal/settings', { method: 'PUT', body: { automatic: true } })
  })

  it('displays formal verification state and waiver reason when waived', async () => {
    show(
      state({
        state: 'waived',
        waiver: { reason: 'Only styling changed.', approvedAt: 1_700_000_000_000 },
        run: null,
      }),
    )

    expect(await screen.findByText('Waived')).toBeInTheDocument()
    expect(screen.getByText('Not applicable')).toBeInTheDocument()
    expect(screen.getByText('Only styling changed.')).toBeInTheDocument()
    expect(formalResult(null, 'waived')).toMatchObject({ label: 'Waived', tone: 'success' })
  })
})

describe('Test results together', () => {
  const tests = (status: TestResult['status']) => ({ status, commands: [] }) as unknown as TestResult

  it.each([
    [run({ checks: [check()] }), '1 rule holds', 'success'],
    [run({ checks: [check(), check({ number: 2, result: 'invalid' })] }), '1 of 2 rules hold', 'warning'],
    [run({ checks: [check({ number: 2, result: 'invalid' })] }), 'Could not be checked', 'warning'],
    [run(), '1 rule can break', 'danger'],
    [run({ stale: true }), 'Out of date', 'warning'],
    [run({ checks: [] }), 'No rules to check', 'neutral'],
    [run({ status: 'failed', checks: [check()] }), 'Could not be checked', 'warning'],
  ])('never calls an incomplete check a pass', (value, label, tone) => {
    expect(formalResult(value)).toMatchObject({ label, tone })
  })

  it('computes the overall verification badge without calling inconclusive checks Passed', () => {
    const passed = testsResult(tests('passed'))
    expect(verificationOverall({ tests: NOT_RUN, formal: NOT_RUN, browser: SETUP_REQUIRED }).label).toBe('Not started')
    expect(verificationOverall({ tests: passed, formal: NOT_RUN, browser: NOT_RUN }).label).toBe('Passed')
    expect(verificationOverall({ tests: passed, formal: formalResult(run({ status: 'failed' })), browser: NOT_RUN }).label).toBe('Needs attention')
    expect(verificationOverall({ tests: passed, formal: formalResult(run()), browser: NOT_RUN }).label).toBe('Failed')
    expect(verificationOverall({ tests: testsResult(tests('running')), formal: NOT_RUN, browser: NOT_RUN }).label).toBe('Running')
  })

  it('adds the kinds up', () => {
    const passed = testsResult(tests('passed'))
    expect(overall([NOT_RUN, NOT_RUN, NOT_RUN])).toBe('Nothing has run yet.')
    expect(overall([passed, NOT_RUN, NOT_RUN])).toBe('No problem found so far. 2 not run.')
    expect(overall([passed, passed, passed])).toBe('No problem found.')
    expect(overall([passed, formalResult(run()), NOT_RUN])).toBe('1 kind of test found a problem.')
    expect(overall([passed, formalResult(run({ checks: [] })), passed])).toBe('Some results are incomplete.')
    expect(overall([testsResult(tests('running')), formalResult(run()), NOT_RUN])).toBe('Still running.')
  })

  it('renders the Verification header, overall badge and three KPI tiles', () => {
    render(
      <TestingSummary
        tests={testsResult(tests('failed'))}
        formal={NOT_RUN}
        browser={NOT_RUN}
        passedCount={4}
        failedCount={1}
        acVerified={1}
        acTotal={2}
      />,
    )
    expect(screen.getByRole('heading', { name: 'Verification' })).toBeInTheDocument()
    expect(screen.getByText('Failed', { selector: 'span' })).toBeInTheDocument()
    const totals = screen.getByLabelText('Verification totals')
    expect(totals).toHaveTextContent('Passed4Failed1AC verified1/2')
  })
})
