import { drawnLines } from '../../test/diffText'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AcceptanceState, StepRun, TestCase, TestChanges, TestResult, Workflow } from '../workflow/workflowApi'
import { criterionKey } from './acceptanceModel'
import { TestWorkspace } from './TestWorkspace'

const testCase = (over: Partial<TestCase> = {}): TestCase => ({
  id: 'c1',
  key: 'login.spec.ts > AC-1 signs in',
  title: 'AC-1 signs in',
  suite: null,
  file: 'tests/login.spec.ts',
  line: 12,
  browser: null,
  status: 'failed',
  regression: false,
  durationMs: 5,
  retries: 0,
  expected: null,
  actual: null,
  error: 'expected 1, got 2',
  steps: [],
  criterionIds: ['AC-1'],
  commandName: 'unit',
  ...over,
})

const testRun = (over: Partial<TestResult> = {}): TestResult => ({
  id: 'r1',
  revision: 1,
  status: 'failed',
  detail: null,
  fingerprintStart: 'tree1',
  fingerprintEnd: 'tree1',
  startedAt: 100,
  endedAt: 200,
  commands: [{ name: 'unit', command: 'npm test', required: true, exitCode: 1, timedOut: false, durationMs: 5, output: '' }],
  cases: [testCase()],
  ...over,
})

const step = (over: Partial<StepRun> = {}): StepRun => ({
  id: 's1',
  step: 'testing',
  attempt: 1,
  revision: 1,
  ticketVersion: 1,
  planVersion: null,
  status: 'running',
  sessionId: null,
  note: null,
  outcomeCode: null,
  outcomeDetail: null,
  startedAt: 100,
  endedAt: null,
  openFindings: [],
  findingResponses: [],
  ...over,
})

const workflow = (over: Partial<Workflow> = {}): Workflow => ({
  ticketId: 't1',
  projectId: 'p1',
  column: 'testing',
  substate: 'awaitingUser',
  reason: 'testCauseUnknown',
  detail: 'The AI could not tell.',
  revision: 1,
  budget: { planReviewUsed: 0, testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 } },
  workspacePath: 'C:/wt/PROJ-1',
  workspaceMode: 'worktree',
  branch: 'PROJ-1',
  codeProvider: 'claudeCode',
  reviewProvider: null,
  steps: [],
  acceptanceCriteria: null,
  plan: null,
  reviews: [],
  tests: [testRun()],
  allowedActions: ['runTests', 'fixTests'],
  ...over,
})

const changes = (over: Partial<TestChanges> = {}): TestChanges => ({
  status: 'needsApproval',
  baseSha: 'abc',
  hash: 'hash1',
  files: [
    {
      path: 'tests/login.spec.ts',
      oldPath: null,
      status: 'modified',
      patch: 'diff --git a/tests/login.spec.ts b/tests/login.spec.ts\n@@ -1 +1 @@\n-expect(total).toBe(1)\n+expect(total).toBeDefined()\n',
    },
  ],
  approvedSource: null,
  ...over,
})

interface Stub {
  workflow: Workflow
  changes?: TestChanges
  acceptance?: AcceptanceState
  /** Status and body for the first request that changes something. */
  refuse?: { status: number; body: unknown }
}

function renderTab(stub: Stub) {
  const sent: { method: string; url: string; body: unknown }[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
      const method = (init?.method ?? 'GET').toUpperCase()

      if (method !== 'GET') {
        sent.push({ method, url: url.replace('/api/tickets/t1/workflow/', ''), body: JSON.parse(String(init?.body ?? '{}')) })

        if (stub.refuse) {
          return Promise.resolve(Response.json(stub.refuse.body, { status: stub.refuse.status }))
        }
      }

      if (url.includes('/acceptance')) {
        return Promise.resolve(Response.json(stub.acceptance ?? { fingerprint: 'tree1', ticketVersion: 1, confirmations: [] }))
      }

      if (url.endsWith('/test-changes')) {
        return Promise.resolve(Response.json(stub.changes ?? changes({ status: 'clean', hash: null, files: [] })))
      }

      if (url.endsWith('/formal')) {
        return Promise.resolve(Response.json({ solverFound: false, solverVersion: '5.5.0', automatic: false, run: null }))
      }

      if (url.endsWith('/qa')) {
        return Promise.resolve(Response.json({ setup: { cliFound: false, cliVersion: null, installCommand: 'npm i', browser: null, providers: [] }, settings: null, run: null }))
      }

      const test = stub.workflow.tests.flatMap((run) => run.cases ?? []).find((c) => url.endsWith(`/test-cases/${c.id}`))

      if (test) {
        return Promise.resolve(Response.json({ case: test, evidence: [], history: [] }))
      }

      return Promise.resolve(Response.json(stub.workflow))
    }),
  )
  render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)
  return sent
}

