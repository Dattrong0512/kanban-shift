import { act, fireEvent, render, screen, within } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import type { ReviewResult, StepRun, Workflow } from '../workflow/workflowApi'
import { ChatDock, type ChatDockProps } from './ChatDock'
import { ChatStream } from './ChatStream'
import { withWorkflowMilestones, type ChatTimelineEntry } from './chatStreamModel'

const step = (over: Partial<StepRun> = {}): StepRun => ({
  id: 's1',
  step: 'plan',
  attempt: 1,
  revision: 1,
  ticketVersion: 1,
  planVersion: null,
  status: 'succeeded',
  sessionId: null,
  note: null,
  outcomeCode: null,
  outcomeDetail: null,
  startedAt: 100,
  endedAt: 200,
  openFindings: [],
  findingResponses: [],
  ...over,
})

const workflow = (over: Partial<Workflow> = {}): Workflow => ({
  ticketId: 't1',
  projectId: 'p1',
  column: 'plan',
  substate: 'idle',
  reason: null,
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
  plan: null,
  reviews: [],
  tests: [],
  allowedActions: [],
  ...over,
})

function renderDock(over: Partial<ChatDockProps> = {}) {
  const props: ChatDockProps = {
    workflow: null,
    workflowBusy: false,
    pendingApprovals: [],
    approvalBusyId: null,
    approvalError: null,
    failure: null,
    busy: false,
    error: null,
    notice: null,
    onResolveApproval: vi.fn(),
    onStopStep: vi.fn(),
    onRunAction: vi.fn(),
    onOpenTab: vi.fn(),
    onRetryFailed: vi.fn(),
    onSwitchAfterFailure: vi.fn(),
    onDismissNotice: vi.fn(),
    ...over,
  }
  render(<ChatDock {...props} />)
  return props
}

