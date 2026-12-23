import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { PlanWorkspace } from './PlanWorkspace'
import type { ReviewResult, Workflow } from './workflowApi'

const base: Workflow = {
  ticketId: 't1',
  projectId: 'p1',
  column: 'planReview',
  substate: 'awaitingUser',
  reason: 'approveImplementation',
  detail: null,
  revision: 1,
  budget: { planReviewUsed: 0, testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 } },
  workspacePath: 'C:/wt/PROJ-1',
  workspaceMode: 'worktree',
  branch: 'PROJ-1',
  codeProvider: 'claudeCode',
  reviewProvider: null,
  steps: [],
  acceptanceCriteria: null,
  plan: {
    id: 'pl2',
    version: 2,
    ticketVersion: 1,
    markdown: '- Add rate limiter middleware',
    acMapping: [],
    hash: 'h',
    status: 'approved',
    createdBy: 'agent',
    createdAt: 1,
    approvedAt: 2,
    userApprovedAt: null,
  },
  reviews: [],
  tests: [],
  allowedActions: ['approveImplementation', 'changeScope'],
}

function stubApi(first: Workflow, next: Workflow = first) {
  const posts: { url: string; body: unknown }[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if ((init?.method ?? 'GET').toUpperCase() === 'POST') {
        posts.push({ url, body: JSON.parse(String(init?.body ?? '{}')) })
        return Promise.resolve(Response.json(next))
      }

      return Promise.resolve(Response.json(first))
    }),
  )
  return posts
}

const pane = (over: Partial<Parameters<typeof PlanWorkspace>[0]> = {}) => (
  <PlanWorkspace projectId="p1" ticketId="t1" realtime={null} requestingChanges={false} onRequestingChangesChange={vi.fn()} {...over} />
)

describe('PlanWorkspace', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('shows the plan with its version and approves it', async () => {
    const posts = stubApi(base, { ...base, column: 'implement', substate: 'running', reason: null, allowedActions: ['cancel'] })
    render(pane())
    const plan = await screen.findByRole('article', { name: 'Implementation plan' })
    expect(plan).toHaveTextContent('Version 2 · Claude Code')
    expect(plan).toHaveTextContent('Needs your approval')
    expect(plan).toHaveTextContent('Add rate limiter middleware')

    fireEvent.click(screen.getByRole('button', { name: 'Approve' }))
    await waitFor(() => expect(posts.map((p) => p.url)).toEqual(['/api/tickets/t1/workflow/approveImplementation']))
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Approve' })).not.toBeInTheDocument())
  })

  it('asks for changes in the user\'s words and closes the box once sent', async () => {
    const posts = stubApi(base)
    const onRequestingChangesChange = vi.fn()
    const { rerender } = render(pane({ onRequestingChangesChange }))
    fireEvent.click(await screen.findByRole('button', { name: 'Request changes' }))
    expect(onRequestingChangesChange).toHaveBeenCalledWith(true)

    rerender(pane({ onRequestingChangesChange, requestingChanges: true }))
    const input = screen.getByLabelText('What should change?')
    expect(input).toHaveFocus()
    expect(screen.getByRole('button', { name: 'Send request' })).toBeDisabled()
    fireEvent.change(input, { target: { value: 'Cover lockout too' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send request' }))
    await waitFor(() => expect(posts).toEqual([{ url: '/api/tickets/t1/workflow/changeScope', body: { text: 'Cover lockout too' } }]))
    await waitFor(() => expect(onRequestingChangesChange).toHaveBeenLastCalledWith(false))
  })

  describe('when Explain is ready', () => {
    const explained: Workflow = {
      ...base,
      column: 'explain',
      substate: 'idle',
      reason: null,
      plan: null,
      allowedActions: ['startPlan', 'runStep'],
      explain: { id: 'e1', stepRunId: 's0', ticketVersion: 1, revision: 1, summary: 'Login', questions: ['Per IP or per user?', 'Which status code?'], notes: [], createdAt: 1 },
    }

    it('sends only the answered questions along with Move to Plan', async () => {
      const posts = stubApi(explained, { ...explained, column: 'plan', substate: 'running', allowedActions: ['cancel'] })
      const onExplainReady = vi.fn()
      render(pane({ onExplainReady }))
      fireEvent.change(await screen.findByLabelText('Per IP or per user?'), { target: { value: ' Per user ' } })
      expect(onExplainReady).toHaveBeenCalledTimes(1)
      fireEvent.click(screen.getByRole('button', { name: 'Move to Plan' }))
      await waitFor(() =>
        expect(posts).toEqual([{ url: '/api/tickets/t1/workflow/drag', body: { column: 'plan', text: 'Per IP or per user?\nPer user' } }]),
      )
      await waitFor(() => expect(screen.queryByRole('button', { name: 'Move to Plan' })).not.toBeInTheDocument())
    })

    it('keeps the answers when the pane closes and when the request fails', async () => {
      const failing: Workflow = { ...explained, explain: { ...explained.explain!, id: 'e2' } }
      stubApi(failing)
      const first = render(pane())
      fireEvent.change(await screen.findByLabelText('Which status code?'), { target: { value: '429' } })
      first.unmount()

      const load = fetch
      vi.stubGlobal(
        'fetch',
        vi.fn((input: string, init?: RequestInit) =>
          init?.method === 'POST' ? Promise.resolve(Response.json({ error: 'Explain is out of date.' }, { status: 409 })) : load(input, init),
        ),
      )
      const second = render(pane())
      expect(await screen.findByLabelText('Which status code?')).toHaveValue('429')
      fireEvent.click(screen.getByRole('button', { name: 'Move to Plan' }))
      expect(await screen.findByRole('alert')).toHaveTextContent('Explain is out of date.')
      expect(screen.getByLabelText('Which status code?')).toHaveValue('429')
      second.unmount()

      render(pane())
      expect(await screen.findByLabelText('Which status code?')).toHaveValue('429')
    })
  })

  it('puts the review question next to the plan', async () => {
    const review: ReviewResult = {
      id: 'r1',
      kind: 'plan',
      revision: 1,
      ticketVersion: 1,
      planVersion: 2,
      aiVerdict: 'changes_requested',
      effective: 'rejected',
      summary: null,
      findings: [],
      acceptanceCriteria: [],
      gateProblems: [],
      createdAt: 1,
      resolved: [],
      followups: [],
      questions: [{ id: 'F1', kind: 'question', text: 'Per IP or per user?' }],
      answers: null,
      stepRunId: null,
    }
    const posts = stubApi({ ...base, reason: 'reviewQuestion', reviews: [review], allowedActions: ['answer', 'changeScope'] })
    render(pane())
    const form = await screen.findByRole('form', { name: 'Review questions' })
    fireEvent.change(within(form).getByLabelText('Answer to F1'), { target: { value: 'Per user' } })
    fireEvent.click(within(form).getByRole('button', { name: 'Answer & implement' }))
    await waitFor(() => expect(posts[0]?.body).toEqual({
      answers: [{ findingId: 'F1', answer: 'Per user' }],
      implement: true,
      target: { ticketVersion: 1, revision: 1, planVersion: 2, reviewId: 'r1' },
    }))
  })
})
