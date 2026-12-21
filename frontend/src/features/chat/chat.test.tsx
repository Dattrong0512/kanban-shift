import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Session, SessionEvent, SessionMessage } from '../agents/sessionApi'
import type { ProviderStatus } from '../providers/providerApi'
import type { Workflow } from '../workflow/workflowApi'
import { ChatComposer } from './ChatComposer'
import { ChatStream } from './ChatStream'
import { buildChatTimeline, buildDisplayTimeline } from './chatStreamModel'
import { ModelEffortPopover } from './ModelEffortPopover'
import { PermissionModePopover } from './PermissionModePopover'
import { TicketChatPane } from './TicketChatPane'

function makeProvider(over: Partial<ProviderStatus> = {}): ProviderStatus {
  return {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'claude.exe',
    pathOverridden: false,
    version: '2.1.352',
    verifiedVersion: '2.1.352',
    versionVerified: true,
    auth: {
      state: 'loggedIn',
      method: 'subscription',
      plan: 'max',
      account: 'dev@example.com',
      detail: null,
      checkedAt: 1,
    },
    models: [
      {
        id: 'claude-opus-5-5',
        displayName: 'Opus 5.5',
        isDefault: true,
        efforts: ['low', 'medium', 'high'],
        defaultEffort: 'medium',
      },
      {
        id: 'claude-sonnet-5-5',
        displayName: 'Sonnet 5.5',
        isDefault: false,
        efforts: ['low', 'medium', 'high'],
        defaultEffort: 'medium',
      },
    ],
    profiles: [],
    loginCommand: 'claude login',
    installHint: 'npm i -g @anthropic-ai/claude-code',
    sandboxStatus: null,
    detectedAt: 1,
    ...over,
  }
}

function makeSession(over: Partial<Session> = {}): Session {
  return {
    id: 'sess-1',
    projectId: 'p1',
    ticketId: 't1',
    provider: 'claudeCode',
    profileId: null,
    model: 'claude-opus-5-5',
    effort: 'medium',
    mode: 'write',
    approvalMode: 'autoEdits',
    status: 'completed',
    statusCode: null,
    statusDetail: null,
    lastSeq: 4,
    steering: 'none',
    usage: { inputTokens: 1200, outputTokens: 450, cacheReadInputTokens: 900, totalTokens: 2550, reportedCostUsd: 0.04 },
    createdAt: 1000,
    startedAt: 1001,
    endedAt: 1500,
    queuePosition: null,
    cliSessionId: 'cli-1',
    ...over,
  }
}

