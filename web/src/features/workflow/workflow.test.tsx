import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../../lib/providers'
import type { Workflow } from '../../lib/workflow'
import { Board } from '../board/Board'
import { WorkflowPanel } from './WorkflowPanel'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const claude = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: true,
  auth: { state: 'loggedIn' },
  profiles: [],
} as unknown as ProviderStatus

const workflow = (over: Partial<Workflow> = {}): Workflow => ({
  ticketId: 't1',
  projectId: 'p1',
  column: 'backlog',
  substate: 'idle',
  reason: null,
  detail: null,
  revision: 1,
  budget: { planReviewUsed: 0, testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 } },
  workspacePath: null,
  workspaceMode: null,
  branch: null,
  codeProvider: null,
  reviewProvider: null,
  steps: [],
  acceptanceCriteria: null,
  plan: null,
  reviews: [],
  tests: [],
  allowedActions: ['start'],
  ...over,
})

const startPreview = (problems: string[] = []) => ({
  branch: 'PROJ-1-sign-in',
  path: 'C:/repo/.worktrees/PROJ-1-sign-in',
  mode: 'worktree',
  baseBranch: 'main',
  branchExists: false,
  pathExists: false,
  branchCheckedOutAt: null,
  canReuse: false,
  mainTreeDirty: false,
  commands: ['git worktree add -b PROJ-1-sign-in C:/repo/.worktrees/PROJ-1-sign-in main'],
  problems,
})

function stub(current: () => Workflow, bodies: Record<string, unknown>, preview: () => unknown = () => startPreview()) {
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init?: RequestInit) => {
      if (init?.body) {
        bodies[url] = JSON.parse(String(init.body))
      }

      if (url === '/api/providers') {
        return Promise.resolve(json([claude]))
      }

      if (url.endsWith('/start/preview')) {
        return Promise.resolve(json(preview()))
      }

      return Promise.resolve(json(current()))
    }),
  )
}

