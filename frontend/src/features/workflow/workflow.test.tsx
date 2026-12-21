import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../providers/providerApi'
import type { Delivery, Workflow } from './workflowApi'
import { Board } from '../board/Board'
import { resolvePrimaryAction } from './primaryAction'
import { StepProgressBar } from './StepProgressBar'
import { WorkflowPanel } from './WorkflowPanel'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const claude = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'sonnet', displayName: 'Claude Sonnet 4.6 (claude-sonnet-4-6)', isDefault: true, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
    { id: 'opus', displayName: 'Claude Opus 4.6 (claude-opus-4-6)', isDefault: false, efforts: ['low', 'medium', 'high', 'max'], defaultEffort: 'high' },
  ],
  profiles: [],
} as unknown as ProviderStatus

const codex = {
  kind: 'codex',
  displayName: 'Codex',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'gpt-6.2-sol', displayName: 'GPT-6.2 Sol (gpt-6.2-sol)', isDefault: true, efforts: ['low', 'medium', 'high', 'xhigh'], defaultEffort: 'high' },
  ],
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

const delivery = (over: Partial<Delivery> = {}): Delivery => ({
  status: 'uncommitted',
  workspacePath: 'C:/wt/PROJ-1',
  branch: 'PROJ-1-sign-in',
  files: [],
  upstream: null,
  commitsToPush: 0,
  pushCommand: 'git push -u origin PROJ-1-sign-in',
  secretWarnings: [],
  pushProblem: null,
  stepRunning: false,
  commitMessage: 'PROJ-1: Sign in',
  prDescription: '## PROJ-1',
  ...over,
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

const startForm = () => screen.getByRole('form', { name: 'Start ticket' })
const startButton = () => within(startForm()).getByRole('button', { name: 'Start' })

describe('WorkflowPanel', () => {
  it('restores worktree mode when reuse is cleared and omits the workspace preview and git commands blocks', async () => {
    stub(() => workflow(), {})
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: /Workspace options/ }))
    const reuse = screen.getByRole('checkbox', { name: /Reuse existing branch/ })
    fireEvent.click(reuse)
    expect(screen.getByRole('radio', { name: /Use current folder/ })).toBeChecked()
    expect(screen.queryByRole('region', { name: 'Workspace preview' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Git commands/ })).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Base branch')).not.toBeInTheDocument()
    fireEvent.click(reuse)
    expect(screen.getByRole('radio', { name: /Create new worktree/ })).toBeChecked()
    expect(await screen.findByLabelText('Base branch')).toBeInTheDocument()
  })

  it('keeps signed-out providers visible but disabled in both selectors and opens CLI login', async () => {
    const fetch = vi.fn(async (url: string) => {
      if (url === '/api/providers') {
        return json([{ ...codex, auth: { state: 'loggedOut' } }, claude])
      }
      if (url.endsWith('/refresh')) {
        return json(codex)
      }
      return json(url.endsWith('/preview') ? startPreview() : workflow())
    })
    vi.stubGlobal('fetch', fetch)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)
    const login = await screen.findByRole('button', { name: 'Sign in to Codex' })
    expect(screen.getByRole('combobox', { name: 'Code agent' })).toHaveValue('claudeCode')
    const options = screen.getAllByRole('option', { name: /Codex · Not signed in/ })
    expect(options).toHaveLength(2)
    options.forEach((option) => expect(option).toBeDisabled())
    fireEvent.click(login)
    await screen.findByText('Complete sign-in in the CLI window.')
    expect(fetch.mock.calls.some(([url]) => url === '/api/providers/codex/login')).toBe(true)
    fireEvent(window, new Event('focus'))
    await waitFor(() => expect(options[0]).toBeEnabled())
    expect(options[1]).toBeEnabled()
  })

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
    fireEvent.click(await screen.findByRole('button', { name: /Workspace options/ }))
    fireEvent.click(await screen.findByRole('button', { name: 'Fetch branches' }))
    const baseInput = screen.getByRole('combobox', { name: 'Base branch' }) as HTMLInputElement
    fireEvent.focus(baseInput)
    const option = await screen.findByRole('option', { name: /origin\/develop/ })
    fireEvent.mouseDown(option)
    const start = startButton()
    expect(start).toBeDisabled()
    await waitFor(() => expect(start).toBeEnabled())
    expect(bodies['/api/tickets/t1/workflow/start/preview']?.baseBranch).toBe('origin/develop')
    fireEvent.click(start)
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/start']?.baseBranch).toBe('origin/develop'))
  })

  it('previews the editable branch and workspace options, blocks Start while there is a problem, and offers a worktree escape hatch', async () => {
    const bodies: Record<string, unknown> = {}
    let problems: string[] = []
    stub(() => workflow(), bodies, () => startPreview(problems))
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    const branchInput = (await screen.findByLabelText('Branch name')) as HTMLInputElement
    await waitFor(() => expect(branchInput.value).toBe('PROJ-1-sign-in'))
    expect(screen.getByRole('radio', { name: /Create new worktree/ })).toBeChecked()
    expect(screen.getByRole('radio', { name: /Use current folder/ })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: /Workspace options/ }))
    expect(screen.getAllByText('C:/repo/.worktrees/PROJ-1-sign-in').length).toBeGreaterThan(0)
    const baseInput = screen.getByRole('combobox', { name: 'Base branch' }) as HTMLInputElement
    expect(baseInput.value).toBe('main')
    expect(screen.getByText('Recommended')).toBeInTheDocument()
    await waitFor(() => expect(startButton()).toBeEnabled())

    problems = ['PROJ-2 is already working on a Local Branch in this repository.']
    fireEvent.click(screen.getByRole('radio', { name: /Use current folder/ }))

    expect(await screen.findByText(/already working on a Local Branch/)).toBeInTheDocument()
    expect(startButton()).toBeDisabled()
    expect(bodies['/api/tickets/t1/workflow/start/preview']).toEqual({ workspaceMode: 'localBranch', reuseExisting: false })

    // Escape hatch immediately switches back to Worktree mode and clears the blocker.
    problems = []
    fireEvent.click(screen.getByRole('button', { name: 'Use a worktree instead' }))
    expect(screen.getByRole('radio', { name: /Create new worktree/ })).toBeChecked()
    await waitFor(() => expect(startButton()).toBeEnabled())
  })

  it('supports editing the recommended branch name and reusing current branch main', async () => {
    const bodies: Record<string, { workspaceMode?: string; branchName?: string; reuseExisting?: boolean }> = {}
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(String(init.body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url.endsWith('/branches')) {
          return Promise.resolve(
            json({
              current: 'main',
              local: [
                { name: 'main', isCurrent: true },
                { name: 'feature/existing', isCurrent: false },
              ],
              remote: [],
            }),
          )
        }

        if (url.endsWith('/start/preview')) {
          const req = bodies[url]
          return Promise.resolve(
            json({
              ...startPreview(),
              mode: req?.workspaceMode ?? 'worktree',
              branch: req?.branchName ?? 'DSDR-2210-Karza-Pan-India-Update-TruMatch-Scenario-1',
            }),
          )
        }

        return Promise.resolve(json(workflow()))
      }),
    )

    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    const branchInput = (await screen.findByLabelText('Branch name')) as HTMLInputElement
    await waitFor(() => expect(branchInput.value).toBe('DSDR-2210-Karza-Pan-India-Update-TruMatch-Scenario-1'))

    // Switching to Use current folder keeps the editable Title-Case branch name.
    fireEvent.click(screen.getByRole('radio', { name: /Use current folder/ }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/start/preview']?.workspaceMode).toBe('localBranch'))
    expect(branchInput.value).toBe('DSDR-2210-Karza-Pan-India-Update-TruMatch-Scenario-1')

    // Checking Reuse existing branch immediately pre-fills current branch `main`, shows local branches dropdown, and hides Base combobox.
    fireEvent.click(screen.getByRole('checkbox', { name: /Reuse existing branch/ }))
    expect(branchInput.value).toBe('main')
    const localSelect = screen.getByRole('combobox', { name: 'Existing local branch' }) as HTMLSelectElement
    expect(localSelect.value).toBe('main')

    fireEvent.click(screen.getByRole('button', { name: /Workspace options/ }))
    expect(screen.getByText('Uses the branch as it is')).toBeInTheDocument()
    expect(screen.queryByRole('combobox', { name: 'Base branch' })).not.toBeInTheDocument()

    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/start/preview']).toEqual({
        workspaceMode: 'localBranch',
        branchName: 'main',
        reuseExisting: true,
      }),
    )

    // User can pick another existing branch or edit Branch name manually.
    fireEvent.change(branchInput, { target: { value: 'DSDR-2210-Custom-Branch' } })
    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/start/preview']).toEqual({
        workspaceMode: 'localBranch',
        branchName: 'DSDR-2210-Custom-Branch',
        reuseExisting: true,
      }),
    )
  })

  it('starts a ticket in a worktree with the ready agent and moves Stop into the overflow menu', async () => {
    const bodies: Record<string, unknown> = {}
    let w = workflow()
    stub(() => w, bodies)
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    await screen.findByRole('form', { name: 'Start ticket' })
    await waitFor(() => expect(screen.getByRole('combobox', { name: /Code agent/ })).toHaveValue('claudeCode'))
    await waitFor(() => expect(startButton()).toBeEnabled())
    w = workflow({ column: 'explain', substate: 'running', branch: 'PROJ-1-sign-in', workspaceMode: 'worktree', allowedActions: ['cancel', 'changeCode', 'changeScope'] })
    fireEvent.click(startButton())

    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/start']).toMatchObject({
        workspaceMode: 'worktree',
        baseBranch: 'main',
        reuseExisting: false,
        codeProvider: 'claudeCode',
        permissionMode: 'acceptEdits',
      }),
    )
    expect(await screen.findByRole('heading', { name: 'Explain' })).toBeInTheDocument()
    expect(screen.getByText('Running')).toBeInTheDocument()
    expect(screen.getByRole('navigation', { name: 'Workflow progress' }).querySelector('[aria-current="step"]')).toHaveTextContent('Explain')
    expect(screen.queryByRole('button', { name: 'Retry' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'More actions' }))
    const menu = screen.getByRole('menu', { name: 'Ticket actions' })
    fireEvent.click(within(menu).getByRole('menuitem', { name: 'Cancel step' }))
    await waitFor(() => expect(Object.keys(bodies)).toContain('/api/tickets/t1/workflow/cancel'))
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
    expect(screen.getByRole('region', { name: 'Needs your input' })).toHaveTextContent('Confirm the acceptance criteria to continue to planning.')
    expect(screen.getByRole('button', { name: 'Confirm AC' })).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Acceptance criterion 1'), { target: { value: 'Sign in with email' } })
    fireEvent.click(screen.getByRole('button', { name: /Add criterion/ }))
    fireEvent.change(screen.getByLabelText('Acceptance criterion 2'), { target: { value: 'Wrong password shows an error' } })
    fireEvent.click(screen.getByRole('button', { name: /Confirm 2 AC/ }))
    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/confirm-ac']).toEqual({ items: ['Sign in with email', 'Wrong password shows an error'] }),
    )
  })

  it('submits the AC form from the header Confirm AC button', async () => {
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

    fireEvent.click(await screen.findByRole('button', { name: 'Confirm AC' }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/confirm-ac']).toEqual({ items: ['Sign in works'] }))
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
    const reviewRow = screen.getByRole('button', { name: /^Code review/ })
    expect(reviewRow).toHaveTextContent('Needs your answer')
    expect(screen.getByText('Agents disagree')).toBeInTheDocument()
    fireEvent.click(reviewRow)
    expect(screen.getByText("Implementer: won't fix — Out of scope.")).toBeInTheDocument()
    expect(screen.getByText('Still open')).toBeInTheDocument()

    const form = screen.getByRole('form', { name: 'Review questions' })
    const send = within(form).getByRole('button', { name: 'Answer' })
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

  it('offers Retry for a blocked step and sends change requests from Advanced as a new revision', async () => {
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
    const planRow = screen.getByRole('button', { name: /^Plan/ })
    expect(planRow).toHaveTextContent('Changes requested')
    fireEvent.click(planRow)
    expect(screen.getByText('AC-2 is not met')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'src/login.ts:4' })).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(screen.getByRole('checkbox', { name: 'Mark F1 resolved' }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/reviews/r1/findings/F1']).toEqual({ resolved: true }))
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(Object.keys(bodies)).toContain('/api/tickets/t1/workflow/retry'))

    fireEvent.click(screen.getByRole('button', { name: 'Advanced' }))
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

    const planRow = await screen.findByRole('button', { name: /^Plan/ })
    expect(planRow).toHaveTextContent('Approved')
    fireEvent.click(planRow)
    fireEvent.click(screen.getByRole('button', { name: 'Edit' }))
    fireEvent.change(screen.getByLabelText('Plan text'), { target: { value: '1. Add form\n2. Lock account' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/plan']).toEqual({ markdown: '1. Add form\n2. Lock account' }))

    fireEvent.click(await screen.findByRole('button', { name: 'Export' }))
    const confirm = screen.getByRole('group', { name: 'Confirm export' })
    fireEvent.click(within(confirm).getByRole('button', { name: 'Cancel' }))
    expect(screen.queryByRole('group', { name: 'Confirm export' })).not.toBeInTheDocument()

    // "Export plan" in the overflow menu opens the same confirmation.
    fireEvent.click(screen.getByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Export plan' }))
    expect(screen.getByRole('group', { name: 'Confirm export' })).toBeInTheDocument()
  })

  it('shows test results and points to Settings for verification commands instead of an inline editor', async () => {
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
    const testsRow = screen.getByRole('button', { name: /^Tests/ })
    expect(testsRow).toHaveTextContent('Failed')
    fireEvent.click(testsRow)
    const results = screen.getByRole('region', { name: 'Test results' })
    expect(results).toHaveTextContent('Failed')
    expect(results).toHaveTextContent('exit 1')
    expect(results).toHaveTextContent('1 failing')
    // Verification commands are configured in one place: Settings -> AI agent -> Verification.
    expect(screen.getByText(/Settings → AI agent → Verification/)).toBeInTheDocument()
    expect(screen.queryByText('Suggested')).not.toBeInTheDocument()
    expect(calls).not.toContain('GET /api/projects/p1/verification')
  })

  it('shows Git delivery only at Done and never offers Commit for zero files', async () => {
    const w = workflow({
      column: 'done',
      substate: 'idle',
      workspacePath: 'C:/wt/PROJ-1',
      workspaceMode: 'worktree',
      branch: 'PROJ-1-sign-in',
      allowedActions: ['runTests', 'changeCode', 'changeScope'],
    })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => Promise.resolve(json(url.endsWith('/delivery') ? delivery({ status: 'committed', files: [], commitsToPush: 1 }) : w))),
    )
    render(<WorkflowPanel ticketId="t1" projectId="p1" realtime={null} />)

    const card = await screen.findByRole('region', { name: 'Git delivery' })
    await within(card).findByText('No uncommitted changes.')
    expect(screen.queryByRole('button', { name: /^Commit/ })).not.toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'Push' })).toBeInTheDocument()
  })
})

