import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { TicketWorkflow } from '../workflow/useTicketWorkflow'
import type { TestCase, TestResult, Workflow } from '../workflow/workflowApi'
import { TestReport } from './TestReport'
import type { TestCaseDetail } from './testReportApi'

const testCase = (id: string, status: TestCase['status'], over: Partial<TestCase> = {}): TestCase => ({
  id,
  key: id,
  title: `test ${id}`,
  suite: 'checkout',
  file: 'tests/shop.spec.ts',
  line: 11,
  browser: 'Chromium',
  status,
  regression: false,
  durationMs: 1200,
  retries: 0,
  expected: null,
  actual: null,
  error: null,
  steps: [],
  criterionIds: [],
  commandName: 'e2e',
  ...over,
})

const run = (id: string, number: number, cases: TestCase[], over: Partial<TestResult> = {}): TestResult => {
  const count = (status: TestCase['status']) => cases.filter((c) => c.status === status).length
  return {
    id,
    revision: 1,
    status: count('failed') > 0 ? 'failed' : 'passed',
    detail: null,
    fingerprintStart: 'f',
    fingerprintEnd: 'f',
    startedAt: 1_000,
    endedAt: 33_000,
    runNumber: number,
    cases,
    evidence: [],
    commands: [
      {
        name: 'e2e',
        command: 'npx playwright test',
        required: true,
        exitCode: count('failed') > 0 ? 1 : 0,
        timedOut: false,
        durationMs: 32_000,
        output: 'log text',
        tests: {
          passed: count('passed'),
          failed: count('failed'),
          flaky: count('flaky'),
          skipped: count('skipped'),
          stored: cases.length,
          browsers: ['Chromium'],
          notes: [],
        },
      },
    ],
    ...over,
  }
}

const failing = testCase('f1', 'failed', { regression: true, expected: '"Cart"', actual: '"Shop"', error: 'expect failed', criterionIds: ['AC-2'] })
const cases = [failing, testCase('k1', 'flaky', { retries: 1 }), testCase('p1', 'passed'), testCase('s1', 'skipped')]

const evidence = (id: string, kind: 'screenshot' | 'video' | 'trace' | 'other', label: string, contentType: string, deletedAt: number | null = null) => ({
  id,
  testCaseId: 'f1',
  kind,
  label,
  contentType,
  sizeBytes: 2048,
  deletedAt,
})

const detailOf = (test: TestCase): TestCaseDetail => ({
  case: test,
  evidence: [
    evidence('e2', 'screenshot', 'Screenshot', 'image/png'),
    evidence('e1', 'screenshot', 'Before', 'image/png'),
    evidence('e3', 'video', 'Video', 'video/webm'),
    evidence('e4', 'trace', 'Trace', 'application/zip'),
    evidence('e5', 'screenshot', 'Old picture', 'image/png', 5),
  ],
  history: [
    { caseId: test.id, resultId: 'r5', runNumber: 5, status: test.status, durationMs: 1200, startedAt: 1_000 },
    { caseId: 'h4', resultId: 'r4', runNumber: 4, status: 'passed', durationMs: 900, startedAt: 500 },
  ],
})

function stubApi(handler: (path: string) => unknown = () => undefined) {
  const requests: string[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string) => {
      requests.push(input)
      const custom = handler(input)

      if (custom !== undefined) {
        return Promise.resolve(Response.json(custom))
      }

      const id = /test-cases\/([^/]+)$/.exec(input)?.[1]
      const known = cases.find((c) => c.id === id)
      return Promise.resolve(known ? Response.json(detailOf(known)) : Response.json({ error: 'Not found.' }, { status: 404 }))
    }),
  )
  return requests
}

function ticketOf(tests: TestResult[], over: Partial<Workflow> = {}): TicketWorkflow & { run: ReturnType<typeof vi.fn> } {
  const workflow = {
    ticketId: 't1',
    projectId: 'p1',
    column: 'testing',
    substate: 'awaitingUser',
    acceptanceCriteria: { ticketVersion: 1, source: 'jira', status: 'confirmed', items: [{ key: 'AC-2', text: 'Show the cart' }] },
    allowedActions: ['runTests'],
    tests,
    reviews: [],
    ...over,
  } as unknown as Workflow
  return { workflow, loadError: null, busy: false, error: null, run: vi.fn(() => Promise.resolve(true)) }
}

const report = (ticket: TicketWorkflow) => <TestReport projectId="p1" ticketId="t1" ticket={ticket} />
const rowTitles = () => screen.getAllByRole('rowheader').map((r) => r.textContent)

afterEach(() => vi.unstubAllGlobals())