describe('ChatDock', () => {
  it('sends the user to the plan instead of approving it from the chat', () => {
    const props = renderDock({
      workflow: workflow({ column: 'plan', substate: 'awaitingUser', reason: 'approveImplementation', allowedActions: ['approveImplementation', 'changeScope'] }),
    })
    const row = screen.getByRole('region', { name: 'Plan ready' })
    expect(row).toHaveTextContent('Plan is ready for review')
    expect(screen.queryByRole('button', { name: /Approve/ })).not.toBeInTheDocument()
    fireEvent.click(within(row).getByRole('button', { name: 'Open Plan' }))
    expect(props.onOpenTab).toHaveBeenCalledWith('plan')
  })

  it('names the running step and can stop it', () => {
    const props = renderDock({ workflow: workflow({ column: 'implement', substate: 'running', allowedActions: ['cancel'] }) })
    const row = screen.getByRole('region', { name: 'Running step' })
    expect(row).toHaveTextContent('Implement is running')
    fireEvent.click(within(row).getByRole('button', { name: 'Stop' }))
    expect(props.onStopStep).toHaveBeenCalledTimes(1)
  })

  it('always gives a reason and a way out when the retry limit is reached', () => {
    const props = renderDock({
      workflow: workflow({ column: 'codeReview', substate: 'blocked', reason: 'retryBudgetExhausted', detail: 'Limit reached.', allowedActions: ['changeCode', 'changeScope'] }),
    })
    const row = screen.getByRole('region', { name: 'Step stopped' })
    expect(row).toHaveTextContent('The retry limit for this revision was reached')
    fireEvent.click(within(row).getByRole('button', { name: 'Open findings' }))
    expect(props.onOpenTab).toHaveBeenCalledWith('changes')
    fireEvent.click(within(row).getByRole('button', { name: 'Request changes' }))
    expect(props.onOpenTab).toHaveBeenLastCalledWith('changes', true)
  })

  it('offers sign-in first and retry second when the sign-in expired', () => {
    const props = renderDock({
      workflow: workflow({ column: 'explain', substate: 'blocked', reason: 'authExpired', detail: 'OAuth session expired', allowedActions: ['retry'] }),
    })
    const row = screen.getByRole('region', { name: 'Step stopped' })
    expect(within(row).getByRole('button', { name: 'Sign in' })).toBeInTheDocument()
    const retry = within(row).getByRole('button', { name: 'Retry' })
    expect(retry.className).not.toContain('bg-primary')
    fireEvent.click(retry)
    expect(props.onRunAction).toHaveBeenCalledWith('retry')
  })

  it('sends the user to the Test tab for a decision about failed or changed tests', () => {
    const { onOpenTab } = renderDock({
      workflow: workflow({ column: 'testing', substate: 'awaitingUser', reason: 'testProtection', allowedActions: ['approveTestChanges', 'fixTests', 'runTests'] }),
    })
    expect(screen.getByText('Existing tests changed')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Run tests' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Open Test' }))
    expect(onOpenTab).toHaveBeenCalledWith('test')
  })

  it('shows how to repair the computer and can run the tests again', () => {
    const { onRunAction } = renderDock({
      workflow: workflow({ column: 'testing', substate: 'blocked', reason: 'testEnvironment', detail: 'Run `npx playwright install`.', allowedActions: ['retry', 'fixTests'] }),
    })
    expect(screen.getByText('npx playwright install')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Open Test' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    expect(onRunAction).toHaveBeenCalledWith('retry')
  })

  it('shows a permission request and passes the decision on', () => {
    const props = renderDock({
      pendingApprovals: [{ sessionId: 'c1', approval: { requestId: 'r1', toolName: 'Bash', description: null, input: { command: 'npm test' }, reason: null, canRemember: true, createdAt: 1 } }],
    })
    fireEvent.click(screen.getByRole('button', { name: 'Allow once' }))
    expect(props.onResolveApproval).toHaveBeenCalledWith('c1', 'r1', 'once')
  })

  it('keeps one line for a finished Explain and opens its questions in the Plan tab', () => {
    const props = renderDock({
      workflow: workflow({
        column: 'explain',
        allowedActions: ['startPlan', 'runStep'],
        explain: { id: 'e1', stepRunId: 's0', ticketVersion: 1, revision: 1, summary: 'Login', questions: ['Per IP or per user?', 'Which status code?'], notes: [], createdAt: 1 },
      }),
    })
    const row = screen.getByRole('region', { name: 'Explain ready' })
    expect(row).toHaveTextContent('Explain is ready · 2 open questions')
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Move to Plan' })).not.toBeInTheDocument()
    fireEvent.click(within(row).getByRole('button', { name: 'Open Plan' }))
    expect(props.onOpenTab).toHaveBeenCalledWith('plan')
  })
})