describe('WorkflowPanel', () => {
  it('fetches remote branches and uses the selected base in both preview and Start', async () => {
    let fetched = false
    const bodies: Record<string, { baseBranch?: string }> = {}
    vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
      if (url.endsWith('/providers')) {
        return json([claude])
      }
      if (url.endsWith('/fetch')) {
        fetched = true
        return json({})
      }
      if (url.endsWith('/branches')) {
        return json({ local: [], remote: fetched ? [{ name: 'origin/develop' }] : [] })
      }
      if (init.body) {
        bodies[url] = JSON.parse(String(init.body))
      }
      return json(url.endsWith('/preview') ? { ...startPreview(), baseBranch: bodies[url]?.baseBranch ?? 'main' } : workflow())
    }))
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Fetch branches' }))
    await screen.findByRole('option', { name: 'origin/develop' })
    fireEvent.change(screen.getByRole('combobox', { name: 'Remote base branch' }), { target: { value: 'origin/develop' } })
    const start = screen.getByRole('button', { name: /Start ticket/ })
    expect(start).toBeDisabled()
    await waitFor(() => expect(start).toBeEnabled())
    expect(bodies['/api/tickets/t1/workflow/start/preview']?.baseBranch).toBe('origin/develop')
    fireEvent.click(start)
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/start']?.baseBranch).toBe('origin/develop'))
  })

  it('previews the branch and folder, and blocks Start while there is a problem', async () => {
    const bodies: Record<string, unknown> = {}
    let problems: string[] = []
    stub(() => workflow(), bodies, () => startPreview(problems))
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(await screen.findByText('PROJ-1-sign-in')).toBeInTheDocument()
    expect(screen.getByText('C:/repo/.worktrees/PROJ-1-sign-in')).toBeInTheDocument()
    await waitFor(() => expect(screen.getByRole('button', { name: /Start ticket/ })).toBeEnabled())

    problems = ['PROJ-2 is already working on a Local Branch in this repository.']
    fireEvent.click(screen.getByRole('radio', { name: /Branch in my checkout/ }))

    expect(await screen.findByText(/already working on a Local Branch/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Start ticket/ })).toBeDisabled()
    expect(bodies['/api/tickets/t1/workflow/start/preview']).toEqual({ workspaceMode: 'localBranch', reuseExisting: false })
  })

  it('starts a ticket in a worktree with the ready agent', async () => {
    const bodies: Record<string, unknown> = {}
    let w = workflow()
    stub(() => w, bodies)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    const start = await screen.findByRole('button', { name: /Start ticket/ })
    await waitFor(() => expect(screen.getByRole('combobox', { name: /Code agent/ })).toHaveValue('claudeCode'))
    await waitFor(() => expect(start).toBeEnabled())
    w = workflow({ column: 'explain', substate: 'running', branch: 'PROJ-1-sign-in', workspaceMode: 'worktree', allowedActions: ['cancel', 'changeCode', 'changeScope'] })
    fireEvent.click(start)

    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/start']).toEqual({ workspaceMode: 'worktree', reuseExisting: false, codeProvider: 'claudeCode' }),
    )
    expect(await screen.findByRole('heading', { name: 'Explain' })).toBeInTheDocument()
    expect(screen.getByText('Running')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Stop step/ })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Retry step/ })).not.toBeInTheDocument()
  })

  it('lets the user edit and confirm proposed acceptance criteria', async () => {
    const bodies: Record<string, unknown> = {}
    const w = workflow({
      column: 'explain',
      substate: 'awaitingUser',
      reason: 'confirmAc',
      acceptanceCriteria: { ticketVersion: 1, source: 'kanbanshift', status: 'proposed', items: [{ key: 'AC-1', text: 'Sign in works' }] },
      allowedActions: ['confirmAc', 'changeCode', 'changeScope'],
    })
    stub(() => w, bodies)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(await screen.findByText('Needs you')).toBeInTheDocument()
    expect(screen.getByText('Confirm the acceptance criteria to continue.')).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Acceptance criterion 1'), { target: { value: 'Sign in with email' } })
    fireEvent.click(screen.getByRole('button', { name: /Add criterion/ }))
    fireEvent.change(screen.getByLabelText('Acceptance criterion 2'), { target: { value: 'Wrong password shows an error' } })
    fireEvent.click(screen.getByRole('button', { name: /Confirm 2 AC/ }))
    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/confirm-ac']).toEqual({ items: ['Sign in with email', 'Wrong password shows an error'] }),
    )
  })

  it('asks the user the review questions and shows the finding dialogue by id', async () => {
    const bodies: Record<string, unknown> = {}
    const review = {
      id: 'r2',
      kind: 'code' as const,
      revision: 1,
      ticketVersion: 1,
      planVersion: 1,
      aiVerdict: 'changes_requested' as const,
      effective: 'rejected' as const,
      summary: 'One question.',
      findings: [{ id: 'F-3', severity: 'question' as const, file: null, line: null, title: 'How many attempts lock the account?', detail: '' }],
      acceptanceCriteria: [],
      gateProblems: [],
      createdAt: 2,
      resolved: [],
      followups: [
        { id: 'F-1', status: 'still_open' as const, note: 'AC-2 needs it.', severity: 'major' as const, title: 'No lockout', detail: '', file: null, line: null },
      ],
      questions: [
        { id: 'F-3', kind: 'question' as const, text: 'How many attempts lock the account?' },
        { id: 'F-1', kind: 'disagreement' as const, text: 'No lockout. Decide: fix it, or accept it.' },
      ],
      answers: null,
      stepRunId: 's2',
    }
    const w = workflow({
      column: 'codeReview',
      substate: 'awaitingUser',
      reason: 'reviewQuestion',
      allowedActions: ['answer', 'runTests', 'changeCode', 'changeScope'],
      reviews: [review],
      steps: [
        {
          id: 's2',
          step: 'codeReview',
          attempt: 1,
          revision: 1,
          ticketVersion: 1,
          planVersion: 1,
          status: 'rejected',
          sessionId: null,
          note: null,
          outcomeCode: 'reviewQuestion',
          outcomeDetail: null,
          startedAt: 1,
          endedAt: 2,
          openFindings: [
            {
              finding: { id: 'F-1', severity: 'major', file: null, line: null, title: 'No lockout', detail: '' },
              response: { id: 'F-1', status: 'wont_fix', note: 'Out of scope.' },
            },
          ],
          findingResponses: [],
        },
      ],
    })
    stub(() => w, bodies)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(await screen.findByText('Code review needs your answer')).toBeInTheDocument()
    expect(screen.getByText('Needs your answer')).toBeInTheDocument()
    expect(screen.getByText('Agents disagree')).toBeInTheDocument()
    expect(screen.getByText("Implementer: won't fix — Out of scope.")).toBeInTheDocument()
    expect(screen.getByText('Still open')).toBeInTheDocument()

    const send = screen.getByRole('button', { name: /Send answers/ })
    fireEvent.change(screen.getByLabelText('Answer to F-3'), { target: { value: '3 attempts' } })
    expect(send).toBeDisabled()
    fireEvent.change(screen.getByLabelText('Answer to F-1'), { target: { value: 'Accept it for now.' } })
    fireEvent.click(send)
    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/answer']).toEqual({
        answers: [
          { findingId: 'F-3', answer: '3 attempts' },
          { findingId: 'F-1', answer: 'Accept it for now.' },
        ],
      }),
    )
  })

  it('offers retry for a blocked step and sends change requests as a new revision', async () => {
    const bodies: Record<string, unknown> = {}
    const w = workflow({
      column: 'planReview',
      substate: 'blocked',
      reason: 'providerUnavailable',
      allowedActions: ['retry', 'changeCode', 'changeScope'],
      reviews: [
        {
          id: 'r1',
          kind: 'plan',
          revision: 1,
          ticketVersion: 1,
          planVersion: 1,
          aiVerdict: 'changes_requested',
          effective: 'rejected',
          summary: 'Needs work.',
          findings: [{ id: 'F1', severity: 'major', file: 'src/login.ts', line: 4, title: 'No error path', detail: '' }],
          acceptanceCriteria: [],
          gateProblems: ['AC-2 is not met'],
          createdAt: 1,
          resolved: [],
          followups: [],
          questions: [],
          answers: null,
          stepRunId: null,
        },
      ],
    })
    stub(() => w, bodies)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(await screen.findByText('Blocked')).toBeInTheDocument()
    expect(screen.getByText('Changes requested')).toBeInTheDocument()
    expect(screen.getByText('AC-2 is not met')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'src/login.ts:4' })).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(screen.getByRole('checkbox', { name: 'Mark F1 resolved' }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/reviews/r1/findings/F1']).toEqual({ resolved: true }))
    fireEvent.click(screen.getByRole('button', { name: /Retry step/ }))
    await waitFor(() => expect(Object.keys(bodies)).toContain('/api/tickets/t1/workflow/retry'))

    fireEvent.change(screen.getByLabelText('What should change'), { target: { value: 'Use OAuth' } })
    fireEvent.click(screen.getByRole('button', { name: 'Change scope' }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/changeScope']).toEqual({ text: 'Use OAuth' }))
  })

  it('edits the plan as a new version and exports it only after confirmation', async () => {
    const bodies: Record<string, unknown> = {}
    const w = workflow({
      column: 'testing',
      substate: 'blocked',
      reason: 'noVerificationCommands',
      allowedActions: ['retry', 'changeCode', 'changeScope'],
      plan: {
        id: 'p1',
        version: 1,
        ticketVersion: 1,
        markdown: '1. Add form',
        acMapping: [{ criterionId: 'AC-1', approach: 'Form' }],
        hash: 'h',
        status: 'approved',
        createdBy: 'agent',
        createdAt: 1,
        approvedAt: 2,
      },
    })
    stub(() => w, bodies)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    fireEvent.click(await screen.findByRole('button', { name: /Edit plan/ }))
    fireEvent.change(screen.getByLabelText('Plan text'), { target: { value: '1. Add form\n2. Lock account' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save and review' }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/plan']).toEqual({ markdown: '1. Add form\n2. Lock account' }))

    fireEvent.click(await screen.findByRole('button', { name: /Export to repo/ }))
    expect(screen.getByRole('group', { name: 'Confirm export' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(screen.queryByRole('group', { name: 'Confirm export' })).not.toBeInTheDocument()
  })

  it('shows test results and lets the user approve a suggested verification command', async () => {
    const calls: string[] = []
    const w = workflow({
      column: 'testing',
      substate: 'blocked',
      reason: 'noVerificationCommands',
      allowedActions: ['retry', 'changeCode', 'changeScope'],
      tests: [
        {
          id: 'x1',
          revision: 1,
          status: 'failed',
          detail: 'Required commands failed.',
          fingerprintStart: 'a',
          fingerprintEnd: 'a',
          startedAt: 1,
          endedAt: 2,
          commands: [{ name: 'unit', command: 'npm test', required: true, exitCode: 1, timedOut: false, durationMs: 1200, output: '1 failing' }],
        },
      ],
    })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url === '/api/projects/p1/verification') {
          return Promise.resolve(
            json({
              configHash: 'h',
              commands: [
                { id: 'c1', name: 'test', command: 'npm test', cwd: '', timeoutSeconds: 600, required: true, source: 'detected', status: 'proposed' },
              ],
            }),
          )
        }

        if (url === '/api/verification-commands/c1/approve') {
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(json(w))
      }),
    )
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(await screen.findByText(/No approved verification commands/)).toBeInTheDocument()
    const results = screen.getByRole('region', { name: 'Test results' })
    expect(results).toHaveTextContent('Failed')
    expect(results).toHaveTextContent('exit 1')
    expect(results).toHaveTextContent('1 failing')
    expect(await screen.findByText('Suggested')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Approve/ }))
    await waitFor(() => expect(calls).toContain('POST /api/verification-commands/c1/approve'))
  })
})

describe('Board', () => {
  it('places cards in their workflow column with the substate as icon + text', () => {
    render(
      <Board
        tickets={[
          {
            id: 't1',
            issueKey: 'PROJ-1',
            title: 'Sign in',
            type: null,
            priority: null,
            labels: [],
            jiraStatus: null,
            column: 'planReview',
            substate: 'blocked',
            version: 1,
            acCount: 2,
            acFound: true,
            lastActivityAt: 1,
          },
        ]}
      />,
    )
    const column = screen.getByRole('region', { name: 'Plan Review' })
    expect(column).toHaveTextContent('PROJ-1')
    expect(column).toHaveTextContent('Blocked')
  })
})