function makeWorkflow(over: Partial<Workflow> = {}): Workflow {
  return {
    ticketId: 't1',
    projectId: 'p1',
    column: 'explain',
    substate: 'idle',
    reason: null,
    detail: null,
    revision: 2,
    budget: {
      planReviewUsed: 0,
      testingUsed: 0,
      codeReviewUsed: 0,
      implementationUsed: 0,
      limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 },
    },
    workspacePath: 'C:/wt/PROJ-42',
    workspaceMode: 'worktree',
    branch: 'PROJ-42-audit',
    codeProvider: 'claudeCode',
    codeModel: 'claude-opus-5-5',
    codeEffort: 'medium',
    reviewProvider: null,
    steps: [],
    acceptanceCriteria: null,
    plan: null,
    reviews: [],
    tests: [],
    allowedActions: ['startPlan', 'changeCode', 'changeScope'],
    ...over,
  }
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('buildChatTimeline', () => {
  it('merges persisted messages with monotonic live seq events, pairs tool calls, aggregates reasoning deltas, and avoids duplicates', () => {
    const messages: SessionMessage[] = [
      { id: 'm1', role: 'user', content: 'Inspect auth handler', seq: 1, seqLast: 1, status: 'complete', createdAt: 1000, completedAt: 1000 },
      { id: 'm2', role: 'assistant', content: 'Done reading auth handler.', seq: 5, seqLast: 5, status: 'complete', createdAt: 1005, completedAt: 1005 },
    ]
    const events: SessionEvent[] = [
      {
        seq: 2,
        type: 'reasoningDelta',
        at: 1001,
        data: { delta: 'Checking middleware chain...' },
      },
      {
        seq: 3,
        type: 'toolStarted',
        at: 1002,
        data: { callId: 'c1', name: 'Read', input: { file_path: 'src/auth.ts' } },
      },
      {
        seq: 4,
        type: 'toolCompleted',
        at: 1003,
        data: { callId: 'c1', name: 'Read', output: 'export function auth() {}', isError: false },
      },
      {
        seq: 5,
        type: 'textDelta',
        at: 1004,
        data: { delta: 'Done reading auth handler.' },
      },
      {
        seq: 6,
        type: 'textDelta',
        at: 1006,
        data: { delta: 'Follow-up streaming chunk' },
      },
    ]

    const timeline = buildChatTimeline(messages, events, true)
    expect(timeline.map((e) => e.kind)).toEqual(['user', 'reasoning', 'tool', 'assistant', 'assistant'])

    const reasoning = timeline[1]!
    expect(reasoning.kind).toBe('reasoning')
    if (reasoning.kind === 'reasoning') {
      expect(reasoning.text).toContain('Checking middleware chain')
    }

    const tool = timeline[2]!
    expect(tool.kind).toBe('tool')
    if (tool.kind === 'tool') {
      expect(tool.status).toBe('completed')
      expect(tool.summary).toContain('Read')
      expect(tool.summary).toContain('src/auth.ts')
      expect(tool.output).toBe('export function auth() {}')
    }

    // Persisted assistant message at seq 5 is not duplicated by the textDelta at seq 5.
    const assistantReplies = timeline.filter((e) => e.kind === 'assistant')
    expect(assistantReplies).toHaveLength(2)
    expect(assistantReplies[0]?.text).toBe('Done reading auth handler.')
    expect(assistantReplies[1]?.text).toBe('Follow-up streaming chunk')
    expect(assistantReplies[1]?.streaming).toBe(true)
  })

  it('aggregates >= 2 consecutive fileRead / search / commandRun rows into 1-line summary groups and consumes backend actionType', () => {
    const timeline = buildChatTimeline(
      [],
      [
        { seq: 1, type: 'reasoningDelta', at: 1000, data: { delta: 'Previous turn thought' } },
        { seq: 2, type: 'toolStarted', at: 1001, data: { callId: 'r1', name: 'Read', actionType: { kind: 'fileRead', path: 'a.ts' } } },
        { seq: 3, type: 'toolCompleted', at: 1002, data: { callId: 'r1', name: 'Read', output: 'ok' } },
        { seq: 4, type: 'toolStarted', at: 1003, data: { callId: 'r2', name: 'Read', actionType: { kind: 'fileRead', path: 'b.ts' } } },
        { seq: 5, type: 'toolCompleted', at: 1004, data: { callId: 'r2', name: 'Read', output: 'ok' } },
        { seq: 6, type: 'toolStarted', at: 1005, data: { callId: 'r3', name: 'Read', input: { file_path: 'c.ts' } } },
        { seq: 7, type: 'toolCompleted', at: 1006, data: { callId: 'r3', name: 'Read', output: 'ok' } },
        { seq: 8, type: 'toolStarted', at: 1007, data: { callId: 'r4', name: 'Read', input: { file_path: 'd.ts' } } },
        { seq: 9, type: 'toolCompleted', at: 1008, data: { callId: 'r4', name: 'Read', output: 'ok' } },
        { seq: 10, type: 'message', at: 1009, data: { text: 'Checked all 4 files.' } },
      ],
      false,
    )

    const display = buildDisplayTimeline(timeline)
    expect(display.map((d) => d.kind)).toEqual(['reasoning', 'toolGroup', 'assistant'])
    expect(display[0]?.kind === 'reasoning' && display[0].isPreviousTurn).toBe(true)
    expect(display[1]?.kind === 'toolGroup' && display[1].label).toBe('Read · 4 files')
  })
})