describe('withWorkflowMilestones', () => {
  const chat: ChatTimelineEntry[] = [
    { kind: 'user', id: 'u1', seq: 1, text: 'Hello', status: 'complete', at: 50 },
    { kind: 'assistant', id: 'a1', seq: 2, text: 'Hi', streaming: false, at: 60 },
    { kind: 'user', id: 'u2', seq: 1, text: 'Later', status: 'complete', at: 900 },
  ]

  it('keeps the change request and each step result in the chat, in order of time', () => {
    const review = { id: 'rv', stepRunId: 's2', effective: 'rejected', summary: 'Missing lockout.', questions: [], answers: null } as unknown as ReviewResult
    const merged = withWorkflowMilestones(
      chat,
      workflow({
        reviews: [review],
        steps: [
          step({ id: 's3', step: 'implement', status: 'running', startedAt: 500, endedAt: null }),
          step({ id: 's2', step: 'codeReview', status: 'rejected', startedAt: 210, endedAt: 300 }),
          step({ id: 's1', outcomeDetail: 'Plan v2' }),
        ],
        requests: [{ stepRunId: 's1', action: 'changeScope', text: 'Also cover lockout', at: 100 }],
      }),
    )
    expect(merged.map((entry) => entry.id)).toEqual(['u1', 'a1', 'request-s1', 'step-s1', 'step-s2', 'u2'])
    expect(merged[2]).toMatchObject({ kind: 'user', text: 'Also cover lockout', caption: 'Change scope' })
    expect(merged[4]).toMatchObject({ title: 'Code Review', label: 'Changes requested', summary: 'Missing lockout.', tab: 'changes' })
  })

  it('keeps the request of a run that a later run replaced', () => {
    const merged = withWorkflowMilestones(
      [],
      workflow({
        steps: [step({ id: 's2', attempt: 2, startedAt: 300, endedAt: 400 })],
        requests: [{ stepRunId: 's1', action: 'changeCode', text: 'Use the shared button', at: 100 }],
      }),
    )
    expect(merged.map((entry) => entry.id)).toEqual(['request-s1', 'step-s2'])
  })

  it('calls an unanswered review question a question, not a rejection', () => {
    const review = { id: 'rv', stepRunId: 's1', effective: 'rejected', summary: '', questions: [{ id: 'F-1' }], answers: null } as unknown as ReviewResult
    const [entry] = withWorkflowMilestones([], workflow({ reviews: [review], steps: [step({ step: 'codeReview', status: 'blocked' })] }))
    expect(entry).toMatchObject({ outcome: 'warning', label: 'Question for you' })
  })

  it('reads oldest first even when runs share a timestamp', () => {
    const merged = withWorkflowMilestones(
      [],
      workflow({ steps: [step({ id: 'new', step: 'codeReview', startedAt: 100, endedAt: 100 }), step({ id: 'old', startedAt: 100, endedAt: 100 })] }),
    )
    expect(merged.map((entry) => entry.id)).toEqual(['step-old', 'step-new'])
  })

  it('inserts a Lead changed line in chronological order for applied and pending switches, skipping failed or replaced ones', () => {
    const merged = withWorkflowMilestones(
      chat,
      workflow({
        lead: {
          selected: { provider: 'codex', model: 'gpt-5.4', effort: 'high' },
          switches: [
            {
              id: 'sw-failed',
              from: { provider: 'codex', model: 'gpt-5.4', effort: 'high' },
              to: { provider: 'geminiCli', model: 'gemini-2.5-pro', effort: null },
              status: 'failed',
              detail: 'Quota exceeded',
              createdAt: 400,
              settledAt: 410,
            },
            {
              id: 'sw-applied',
              from: { provider: 'claudeCode', model: 'claude-opus-5-5', effort: 'medium' },
              to: { provider: 'codex', model: 'gpt-5.4', effort: 'high' },
              status: 'applied',
              detail: null,
              createdAt: 200,
              settledAt: 210,
            },
            {
              id: 'sw-replaced',
              from: { provider: 'claudeCode', model: 'claude-opus-5-5', effort: 'medium' },
              to: { provider: 'claudeCode', model: 'claude-sonnet-5-5', effort: 'low' },
              status: 'replaced',
              detail: null,
              createdAt: 150,
              settledAt: 160,
            },
          ],
        },
      }),
    )

    expect(merged.map((entry) => entry.id)).toEqual(['u1', 'a1', 'lead-switch-sw-applied', 'u2'])
    expect(merged[2]).toMatchObject({ kind: 'notice', text: 'Lead changed to Codex · gpt-5.4 · High' })
  })

  it('leaves the chat alone without a workflow', () => {
    expect(withWorkflowMilestones(chat, null)).toEqual(chat)
  })
})