describe('TestReport', () => {
  it('shows the run, the totals and the first failure with its explanation', async () => {
    stubApi()
    render(report(ticketOf([run('r5', 5, cases)])))

    expect(screen.getByRole('heading', { name: 'Run #5 · 4 tests · 32s · Chromium' })).toBeInTheDocument()
    const totals = screen.getByLabelText('Totals')
    expect(totals).toHaveTextContent('Passed1Failed1Flaky1Skipped1')
    expect(rowTitles()[0]).toContain('test f1')

    expect(await screen.findByText('Regression · Previously passed in Run #4')).toBeInTheDocument()
    expect(screen.getByText('tests/shop.spec.ts:11')).toBeInTheDocument()
    expect(screen.getByText('AC-2: Show the cart')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Hide test f1' })).toHaveAttribute('aria-expanded', 'true')
    // The difference is readable without colors.
    expect(screen.getByText('expected:', { exact: false, selector: '.sr-only' }).parentElement).toHaveTextContent('"Cart"')
    expect(screen.getByText('actual:', { exact: false, selector: '.sr-only' }).parentElement).toHaveTextContent('"Shop"')
  })

  it('shows evidence with Before first and marks a deleted file', async () => {
    stubApi()
    render(report(ticketOf([run('r5', 5, cases)])))

    const pictures = await screen.findByRole('list', { name: 'Screenshots' })
    expect(within(pictures).getAllByRole('img').map((img) => img.getAttribute('alt'))).toEqual(['Before', 'Screenshot'])
    expect(within(pictures).getByText('Old picture: Evidence deleted')).toBeInTheDocument()
    expect(screen.getByLabelText('Video')).toHaveAttribute('src', '/api/tickets/t1/workflow/evidence/e3')
    expect(screen.getByRole('link', { name: /Trace/ })).toHaveAttribute('href', '/api/tickets/t1/workflow/evidence/e4?download=true')
    expect(screen.getByText(/Console and network messages are in the trace/)).toBeInTheDocument()

    fireEvent.error(within(pictures).getByAltText('Screenshot'))
    expect(within(pictures).getByText('Screenshot: the picture could not be loaded.')).toBeInTheDocument()
  })

  it('filters by result and never counts a flaky test as passed', async () => {
    stubApi()
    render(report(ticketOf([run('r5', 5, cases)])))
    await screen.findByText(/Previously passed/)

    fireEvent.click(screen.getByRole('tab', { name: /Passed/ }))
    expect(rowTitles()).toHaveLength(1)
    expect(rowTitles()[0]).toContain('test p1')

    fireEvent.click(screen.getByRole('tab', { name: /Failed/ }))
    expect(rowTitles()).toHaveLength(1)
    expect(rowTitles()[0]).toContain('test f1')
  })

  it('says so when a passed run had flaky tests', () => {
    stubApi()
    render(report(ticketOf([run('r1', 1, [testCase('k1', 'flaky', { retries: 1 }), testCase('p1', 'passed')])])))
    expect(screen.getByText('Passed with 1 flaky')).toBeInTheDocument()
    // Nothing failed, so nothing is open.
    expect(screen.queryByRole('button', { expanded: true, name: /^Hide/ })).not.toBeInTheDocument()
  })

  it('offers Fix with AI only on a failed test that waits for the user', async () => {
    stubApi()
    const waiting = ticketOf([run('r5', 5, cases)], { reason: 'testCauseUnknown', allowedActions: ['runTests', 'fixTests'] })
    const view = render(report(waiting))
    fireEvent.click(await screen.findByRole('button', { name: 'Fix with AI' }))
    expect(waiting.run).toHaveBeenCalledOnce()

    fireEvent.click(screen.getByRole('button', { name: 'View test k1' }))
    await screen.findByText(/This is not a clean pass/)
    expect(screen.queryByRole('button', { name: 'Fix with AI' })).not.toBeInTheDocument()

    // The AI already works on it, so there is nothing to start.
    view.rerender(report(ticketOf([run('r5', 5, cases)], { allowedActions: ['cancel'] })))
    fireEvent.click(screen.getByRole('button', { name: 'View test f1' }))
    await screen.findByText(/Previously passed/)
    expect(screen.queryByRole('button', { name: 'Fix with AI' })).not.toBeInTheDocument()
  })

  it('opens an older run from the history and loads its tests only then', async () => {
    const requests = stubApi((path) => (path.endsWith('/tests/r4/cases') ? [testCase('old', 'passed')] : undefined))
    const older = { ...run('r4', 4, [testCase('old', 'passed')]), cases: [] }
    render(report(ticketOf([run('r5', 5, cases), older])))
    await screen.findByText(/Previously passed/)
    expect(requests.some((r) => r.includes('/tests/'))).toBe(false)

    fireEvent.click(screen.getByRole('tab', { name: 'History' }))
    fireEvent.click(within(screen.getByRole('list', { name: 'Test runs' })).getByRole('button', { name: /Run #4/ }))
    expect(await screen.findByText('test old')).toBeInTheDocument()
    expect(screen.getByRole('heading', { name: /^Run #4/ })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Show the latest run' }))
    expect(screen.getByRole('heading', { name: /^Run #5/ })).toBeInTheDocument()
  })

  it('keeps a large run small on the screen and says what was left out', async () => {
    const all = Array.from({ length: 1_000 }, (_, i) => testCase(`c${i}`, 'passed'))
    const large = run('r5', 5, all)
    large.cases = all.slice(0, 200)
    large.commands[0]!.tests!.passed = 6_000
    large.commands[0]!.tests!.notes = ['Only 5000 of 6000 tests are stored, failed tests first.']
    stubApi((path) => (path.endsWith('/tests/r5/cases') ? all : undefined))
    render(report(ticketOf([large])))

    expect(screen.getByRole('heading', { name: /6000 tests/ })).toBeInTheDocument()
    expect(within(screen.getByRole('list', { name: 'Notes' })).getByText(/Only 5000 of 6000/)).toBeInTheDocument()
    expect(rowTitles()).toHaveLength(100)
    fireEvent.click(await screen.findByRole('button', { name: 'Show 100 more (900 left)' }))
    expect(rowTitles()).toHaveLength(200)
  })

  it('shows the command and its log when there are no single tests', () => {
    stubApi()
    const plain = run('r1', 1, [])
    plain.commands[0]!.tests = null
    render(report(ticketOf([plain])))
    expect(screen.getByText(/This run has no single tests/)).toBeInTheDocument()
    expect(screen.getByText('npx playwright test')).toBeInTheDocument()
    expect(screen.getByText('log text')).toBeInTheDocument()
  })

  it('runs the tests again only when the server allows it', async () => {
    stubApi()
    const allowed = ticketOf([run('r5', 5, cases)])
    const { unmount } = render(report(allowed))
    await screen.findByText(/Previously passed/)
    fireEvent.click(screen.getAllByRole('button', { name: 'Run again' })[0]!)
    expect(allowed.run).toHaveBeenCalledOnce()
    unmount()

    render(report(ticketOf([run('r5', 5, cases)], { column: 'implement', allowedActions: ['retry'] })))
    await screen.findByText(/Previously passed/)
    screen.getAllByRole('button', { name: 'Run again' }).forEach((button) => expect(button).toBeDisabled())
  })

  it('shows the code around the failure and an error when the file is gone', async () => {
    stubApi((path) => (path.endsWith('/test-cases/f1/code') ? { file: 'tests/shop.spec.ts', firstLine: 10, line: 11, text: 'a()\nb()' } : undefined))
    const { unmount } = render(report(ticketOf([run('r5', 5, cases)])))
    fireEvent.click(await screen.findByRole('button', { name: 'View code' }))
    expect((await screen.findByText('b()')).parentElement).toHaveAttribute('aria-current', 'location')
    unmount()

    stubApi()
    render(report(ticketOf([run('r5', 5, cases)])))
    fireEvent.click(await screen.findByRole('button', { name: 'View code' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Not found.')
  })

  it('exports a report and can leave out the Jira text', () => {
    stubApi()
    render(report(ticketOf([run('r1', 1, [testCase('p1', 'passed')])])))
    fireEvent.click(screen.getByRole('button', { name: 'Export report' }))
    expect(screen.getByRole('link', { name: 'HTML' })).toHaveAttribute('href', '/api/tickets/t1/workflow/verification-report?format=html&jira=true')
    fireEvent.click(screen.getByRole('checkbox', { name: 'Include text from Jira' }))
    expect(screen.getByRole('link', { name: 'Markdown' })).toHaveAttribute('href', '/api/tickets/t1/workflow/verification-report?format=md&jira=false')
    expect(screen.getByText('Screenshots, videos and traces stay on this computer.')).toBeInTheDocument()
  })

  it('handles no run, a failed load and a server without the new fields', () => {
    stubApi()
    const { rerender } = render(report(ticketOf([])))
    expect(screen.getByText('No test run yet.')).toBeInTheDocument()

    rerender(report({ ...ticketOf([]), loadError: 'Offline.' }))
    expect(screen.getByRole('alert')).toHaveTextContent('Offline.')

    const old = run('r1', 1, [])
    delete old.cases
    delete old.evidence
    delete old.runNumber
    delete old.commands[0]!.tests
    rerender(report(ticketOf([old])))
    expect(screen.getByRole('heading', { name: 'Run #? · 32s' })).toBeInTheDocument()
  })
})