const button = (name: string) => screen.findByRole('button', { name })
/** The report below the card has some of the same buttons. */
const decision = async (name: string) => within(await screen.findByRole('region', { name: 'Failed tests' })).getByRole('button', { name })

describe('Test triage panel', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('counts the automatic fix rounds', async () => {
    renderTab({
      workflow: workflow({
        column: 'implement',
        substate: 'running',
        reason: null,
        allowedActions: ['cancel'],
        budget: { ...workflow().budget, testingUsed: 1 },
        steps: [step({ step: 'implement', startedAt: 210 })],
      }),
    })
    expect(await screen.findByText('Fixing with AI (1/3)')).toBeInTheDocument()
  })

  it('says that the AI looks for the cause', async () => {
    const running = workflow({ substate: 'running', reason: null, allowedActions: ['cancel'], steps: [step({ startedAt: 90 })] })
    renderTab({ workflow: running })
    expect(await screen.findByText('Finding out why the tests failed')).toBeInTheDocument()
  })

  it('shows nothing about the old failure while a new run starts', async () => {
    renderTab({
      workflow: workflow({
        substate: 'running',
        reason: null,
        allowedActions: ['cancel'],
        steps: [step({ startedAt: 300 })],
        acceptanceCriteria: { ticketVersion: 1, source: 'jira', status: 'confirmed', items: [{ key: 'AC-1', text: 'Sign in works' }] },
      }),
    })
    await screen.findByRole('region', { name: 'Acceptance criteria' })
    expect(screen.queryByText('Finding out why the tests failed')).not.toBeInTheDocument()
  })

  it('lets the user approve the update of an outdated test, or fix the code instead', async () => {
    const failed = testRun({ cases: [testCase({ cause: 'testOutdated', causeDetail: 'The plan changes the total.', causeSource: 'agent' })] })
    const sent = renderTab({ workflow: workflow({ reason: 'testOutdated', detail: 'The plan changes the total.', tests: [failed] }) })
    const card = await screen.findByRole('region', { name: 'Failed tests' })
    expect(within(card).getByText('The plan changes the total.')).toBeInTheDocument()
    expect(within(card).getByText('found by AI')).toBeInTheDocument()

    fireEvent.click(await button('Approve'))
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: 'test-decision', body: { action: 'updateTest', resultId: 'r1' } }]))
    fireEvent.click(await button('Fix code instead'))
    await waitFor(() => expect(sent.at(-1)?.body).toEqual({ action: 'fixCode', resultId: 'r1' }))
  })

  it('shows how to repair the environment and runs the tests again without an AI fix', async () => {
    const detail = 'The browser for Playwright is not installed. Run `npx playwright install` in the project. Then run the tests again.'
    const sent = renderTab({
      workflow: workflow({ substate: 'blocked', reason: 'testEnvironment', detail, allowedActions: ['retry', 'fixTests'] }),
    })
    expect((await screen.findAllByText('npx playwright install'))[0]?.tagName).toBe('CODE')
    expect(screen.queryByRole('button', { name: 'Fix with AI' })).not.toBeInTheDocument()

    fireEvent.click(await decision('Run again'))
    await waitFor(() => expect(sent.map((s) => s.url)).toEqual(['retry']))
  })

  it('offers three ways on when the cause is unclear and takes a cause from the user', async () => {
    const sent = renderTab({ workflow: workflow() })
    await decision('Fix with AI')
    await decision('Update test')
    await decision('Run again')

    fireEvent.change(screen.getByRole('combobox', { name: 'Cause of AC-1 signs in' }), { target: { value: 'testOutdated' } })
    await waitFor(() =>
      expect(sent).toEqual([{ method: 'PUT', url: 'test-cause', body: { resultId: 'r1', caseId: 'c1', cause: 'testOutdated' } }]),
    )
  })

  it('names a command that left no single tests and leaves out optional commands', async () => {
    const failed = testRun({
      cases: [],
      commands: [
        { name: 'build', command: 'dotnet build', required: true, exitCode: 1, timedOut: false, durationMs: 5, output: '', cause: 'codeBug', causeSource: 'rule' },
        { name: 'lint', command: 'npm run lint', required: false, exitCode: 1, timedOut: false, durationMs: 5, output: '' },
      ],
    })
    const sent = renderTab({ workflow: workflow({ reason: 'testsFailed', tests: [failed] }) })
    fireEvent.change(await screen.findByRole('combobox', { name: 'Cause of build' }), { target: { value: 'environment' } })
    await waitFor(() => expect(sent[0]?.body).toEqual({ resultId: 'r1', commandName: 'build', cause: 'environment' }))
    expect(screen.queryByRole('combobox', { name: 'Cause of lint' })).not.toBeInTheDocument()
  })

  it('shows why a decision was refused', async () => {
    renderTab({ workflow: workflow(), refuse: { status: 409, body: { code: 'stale_test_run', error: 'A newer test run is available.' } } })
    fireEvent.click(await decision('Fix with AI'))
    expect(await screen.findByRole('alert')).toHaveTextContent('A newer test run is available.')
  })

  it('warns about a flaky test without asking for a decision', async () => {
    renderTab({
      workflow: workflow({
        column: 'codeReview',
        substate: 'idle',
        reason: null,
        tests: [testRun({ status: 'passed', cases: [testCase({ status: 'flaky', title: 'loads the list' })] })],
      }),
    })
    const warning = await screen.findByRole('region', { name: 'Flaky tests' })
    expect(within(warning).getByText('Warning: 1 flaky test passed only after a retry')).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Failed tests' })).not.toBeInTheDocument()
  })
})