describe('ChatStream', () => {
  it('renders borderless assistant prose with action icons, expandable 1-line tool & reasoning rows, Explain ready CTA, and ApprovalCard', () => {
    const onMoveToPlan = vi.fn()
    const onRetryPrompt = vi.fn()
    const onOpenInTerminal = vi.fn()
    const onResolveApproval = vi.fn()
    const writeText = vi.fn(async () => undefined)
    vi.stubGlobal('navigator', { clipboard: { writeText } })

    const timeline = buildChatTimeline(
      [
        { id: 'u1', role: 'user', content: 'Summarize changes', seq: 1, seqLast: 1, status: 'complete', createdAt: 1000, completedAt: 1000 },
        { id: 'a1', role: 'assistant', content: 'Updated `auth.ts` with token rotation.', seq: 5, seqLast: 5, status: 'complete', createdAt: 1005, completedAt: 1005 },
      ],
      [
        { seq: 2, type: 'reasoningDelta', at: 1001, data: { delta: 'Verified token expiry checks.' } },
        { seq: 3, type: 'toolStarted', at: 1002, data: { callId: 't1', name: 'Bash', input: { command: 'npm test' } } },
        { seq: 4, type: 'toolCompleted', at: 1003, data: { callId: 't1', name: 'Bash', output: 'All 12 tests passed' } },
      ],
      false,
    )

    render(
      <ChatStream
        ticketId="t1"
        ticket={null}
        workflow={makeWorkflow({
          column: 'explain',
          substate: 'idle',
          explain: {
            id: 'exp-1',
            stepRunId: 'step-exp-1',
            ticketVersion: 1,
            revision: 1,
            summary: 'Adds audit logging to write routes.',
            questions: [],
            notes: [],
            createdAt: 1000,
          },
          allowedActions: ['startPlan'],
        })}
        realtime={null}
        session={makeSession()}
        timeline={timeline}
        pendingApprovals={[
          {
            sessionId: 'sess-1',
            approval: {
              requestId: 'req-1',
              toolName: 'Bash',
              description: 'Run integration suite',
              input: { command: 'npm run test:e2e' },
              reason: 'Manual permission mode requires approval.',
              canRemember: true,
              createdAt: 1006,
            },
          },
        ]}
        approvalBusyId={null}
        approvalError={null}
        workflowBusy={false}
        streamError={null}
        onMoveToPlan={onMoveToPlan}
        onRetryPrompt={onRetryPrompt}
        onOpenInTerminal={onOpenInTerminal}
        onResolveApproval={onResolveApproval}
      />,
    )

    // D16 Explain ready banner with explicit Move to Plan CTA.
    const explainBanner = screen.getByRole('region', { name: 'Explain ready' })
    expect(within(explainBanner).getByText('Adds audit logging to write routes.')).toBeInTheDocument()
    fireEvent.click(within(explainBanner).getByRole('button', { name: 'Move to Plan' }))
    expect(onMoveToPlan).toHaveBeenCalledTimes(1)

    // Inline ApprovalCard resolves cleanly.
    expect(screen.getByText(/The agent asks to use Bash/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Allow once' }))
    expect(onResolveApproval).toHaveBeenCalledWith('sess-1', 'req-1', 'once')

    // 1-line tool row expands input & output on click.
    const toolBtn = screen.getByRole('button', { name: /npm test/ })
    expect(toolBtn).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('All 12 tests passed')).not.toBeInTheDocument()
    fireEvent.click(toolBtn)
    expect(toolBtn).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('All 12 tests passed')).toBeInTheDocument()

    // 1-line reasoning row expands thinking text on click.
    const reasoningBtn = screen.getByRole('button', { name: /Verified token expiry checks/ })
    fireEvent.click(reasoningBtn)
    expect(reasoningBtn).toHaveAttribute('aria-expanded', 'true')

    // Borderless assistant message action icons (Copy, Retry, Open in terminal).
    fireEvent.click(screen.getByRole('button', { name: 'Copy reply' }))
    expect(writeText).toHaveBeenCalledWith('Updated `auth.ts` with token rotation.')
    fireEvent.click(screen.getByRole('button', { name: 'Retry prompt' }))
    expect(onRetryPrompt).toHaveBeenCalledWith('Summarize changes')
    fireEvent.click(screen.getByRole('button', { name: 'Open in terminal' }))
    expect(onOpenInTerminal).toHaveBeenCalledTimes(1)
  })

  it('renders exactly one LiveStepStream when a workflow step is running', () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json({ events: [] }))))

    render(
      <ChatStream
        ticketId="t1"
        ticket={null}
        workflow={makeWorkflow({
          column: 'implement',
          substate: 'running',
          steps: [
            {
              id: 'step-1',
              step: 'implement',
              attempt: 1,
              revision: 1,
              ticketVersion: 1,
              planVersion: 1,
              status: 'running',
              sessionId: 'sess-step-1',
              note: null,
              outcomeCode: null,
              outcomeDetail: null,
              startedAt: 1000,
              endedAt: null,
              openFindings: [],
              findingResponses: [],
            },
          ],
          allowedActions: ['cancel'],
        })}
        realtime={null}
        session={null}
        timeline={[]}
        pendingApprovals={[]}
        approvalBusyId={null}
        approvalError={null}
        workflowBusy={false}
        streamError={null}
      />,
    )

    expect(screen.getAllByRole('region', { name: 'Live Implement output' })).toHaveLength(1)
  })

  it('renders calm authExpired card with Sign in as primary CTA, Retry as secondary, and keeps ticket brief header visible with 0 turns', () => {
    const onRunWorkflowAction = vi.fn()

    render(
      <ChatStream
        ticketId="t1"
        ticket={{
          id: 't1',
          projectId: 'p1',
          issueKey: 'DSDR-2469',
          title: '[Equifax Kount Canada] Update FirstName matching logic',
          type: 'Story',
          priority: 'High',
          labels: [],
          jiraStatus: 'In Progress',
          jiraUrl: null,
          column: 'explain',
          substate: 'blocked',
          version: 1,
          description: 'Normalize accented FirstName values before matching.',
          acFound: true,
          acceptanceCriteria: [],
          versions: [],
          lastRefreshedAt: 1,
          createdAt: 1,
          links: [],
          commentCount: 0,
        }}
        workflow={makeWorkflow({
          column: 'explain',
          substate: 'blocked',
          reason: 'authExpired',
          signInRestored: false,
          detail: 'Failed to authenticate: OAuth session expired and could not be refreshed',
          allowedActions: ['retry'],
        })}
        realtime={null}
        session={null}
        timeline={[]}
        pendingApprovals={[]}
        approvalBusyId={null}
        approvalError={null}
        workflowBusy={false}
        streamError={null}
        onRunWorkflowAction={onRunWorkflowAction}
      />,
    )

    // Ticket brief header remains visible with 0 turns (no dead void).
    const brief = screen.getByTestId('chat-ticket-brief-header')
    expect(brief).toHaveTextContent('DSDR-2469')
    expect(brief).toHaveTextContent('[Equifax Kount Canada] Update FirstName matching logic')

    // Sign in is PRIMARY CTA (bg-primary) and Retry is SECONDARY (bg-card), styled calmly inline.
    const authCard = screen.getByTestId('auth-expired-card')
    const signInBtn = within(authCard).getByRole('button', { name: 'Sign in' })
    const retryBtn = within(authCard).getByRole('button', { name: 'Retry' })
    expect(signInBtn.className).toContain('bg-primary')
    expect(retryBtn.className).not.toContain('bg-primary')

    fireEvent.click(retryBtn)
    expect(onRunWorkflowAction).toHaveBeenCalledWith('retry')
  })
})