describe('resolvePrimaryAction', () => {
  const base = { workflow: null, delivery: null, startFormVisible: false }

  it('picks one contextual action per state', () => {
    expect(resolvePrimaryAction({ ...base, column: 'backlog', substate: 'idle' })?.label).toBe('Start')
    expect(resolvePrimaryAction({ ...base, column: 'backlog', substate: 'idle', startFormVisible: true })).toBeNull()

    const awaiting = (actions: Workflow['allowedActions']) =>
      resolvePrimaryAction({ ...base, column: 'planReview', substate: 'awaitingUser', workflow: workflow({ allowedActions: actions }) })?.label
    expect(awaiting(['confirmAc'])).toBe('Confirm AC')
    expect(awaiting(['approveImplementation', 'changeScope'])).toBe('Approve')
    expect(awaiting(['answer', 'runTests'])).toBe('Answer')
    expect(awaiting(['continue'])).toBe('Continue')
    expect(awaiting(['runTests', 'changeCode'])).toBe('Run tests')

    const blocked = workflow({ allowedActions: ['retry'] })
    expect(resolvePrimaryAction({ ...base, column: 'implement', substate: 'blocked', workflow: blocked })?.label).toBe('Retry')
    expect(resolvePrimaryAction({ ...base, column: 'testing', substate: 'idle', workflow: workflow({ allowedActions: ['runTests'] }) })?.label).toBe('Run tests')
    expect(resolvePrimaryAction({ ...base, column: 'implement', substate: 'running', workflow: workflow({ allowedActions: ['cancel'] }) })).toBeNull()
  })

  it('offers Commit only with files, Push only with commits ahead, and nothing when there is nothing to deliver', () => {
    const done = { ...base, column: 'done' as const, substate: 'idle' as const }
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [{ path: 'a.ts', kind: 'unstaged' }] }) })?.label).toBe('Commit')
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [], commitsToPush: 2 }) })?.label).toBe('Push')
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [], commitsToPush: 0 }) })).toBeNull()
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [], commitsToPush: 2, pushProblem: 'No remote.' }) })).toBeNull()
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [{ path: 'a.ts', kind: 'unstaged' }], stepRunning: true }) })).toBeNull()
  })
})