describe('Test protection', () => {
  const waiting = () => workflow({ reason: 'testProtection', detail: null, allowedActions: ['approveTestChanges', 'fixTests'], tests: [] })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows the changes and approves exactly those', async () => {
    const sent = renderTab({ workflow: waiting(), changes: changes() })
    expect((await drawnLines()).map((line) => line.text).join()).toContain('toBeDefined')
    fireEvent.click(await button('Approve'))
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: 'test-changes/approve', body: { hash: 'hash1' } }]))
  })

  it('sends the changes back to the AI', async () => {
    const sent = renderTab({ workflow: waiting(), changes: changes() })
    fireEvent.click(await button('Let AI fix it'))
    await waitFor(() => expect(sent).toEqual([{ method: 'POST', url: 'test-changes/reject', body: { hash: 'hash1' } }]))
  })

  it('never calls an unknown start safe', async () => {
    renderTab({ workflow: waiting(), changes: changes({ status: 'unknown', baseSha: null, hash: 'unknown:tree1', files: [] }) })
    expect(await screen.findByText(/cannot tell whether existing tests changed/)).toBeInTheDocument()
    await button('Approve')
    expect(screen.queryByRole('button', { name: 'Let AI fix it' })).not.toBeInTheDocument()
  })

  it('reads the changes again when the approval is refused', async () => {
    renderTab({ workflow: waiting(), changes: changes(), refuse: { status: 409, body: { code: 'test_changes_changed', error: 'The tests changed.' } } })
    fireEvent.click(await button('Approve'))
    expect(await screen.findByRole('alert')).toHaveTextContent('The tests changed.')
    await waitFor(() => {
      const reads = vi.mocked(fetch).mock.calls.filter(([url, init]) => String(url).endsWith('/test-changes') && !init?.body)
      expect(reads.length).toBeGreaterThan(1)
    })
  })

  it('keeps the final diff of an approved test update visible', async () => {
    renderTab({
      workflow: workflow({ column: 'done', substate: 'idle', reason: null, tests: [testRun({ status: 'passed', cases: [] })], allowedActions: [] }),
      changes: changes({ status: 'approved', approvedSource: 'testUpdate' }),
    })
    fireEvent.click(await screen.findByRole('button', { name: /Changes to existing tests/ }))
    expect(screen.getByText('AI updated these tests after you approved the update.')).toBeInTheDocument()
    expect((await drawnLines()).map((line) => line.text).join()).toContain('toBeDefined')
  })
})