describe('ChatStream bottom lock', () => {
  it('stays on the newest line when content shrinks, and lets go only when the user scrolls up', () => {
    const message = (id: string, seq: number): ChatTimelineEntry => ({
      kind: 'user',
      id,
      seq,
      text: 'Hello',
      status: 'complete',
      at: 50 + seq,
    })
    const stream = (timeline: ChatTimelineEntry[]) => (
      <ChatStream
        ticketId="t1"
        ticket={null}
        workflow={workflow()}
        realtime={null}
        session={null}
        timeline={timeline}
        workflowBusy={false}
      />
    )
    const { rerender } = render(stream([message('u1', 1)]))
    const scroll = screen.getByTestId('chat-stream-scroll')
    const size = { scrollHeight: 2000, clientHeight: 500 }
    let top = 1500
    Object.defineProperty(scroll, 'scrollHeight', { get: () => size.scrollHeight })
    Object.defineProperty(scroll, 'clientHeight', { get: () => size.clientHeight })
    Object.defineProperty(scroll, 'scrollTop', {
      get: () => top,
      set: (value: number) => {
        top = Math.min(value, size.scrollHeight - size.clientHeight)
      },
    })
    fireEvent.scroll(scroll)

    // The live step disappears: the browser moves the position up by itself.
    size.scrollHeight = 1800
    top = 1200
    fireEvent.scroll(scroll)
    expect(top).toBe(1300)
    expect(screen.queryByRole('button', { name: /Jump to bottom/ })).not.toBeInTheDocument()

    // A new message pins the bottom, then rows settle a little shorter before the browser reports the scroll.
    size.scrollHeight = 2200
    rerender(stream([message('u1', 1), message('u2', 2)]))
    expect(top).toBe(1700)
    size.scrollHeight = 2100
    top = 1600
    fireEvent.scroll(scroll)
    expect(top).toBe(1600)
    expect(screen.queryByRole('button', { name: /Jump to bottom/ })).not.toBeInTheDocument()

    top = 1100
    fireEvent.scroll(scroll)
    expect(top).toBe(1100)
    expect(screen.getByRole('button', { name: /Jump to bottom/ })).toBeInTheDocument()
  })

  it('stays on the newest line when older rows turn out shorter than estimated', () => {
    const observers: Array<{ callback: ResizeObserverCallback; targets: Set<Element> }> = []
    class FakeResizeObserver {
      private readonly record: { callback: ResizeObserverCallback; targets: Set<Element> }

      constructor(callback: ResizeObserverCallback) {
        this.record = { callback, targets: new Set() }
        observers.push(this.record)
      }

      observe(target: Element) {
        this.record.targets.add(target)
      }

      unobserve(target: Element) {
        this.record.targets.delete(target)
      }

      disconnect() {
        this.record.targets.clear()
      }
    }
    vi.stubGlobal('ResizeObserver', FakeResizeObserver)
    const offsetHeight = vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockImplementation(function (this: HTMLElement) {
      return this.hasAttribute('data-index') ? 20 : 600
    })
    const clientHeight = vi.spyOn(Element.prototype, 'clientHeight', 'get').mockReturnValue(600)
    const timeline = Array.from({ length: 60 }, (_, index) => ({
      kind: 'user' as const,
      id: `u${index}`,
      seq: index,
      text: `Message ${index}`,
      status: 'complete' as const,
      at: index,
    }))
    render(
      <ChatStream
        ticketId="t1"
        ticket={null}
        workflow={workflow()}
        realtime={null}
        session={null}
        timeline={timeline}
        workflowBusy={false}
      />,
    )
    const scroll = screen.getByTestId('chat-stream-scroll')
    const max = 2000
    let top = 0
    Object.defineProperty(scroll, 'scrollHeight', { get: () => max + 600 })
    Object.defineProperty(scroll, 'scrollTop', {
      get: () => top,
      set: (value: number) => {
        top = Math.min(value, max)
      },
    })
    const scrollTo = vi.fn((options: ScrollToOptions) => {
      top = Math.min(options.top ?? top, max)
    })
    Object.defineProperty(scroll, 'scrollTo', { value: scrollTo })

    top = max
    fireEvent.scroll(scroll)
    act(() => {
      for (const { callback, targets } of observers) {
        const rows = Array.from(targets).filter((target) => target.hasAttribute('data-index'))

        if (rows.length > 0) {
          callback(
            rows.map((target) => ({ target }) as unknown as ResizeObserverEntry),
            {} as ResizeObserver,
          )
        }
      }
    })
    fireEvent.scroll(scroll)

    expect(scrollTo).not.toHaveBeenCalled()
    expect(top).toBe(max)
    expect(screen.queryByRole('button', { name: /Jump to bottom/ })).not.toBeInTheDocument()
    offsetHeight.mockRestore()
    clientHeight.mockRestore()
    vi.unstubAllGlobals()
  })
})