describe('ModelEffortPopover & PermissionModePopover', () => {
  it('opens Claude-style Model + Effort popover, expands Effort and More models, emits selection, and closes on Escape', () => {
    const onChange = vi.fn()

    render(
      <ModelEffortPopover
        provider="claudeCode"
        providers={[makeProvider()]}
        model="claude-opus-5-5"
        effort="medium"
        onChange={onChange}
      />,
    )

    const trigger = screen.getByRole('button', { name: 'Model Opus 5.5, effort Medium' })
    expect(trigger).toHaveTextContent('Opus 5.5')
    expect(trigger).toHaveTextContent('Medium')

    fireEvent.click(trigger)
    const dialog = screen.getByRole('dialog', { name: 'Model and effort' })
    expect(within(dialog).getByText('Opus 5.5')).toBeInTheDocument()
    expect(within(dialog).getByText('Max')).toBeInTheDocument()
    expect(within(dialog).getByText('For complex work and everyday tasks')).toBeInTheDocument()

    // Expand Effort -> pick High.
    fireEvent.click(within(dialog).getByRole('button', { name: /Effort/ }))
    fireEvent.click(within(dialog).getByRole('radio', { name: /High/ }))
    expect(onChange).toHaveBeenCalledWith({
      provider: 'claudeCode',
      model: 'claude-opus-5-5',
      effort: 'high',
    })

    // Reopen -> expand More models -> pick Sonnet 5.5.
    fireEvent.click(trigger)
    const dialog2 = screen.getByRole('dialog', { name: 'Model and effort' })
    fireEvent.click(within(dialog2).getByRole('button', { name: /More models/ }))
    fireEvent.click(within(dialog2).getByRole('button', { name: /Sonnet 5\.5/ }))
    expect(onChange).toHaveBeenCalledWith({
      provider: 'claudeCode',
      model: 'claude-sonnet-5-5',
      effort: 'medium',
    })

    // Escape closes popover and restores focus to trigger.
    fireEvent.click(trigger)
    expect(screen.getByRole('dialog', { name: 'Model and effort' })).toBeInTheDocument()
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: 'Model and effort' })).not.toBeInTheDocument()
    expect(trigger).toHaveFocus()
  })

  it('strips redundant parenthesized slug and leading Claude prefix so model renders cleanly as Opus 5.5', () => {
    render(
      <ModelEffortPopover
        provider="claudeCode"
        providers={[
          makeProvider({
            models: [
              {
                id: 'claude-opus-5-5',
                displayName: 'Claude Opus 5.5 (claude-opus-5-5)',
                isDefault: true,
                efforts: ['low', 'medium', 'high'],
                defaultEffort: 'medium',
              },
            ],
          }),
        ]}
        model="Claude Opus 5.5 (claude-opus-5-5)"
        effort="medium"
        onChange={vi.fn()}
      />,
    )

    const trigger = screen.getByRole('button', { name: 'Model Opus 5.5, effort Medium' })
    expect(trigger).toHaveTextContent('Opus 5.5')
    expect(trigger).not.toHaveTextContent('claude-opus-5-5')
  })

  it('opens Claude-style Permission mode popover with Manual vs Auto and optional Full access', () => {
    const onSelect = vi.fn()

    const { rerender } = render(
      <PermissionModePopover mode="autoEdits" onSelect={onSelect} />,
    )

    const trigger = screen.getByRole('button', { name: /Permission mode: Auto/ })
    fireEvent.click(trigger)

    const dialog = screen.getByRole('dialog', { name: 'Permission mode' })
    expect(within(dialog).getByText('Permission mode')).toBeInTheDocument()
    expect(within(dialog).getByText('Asks before using new tools or editing workspace files.')).toBeInTheDocument()
    expect(within(dialog).getByText('Runs edits on its own and pauses to ask if anything looks unsafe.')).toBeInTheDocument()

    // Selecting Manual maps cleanly to backend ApprovalMode 'ask'.
    fireEvent.click(within(dialog).getByRole('radio', { name: /Manual/ }))
    expect(onSelect).toHaveBeenCalledWith('ask')

    // Selecting Full access maps to 'fullAccess'.
    fireEvent.click(trigger)
    fireEvent.click(screen.getByRole('radio', { name: /Full access/ }))
    expect(onSelect).toHaveBeenCalledWith('fullAccess')

    // Read-only lock (Ask intent) renders non-interactive Read-only badge.
    rerender(<PermissionModePopover mode="readOnly" readOnlyLocked onSelect={onSelect} />)
    expect(screen.getByLabelText('Permission mode: Read-only')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Permission mode/ })).not.toBeInTheDocument()
  })
})