describe('Acceptance panel', () => {
  const criteria = (over: Partial<Workflow> = {}) =>
    workflow({
      column: 'done',
      substate: 'idle',
      reason: null,
      allowedActions: [],
      acceptanceCriteria: {
        ticketVersion: 1,
        source: 'jira',
        status: 'confirmed',
        items: [
          { key: 'AC-1', text: 'Sign in works' },
          { key: 'AC-2', text: 'The layout looks right' },
        ],
      },
      plan: {
        id: 'pl1',
        version: 1,
        ticketVersion: 1,
        markdown: '',
        acMapping: [{ criterionId: 'AC-1', approach: 'Add the sign-in form' }],
        hash: 'h',
        status: 'approved',
        createdBy: 'agent',
        createdAt: 1,
        approvedAt: 2,
      },
      tests: [testRun({ status: 'passed', cases: [testCase({ status: 'passed', criterionIds: ['AC-01'] })] })],
      ...over,
    })
  const row = async (id: string) => {
    const panel = await screen.findByRole('region', { name: 'Acceptance criteria' })
    return within(panel).getByText(id).closest('li') as HTMLElement
  }

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('reads one criterion from every common spelling', () => {
    expect(['AC-3', 'AC-03', 'ac3', 'AC 3', 'ac_003'].map(criterionKey)).toEqual(Array(5).fill('AC-3'))
    expect(criterionKey('AC-30')).toBe('AC-30')
  })

  it('shows tests and plan of a criterion, and marks the rest for a check by hand', async () => {
    renderTab({ workflow: criteria() })
    const first = await row('AC-1')
    expect(within(first).getByText('Tests passed')).toBeInTheDocument()
    fireEvent.click(within(first).getByRole('button', { name: 'Details of AC-1' }))
    expect(within(first).getByText('Add the sign-in form')).toBeInTheDocument()
    expect(within(first).getByText('AC-1 signs in')).toBeInTheDocument()
    expect(within(await row('AC-2')).getByText('Check by hand')).toBeInTheDocument()
    expect(screen.getByText(/1 criterion has no passing test and no check from you/)).toBeInTheDocument()
  })

  it('does not count a passed test of older code', async () => {
    renderTab({ workflow: criteria(), acceptance: { fingerprint: 'tree2', ticketVersion: 1, confirmations: [] } })
    await waitFor(async () => expect(within(await row('AC-1')).getByText('Tests out of date')).toBeInTheDocument())
  })

  it('binds the confirmation to the code and ticket version that the user saw', async () => {
    const sent = renderTab({ workflow: criteria() })
    const box = await screen.findByRole('checkbox', { name: 'AC-2 works, checked by me' })
    await waitFor(() => expect(box).toBeEnabled())
    fireEvent.click(box)
    await waitFor(() =>
      expect(sent).toEqual([{ method: 'PUT', url: 'acceptance/AC-2', body: { confirmed: true, fingerprint: 'tree1', ticketVersion: 1 } }]),
    )
  })

  it('says when a confirmation is out of date', async () => {
    renderTab({
      workflow: criteria(),
      acceptance: { fingerprint: 'tree1', ticketVersion: 1, confirmations: [{ criterionId: 'AC-2', ticketVersion: 1, confirmedAt: 1, current: false }] },
    })
    expect(await screen.findByText(/changed after you checked this/)).toBeInTheDocument()
    expect(screen.getByRole('checkbox', { name: 'AC-2 works, checked by me' })).not.toBeChecked()
  })
})