describe('StepProgressBar', () => {
  it('lists the seven steps and marks the current one', () => {
    render(<StepProgressBar column="implement" substate="running" />)
    const nav = screen.getByRole('navigation', { name: 'Workflow progress' })
    expect(within(nav).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      'Explain',
      'Plan',
      'Plan Review',
      'Implement',
      'Testing',
      'Code Review',
      'Done',
    ])
    expect(nav.querySelector('[aria-current="step"]')).toHaveTextContent('Implement')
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

  it('includes ACP-enabled Gemini CLI as a selectable Code and Review agent in StartTicketForm', async () => {
    const bodies: Record<string, unknown> = {}
    const current = workflow()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(String(init.body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(
            json([
              {
                kind: 'geminiCli',
                name: 'Gemini CLI',
                version: '0.74.0',
                verifiedVersion: '0.74.0',
                versionVerified: true,
                installed: true,
                jsonEvents: true,
                planMode: true,
                readyForAsk: true,
                allowedModes: ['ask', 'write'],
                blockedReason: null,
                writeBlockedReason: null,
                capabilities: {
                  streaming: true,
                  resume: true,
                  liveSteering: 'none',
                  interrupt: true,
                  readOnly: true,
                  approvalRequests: true,
                  strictMcp: true,
                  nativeStructuredOutput: false,
                },
                supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess'],
                models: [
                  {
                    id: 'gemini-2.5-pro',
                    displayName: 'Gemini 2.5 Pro',
                    description: 'Best for complex tasks',
                    isDefault: true,
                    efforts: [],
                  },
                ],
              },
            ]),
          )
        }

        if (url.endsWith('/start/preview')) {
          return Promise.resolve(json(startPreview()))
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ local: [{ name: 'main' }], remote: [] }))
        }

        return Promise.resolve(json(current))
      }),
    )

    render(<WorkflowPanel projectId="p1" ticketId="t1" realtime={null} />)

    const form = await screen.findByRole('form', { name: 'Start ticket' })
    const codeSelect = within(form).getByLabelText('Code agent')
    const reviewSelect = within(form).getByLabelText('Review agent')
    await waitFor(() => expect(within(codeSelect).getByRole('option', { name: 'Gemini CLI' })).toBeInTheDocument())
    expect(within(reviewSelect).getByRole('option', { name: 'Gemini CLI' })).toBeInTheDocument()

    fireEvent.change(codeSelect, { target: { value: 'geminiCli' } })
    fireEvent.change(reviewSelect, { target: { value: 'geminiCli' } })
    fireEvent.click(within(form).getByRole('button', { name: /Model & reasoning/ }))
    expect(within(form).getAllByRole('option', { name: 'Set by Gemini CLI' }).length).toBeGreaterThan(0)
    await waitFor(() => expect(startButton()).not.toBeDisabled())
    fireEvent.click(startButton())

    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/start']).toMatchObject({ codeProvider: 'geminiCli', reviewProvider: 'geminiCli' }))
  })

  it('supports independent Review model/effort when Review is Same as code agent and explicit CLI permission mode defaults', async () => {
    const bodies: Record<string, unknown> = {}
    const current = workflow()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(String(init.body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude, codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([]))
        }

        if (url.endsWith('/start/preview')) {
          return Promise.resolve(json(startPreview()))
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ local: [{ name: 'main', isCurrent: true }], remote: [], defaultBase: 'main' }))
        }

        return Promise.resolve(json(current))
      }),
    )

    render(<WorkflowPanel projectId="p1" ticketId="t1" realtime={null} />)

    const form = await screen.findByRole('form', { name: 'Start ticket' })
    const codeSelect = within(form).getByLabelText('Code agent') as HTMLSelectElement
    const reviewSelect = within(form).getByLabelText('Review agent') as HTMLSelectElement
    const permissionSelect = (await within(form).findByLabelText('CLI permission mode')) as HTMLSelectElement

    // Claude Code defaults to Accept edits; Codex defaults to Default.
    expect(codeSelect.value).toBe('claudeCode')
    expect(reviewSelect.value).toBe('')
    expect(permissionSelect.value).toBe('acceptEdits')

    fireEvent.change(codeSelect, { target: { value: 'codex' } })
    expect(permissionSelect.value).toBe('default')

    fireEvent.change(codeSelect, { target: { value: 'claudeCode' } })
    expect(permissionSelect.value).toBe('acceptEdits')
    fireEvent.change(permissionSelect, { target: { value: 'bypassPermissions' } })

    fireEvent.click(within(form).getByRole('button', { name: /Model & reasoning/ }))
    const modelSelects = within(form).getAllByLabelText('Model') as HTMLSelectElement[]
    const effortSelects = within(form).getAllByLabelText('Reasoning') as HTMLSelectElement[]
    expect(modelSelects).toHaveLength(2)
    expect(effortSelects).toHaveLength(2)

    fireEvent.change(modelSelects[0]!, { target: { value: 'sonnet' } })
    fireEvent.change(effortSelects[0]!, { target: { value: 'low' } })
    fireEvent.change(modelSelects[1]!, { target: { value: 'opus' } })
    fireEvent.change(effortSelects[1]!, { target: { value: 'max' } })

    await waitFor(() => expect(startButton()).toBeEnabled())
    fireEvent.click(startButton())

    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/start']).toMatchObject({
        codeProvider: 'claudeCode',
        codeModel: 'sonnet',
        codeEffort: 'low',
        reviewModel: 'opus',
        reviewEffort: 'max',
        permissionMode: 'bypassPermissions',
      }),
    )
    expect((bodies['/api/tickets/t1/workflow/start'] as Record<string, unknown>).reviewProvider).toBeUndefined()
  })
})