describe('ChatComposer', () => {
  it('renders 2-tier unified composer card with diff summary, stats slot, Open in CLI icon, queued follow-up banner, + menu, and Stop/Queue buttons', () => {
    const onSend = vi.fn()
    const onStop = vi.fn()
    const onCancelQueuedMessage = vi.fn()
    const onFocusChanges = vi.fn()
    const onFocusTerminal = vi.fn()
    const onIntentChange = vi.fn()
    const onInsertTicketBrief = vi.fn()
    const onContinueFromTerminal = vi.fn()

    const { rerender } = render(
      <ChatComposer
        ticketId="t1"
        sessionId="sess-1"
        provider="claudeCode"
        providers={[makeProvider()]}
        model="claude-opus-5-5"
        effort="medium"
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 2, linesAdded: 61, linesRemoved: 3 }}
        tokenUsage={{ inputTokens: 1200, outputTokens: 450, totalTokens: 1650 }}
        contextPercent={34}
        streaming={false}
        busy={false}
        canInsertBrief
        hasActiveTerminal
        queuedMessages={[{ id: 'q1', text: 'Also add snapshot tests', createdAt: 2000 }]}
        onSend={onSend}
        onStop={onStop}
        onCancelQueuedMessage={onCancelQueuedMessage}
        onIntentChange={onIntentChange}
        onInsertTicketBrief={onInsertTicketBrief}
        onContinueFromTerminal={onContinueFromTerminal}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={vi.fn()}
        onFocusChanges={onFocusChanges}
        onFocusTerminal={onFocusTerminal}
        renderStatsTrigger={({ ticketId, sessionId }) => (
          <button type="button" data-testid="custom-stats-slot">
            Stats {ticketId}:{sessionId}
          </button>
        )}
      />,
    )

    // Queued follow-up banner renders with Cancel action.
    const queueBanner = screen.getByTestId('queued-followup-banner')
    expect(queueBanner).toHaveTextContent('Also add snapshot tests')
    fireEvent.click(within(queueBanner).getByRole('button', { name: 'Cancel queued message' }))
    expect(onCancelQueuedMessage).toHaveBeenCalledWith('q1')

    // Tier 1 diff summary shows exact counts and focuses Changes.
    const diffPill = screen.getByRole('button', { name: 'View 2 files changed' })
    expect(diffPill).toHaveTextContent('2 files changed')
    expect(diffPill).toHaveTextContent('+61')
    expect(diffPill).toHaveTextContent('-3')
    fireEvent.click(diffPill)
    expect(onFocusChanges).toHaveBeenCalledTimes(1)

    // Stats slot receives ticketId/sessionId for integration.
    expect(screen.getByTestId('custom-stats-slot')).toHaveTextContent('Stats t1:sess-1')

    // Compact Open in CLI icon button (no redundant "Terminal" text pill).
    const cliBtn = screen.getByRole('button', { name: 'Open in CLI' })
    expect(cliBtn).toHaveTextContent('')
    fireEvent.click(cliBtn)
    expect(onFocusTerminal).toHaveBeenCalledTimes(1)

    // + menu exposes Insert ticket brief, Continue terminal in chat, and D8 intent options.
    fireEvent.click(screen.getByRole('button', { name: 'Prompt options and intent' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Insert ticket brief' }))
    expect(onInsertTicketBrief).toHaveBeenCalledTimes(1)

    fireEvent.click(screen.getByRole('button', { name: 'Prompt options and intent' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Continue terminal in chat' }))
    expect(onContinueFromTerminal).toHaveBeenCalledTimes(1)

    fireEvent.click(screen.getByRole('button', { name: 'Prompt options and intent' }))
    fireEvent.click(screen.getByRole('menuitemradio', { name: /Ask/ }))
    expect(onIntentChange).toHaveBeenCalledWith('ask')

    // Typing and pressing Enter sends the message.
    const textarea = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(textarea, { target: { value: 'Add unit tests for mapper' } })
    fireEvent.keyDown(textarea, { key: 'Enter' })
    expect(onSend).toHaveBeenCalledWith('Add unit tests for mapper')

    // Streaming switches primary button to Stop (and shows Queue when text is entered).
    rerender(
      <ChatComposer
        ticketId="t1"
        sessionId="sess-1"
        provider="claudeCode"
        providers={[makeProvider()]}
        model="claude-opus-5-5"
        effort="medium"
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={{ inputTokens: 1200, outputTokens: 450, totalTokens: 1650 }}
        contextPercent={34}
        streaming
        busy={false}
        onSend={onSend}
        onStop={onStop}
        onIntentChange={onIntentChange}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={vi.fn()}
        onFocusChanges={onFocusChanges}
        onFocusTerminal={onFocusTerminal}
      />,
    )

    // Built-in fallback stats pill renders when renderStatsTrigger is omitted.
    expect(screen.getByRole('button', { name: /Session statistics:/ })).toHaveTextContent('1.6k · 34%')
    fireEvent.click(screen.getByRole('button', { name: 'Stop response' }))
    expect(onStop).toHaveBeenCalledTimes(1)
  })

  it('supports Full access for ACP Gemini CLI and locks Read-only for legacy Gemini CLI (D15)', () => {
    const onApprovalModeChange = vi.fn()
    const acpGemini = makeProvider({
      kind: 'geminiCli',
      displayName: 'Gemini CLI',
      supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess'],
    })
    const legacyGemini = makeProvider({
      kind: 'geminiCli',
      displayName: 'Gemini CLI',
      supportedApprovalModes: ['readOnly'],
    })

    const { rerender } = render(
      <ChatComposer
        ticketId="t1"
        sessionId="sess-1"
        provider="geminiCli"
        providers={[acpGemini]}
        model="gemini-2.5-pro"
        effort={null}
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={null}
        contextPercent={null}
        streaming={false}
        busy={false}
        onSend={vi.fn()}
        onIntentChange={vi.fn()}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={onApprovalModeChange}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // ACP Gemini CLI 0.74.0+ exposes Full access in the permission popover.
    fireEvent.click(screen.getByRole('button', { name: /Permission mode: Auto/ }))
    const dialog = screen.getByRole('dialog', { name: 'Permission mode' })
    fireEvent.click(within(dialog).getByRole('radio', { name: /Full access/ }))
    expect(onApprovalModeChange).toHaveBeenCalledWith('fullAccess')

    // Legacy Gemini CLI without --acp locks the permission control to non-interactive Read-only.
    rerender(
      <ChatComposer
        ticketId="t1"
        sessionId="sess-1"
        provider="geminiCli"
        providers={[legacyGemini]}
        model="gemini-2.5-pro"
        effort={null}
        approvalMode="readOnly"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={null}
        contextPercent={null}
        streaming={false}
        busy={false}
        onSend={vi.fn()}
        onIntentChange={vi.fn()}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={onApprovalModeChange}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    expect(screen.getByLabelText('Permission mode: Read-only')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Permission mode/ })).not.toBeInTheDocument()
  })
})

describe('TicketChatPane integration', () => {
  it('calls PATCH /settings for mid-session model/effort switches and gates Full access behind D15 confirmation before PATCH /approval-mode', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = []
    const activeSession = makeSession({ id: 'sess-live', status: 'idle', approvalMode: 'autoEdits' })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? (JSON.parse(String(init.body)) as unknown) : undefined
        calls.push({ method, url, body })

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              fullAccessConfirmed: false,
              fullAccessConfirmedAt: null,
              providers: [
                {
                  provider: 'claudeCode',
                  approvalMode: 'autoEdits',
                  supportedModes: ['ask', 'autoEdits', 'fullAccess'],
                  updatedAt: 1,
                },
              ],
            }),
          )
        }

        if (url.endsWith('/tickets/t1')) {
          return Promise.resolve(
            Response.json({
              id: 't1',
              projectId: 'p1',
              issueKey: 'PROJ-42',
              title: 'Add audit trail',
              type: 'Story',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'In Progress',
              jiraUrl: null,
              column: 'implement',
              substate: 'idle',
              version: 1,
              description: 'Audit write calls.',
              acFound: true,
              acceptanceCriteria: [{ key: 'AC-1', text: 'Record writes', state: 'active' }],
              versions: [],
              lastRefreshedAt: 1,
              createdAt: 1,
              links: [],
              commentCount: 0,
            }),
          )
        }

        if (url.endsWith('/tickets/t1/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ column: 'implement', substate: 'idle' })))
        }

        if (url.endsWith('/tickets/t1/sessions')) {
          return Promise.resolve(Response.json([activeSession]))
        }

        if (url.endsWith('/sessions/sess-live')) {
          return Promise.resolve(Response.json({ session: activeSession, messages: [], events: [] }))
        }

        if (method === 'PATCH' && url.endsWith('/sessions/sess-live/settings')) {
          return Promise.resolve(Response.json({ ...activeSession, model: 'claude-opus-5-5', effort: 'high' }))
        }

        if (method === 'PATCH' && url.endsWith('/tickets/t1/workflow/models')) {
          return Promise.resolve(Response.json(makeWorkflow({ codeModel: 'claude-opus-5-5', codeEffort: 'high' })))
        }

        if (method === 'PATCH' && url.endsWith('/sessions/sess-live/approval-mode')) {
          return Promise.resolve(Response.json({ ...activeSession, approvalMode: 'fullAccess' }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t1"
        realtime={null}
        diffStats={{ filesChanged: 1, linesAdded: 12, linesRemoved: 2 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    await waitFor(() =>
      expect(calls.some((c) => c.url.endsWith('/sessions/sess-live'))).toBe(true),
    )

    // Mid-session effort switch calls PATCH /api/sessions/sess-live/settings.
    fireEvent.click(screen.getByRole('button', { name: 'Model Opus 5.5, effort Medium' }))
    fireEvent.click(screen.getByRole('button', { name: /Effort/ }))
    fireEvent.click(screen.getByRole('radio', { name: /High/ }))

    await waitFor(() =>
      expect(calls).toContainEqual({
        method: 'PATCH',
        url: '/api/sessions/sess-live/settings',
        body: { model: 'claude-opus-5-5', effort: 'high' },
      }),
    )

    // Selecting Full access opens D15 confirmation dialog before calling PATCH /approval-mode.
    fireEvent.click(screen.getByRole('button', { name: /Permission mode: Auto/ }))
    fireEvent.click(screen.getByRole('radio', { name: /Full access/ }))

    const confirmDialog = await screen.findByRole('alertdialog')
    expect(calls.some((c) => c.url.endsWith('/approval-mode'))).toBe(false)

    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Enable Full access' }))

    await waitFor(() =>
      expect(calls).toContainEqual({
        method: 'PATCH',
        url: '/api/sessions/sess-live/approval-mode',
        body: { approvalMode: 'fullAccess', confirmFullAccess: true },
      }),
    )

    // SessionStatsTrigger is wired by default in non-compact mode and opens the Session statistics popover.
    const statsTrigger = screen.getByTestId('session-stats-trigger')
    fireEvent.click(statsTrigger)
    expect(await screen.findByRole('dialog', { name: 'Session statistics' })).toBeInTheDocument()
  })

  it('persists per-ticket composer draft to localStorage (debounced) and cancels queued follow-up messages restoring text into composer', async () => {
    localStorage.clear()
    const calls: Array<{ method: string; url: string }> = []
    const runningSession = makeSession({ id: 'sess-queue', status: 'running', approvalMode: 'autoEdits' })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push({ method, url })

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-draft')) {
          return Promise.resolve(
            Response.json({
              id: 't-draft',
              projectId: 'p1',
              issueKey: 'DSDR-2470',
              title: 'Queue follow-up test',
              type: 'Story',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'In Progress',
              jiraUrl: null,
              column: 'implement',
              substate: 'running',
              version: 1,
              description: '',
              acFound: false,
              acceptanceCriteria: [],
              versions: [],
              lastRefreshedAt: 1,
              createdAt: 1,
              links: [],
              commentCount: 0,
            }),
          )
        }

        if (url.endsWith('/tickets/t-draft/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-draft', column: 'implement', substate: 'running' })))
        }

        if (url.endsWith('/tickets/t-draft/sessions')) {
          return Promise.resolve(Response.json([runningSession]))
        }

        if (url.endsWith('/sessions/sess-queue')) {
          return Promise.resolve(Response.json({ session: runningSession, messages: [], events: [] }))
        }

        if (method === 'GET' && url.endsWith('/sessions/sess-queue/queue')) {
          return Promise.resolve(
            Response.json([{ id: 'q-msg-1', seq: 9, text: 'Run integration checks next', createdAt: 2000 }]),
          )
        }

        if (method === 'DELETE' && url.endsWith('/sessions/sess-queue/queue/q-msg-1')) {
          return Promise.resolve(Response.json({ id: 'q-msg-1', text: 'Run integration checks next' }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-draft"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // Queued follow-up banner hydrates from GET /api/sessions/{id}/queue.
    const banner = await screen.findByTestId('queued-followup-banner')
    expect(banner).toHaveTextContent('Run integration checks next')

    // Cancelling calls DELETE /api/sessions/{id}/queue/{messageId} and restores text into composer + persists draft!
    fireEvent.click(within(banner).getByRole('button', { name: 'Cancel queued message' }))
    await waitFor(() =>
      expect(calls).toContainEqual({ method: 'DELETE', url: '/api/sessions/sess-queue/queue/q-msg-1' }),
    )

    const textarea = screen.getByRole('textbox', { name: 'Message to agent' }) as HTMLTextAreaElement
    await waitFor(() => expect(textarea.value).toBe('Run integration checks next'))
    await waitFor(() => expect(localStorage.getItem('kanbanshift.chatDraft.t-draft')).toBe('Run integration checks next'))
  })
})
