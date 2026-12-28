import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { Session, SessionEvent, SessionMessage } from '../agents/sessionApi'
import { refreshWorkflowCards } from '../board/useWorkflowCards'
import type { ProviderStatus } from '../providers/providerApi'
import { StartTicketModal } from '../workflow/StartTicketModal'
import type { Workflow } from '../workflow/workflowApi'
import { ChatComposer } from './ChatComposer'
import { ChatDock } from './ChatDock'
import { ChatStream } from './ChatStream'
import { buildChatTimeline, buildDisplayTimeline, buildMultiSessionTimeline } from './chatStreamModel'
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
        id: 'claude-opus-5-6',
        displayName: 'Opus 5.6',
        isDefault: true,
        efforts: ['low', 'medium', 'high'],
        defaultEffort: 'medium',
      },
      {
        id: 'claude-sonnet-5-6',
        displayName: 'Sonnet 5.6',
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
    model: 'claude-opus-5-6',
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
      testingUsed: 0,
      codeReviewUsed: 0,
      implementationUsed: 0,
      limits: { testing: 3, codeReview: 3, implementation: 5 },
    },
    workspacePath: 'C:/wt/PROJ-42',
    workspaceMode: 'worktree',
    branch: 'PROJ-42-audit',
    codeProvider: 'claudeCode',
    codeModel: 'claude-opus-5-6',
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

  it('folds the tool calls between two messages into one line and consumes backend actionType', () => {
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
    expect(display[1]?.kind === 'toolGroup' && display[1].label).toBe('Read 4 files')
  })
})

describe('ChatStream', () => {
  it('renders borderless assistant prose with action icons, expandable 1-line tool & reasoning rows', () => {
    const onRetryPrompt = vi.fn()
    const onOpenInTerminal = vi.fn()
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
        workflow={null}
        realtime={null}
        session={makeSession()}
        timeline={timeline}
        workflowBusy={false}
        onRetryPrompt={onRetryPrompt}
        onOpenInTerminal={onOpenInTerminal}
      />,
    )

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
        workflowBusy={false}
      />,
    )

    expect(screen.getAllByRole('region', { name: 'Live Implement output' })).toHaveLength(1)
  })

  it('keeps the ticket brief visible while the chat has no messages', () => {
    render(
      <ChatStream
        ticketId="t1"
        ticket={{
          id: 't1',
          projectId: 'p1',
          issueKey: 'SHOP-1052',
          title: '[Storefront] Show the delivery date in the cart',
          type: 'Story',
          priority: 'High',
          labels: [],
          jiraStatus: 'In Progress',
          jiraUrl: null,
          column: 'explain',
          substate: 'blocked',
          version: 1,
          description: 'Show the expected delivery date under each cart item.',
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
        workflowBusy={false}
      />,
    )

    // Ticket brief header remains visible with 0 turns (no dead void).
    const brief = screen.getByTestId('chat-ticket-brief-header')
    expect(brief).toHaveTextContent('SHOP-1052')
    expect(brief).toHaveTextContent('[Storefront] Show the delivery date in the cart')
  })
})

describe('ModelEffortPopover & PermissionModePopover', () => {
  it('opens Model and reasoning popover with Provider, Model and only supported Reasoning efforts, applies selection, shows pending Next badge, and closes on Escape', () => {
    const onChange = vi.fn()
    const codexProvider = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      models: [
        {
          id: 'gpt-5.4',
          displayName: 'GPT-5.4',
          isDefault: true,
          efforts: ['medium', 'high'],
          defaultEffort: 'high',
        },
      ],
    })
    const geminiProvider = makeProvider({
      kind: 'geminiCli',
      displayName: 'Gemini CLI',
      models: [
        {
          id: 'gemini-4-neon',
          displayName: 'Gemini 4 Neon',
          isDefault: true,
          efforts: [],
        },
      ],
    })

    const { rerender } = render(
      <ModelEffortPopover
        provider="claudeCode"
        providers={[makeProvider(), codexProvider, geminiProvider]}
        model="claude-opus-5-6"
        effort="medium"
        onChange={onChange}
      />,
    )

    const trigger = screen.getByRole('button', { name: 'Model Opus 5.6, effort Medium' })
    expect(trigger).toHaveTextContent('Opus 5.6')
    expect(trigger).toHaveTextContent('Medium')

    fireEvent.click(trigger)
    const dialog = screen.getByRole('dialog', { name: 'Model and reasoning' })
    expect(dialog.className).toContain('left-0')
    expect(dialog.className).not.toContain('right-0')

    // Pick Sonnet 5.6 + High and Apply.
    fireEvent.click(within(dialog).getByRole('radio', { name: /Sonnet 5\.6/ }))
    fireEvent.click(within(dialog).getByRole('radio', { name: 'High' }))
    fireEvent.click(within(dialog).getByRole('button', { name: 'Apply' }))
    expect(onChange).toHaveBeenCalledWith({
      provider: 'claudeCode',
      model: 'claude-sonnet-5-6',
      effort: 'high',
    })

    // Switching to Codex shows ONLY its supported efforts (Medium, High — not Low).
    fireEvent.click(trigger)
    const dialog2 = screen.getByRole('dialog', { name: 'Model and reasoning' })
    fireEvent.click(within(dialog2).getByRole('radio', { name: 'Codex' }))
    const reasoningGroup = within(dialog2).getByRole('radiogroup', { name: 'Reasoning' })
    expect(within(reasoningGroup).getByRole('radio', { name: 'Medium' })).toBeInTheDocument()
    expect(within(reasoningGroup).getByRole('radio', { name: 'High' })).toBeInTheDocument()
    expect(within(reasoningGroup).queryByRole('radio', { name: 'Low' })).not.toBeInTheDocument()

    // Switching to a model with no efforts hides the Reasoning group.
    fireEvent.click(within(dialog2).getByRole('radio', { name: 'Gemini CLI' }))
    expect(within(dialog2).queryByRole('radiogroup', { name: 'Reasoning' })).not.toBeInTheDocument()

    // Escape closes popover without applying and restores focus to trigger.
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: 'Model and reasoning' })).not.toBeInTheDocument()
    expect(trigger).toHaveFocus()
    expect(onChange).toHaveBeenCalledTimes(1)

    // Pending Next badge shows alongside the current model while a turn runs.
    rerender(
      <ModelEffortPopover
        provider="claudeCode"
        providers={[makeProvider(), codexProvider]}
        model="claude-opus-5-6"
        effort="medium"
        pendingNext={{ provider: 'codex', model: 'gpt-5.4', effort: 'high' }}
        onChange={onChange}
      />,
    )
    expect(screen.getByTestId('pending-lead-badge')).toHaveTextContent('Next: Codex · GPT-5.4 · High')
  })

  it('strips redundant parenthesized slug and leading Claude prefix so model renders cleanly as Opus 5.6', () => {
    render(
      <ModelEffortPopover
        provider="claudeCode"
        providers={[
          makeProvider({
            models: [
              {
                id: 'claude-opus-5-6',
                displayName: 'Claude Opus 5.6 (claude-opus-5-6)',
                isDefault: true,
                efforts: ['low', 'medium', 'high'],
                defaultEffort: 'medium',
              },
            ],
          }),
        ]}
        model="Claude Opus 5.6 (claude-opus-5-6)"
        effort="medium"
        onChange={vi.fn()}
      />,
    )

    const trigger = screen.getByRole('button', { name: 'Model Opus 5.6, effort Medium' })
    expect(trigger).toHaveTextContent('Opus 5.6')
    expect(trigger).not.toHaveTextContent('claude-opus-5-6')
  })

  it('opens Claude-style Permission mode popover with Manual vs Auto and optional Full access', () => {
    const onSelect = vi.fn()

    const { rerender } = render(
      <PermissionModePopover mode="autoEdits" onSelect={onSelect} />,
    )

    const trigger = screen.getByRole('button', { name: /Permission mode: Auto/ })
    fireEvent.click(trigger)

    const dialog = screen.getByRole('dialog', { name: 'Permission mode' })
    expect(dialog.className).toContain('left-0')
    expect(dialog.className).not.toContain('right-0')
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

describe('ChatDock', () => {
  it('shows the Explain failure and a recovery action before opening ticket logs', () => {
    const onOpenLogs = vi.fn()
    const onRunAction = vi.fn()
    const detail = "Explain expected 'summary' to be a string."
    render(
      <ChatDock
        workflow={makeWorkflow({ column: 'explain', substate: 'blocked', reason: 'invalidStructuredOutput', detail, allowedActions: ['retry'] })}
        workflowBusy={false}
        pendingApprovals={[]}
        approvalBusyId={null}
        approvalError={null}
        failure={null}
        busy={false}
        error={null}
        notice={null}
        onOpenLogs={onOpenLogs}
        onResolveApproval={vi.fn()}
        onStopStep={vi.fn()}
        onRunAction={onRunAction}
        onOpenTab={vi.fn()}
        onRetryFailed={vi.fn()}
        onSwitchAfterFailure={vi.fn()}
        onDismissNotice={vi.fn()}
      />,
    )

    const stopped = within(screen.getByRole('region', { name: 'Step stopped' }))
    expect(stopped.getByText(detail)).toBeInTheDocument()
    expect(stopped.getByText(/choose another model/)).toBeInTheDocument()
    fireEvent.click(stopped.getByRole('button', { name: 'View logs' }))
    expect(onOpenLogs).toHaveBeenCalledOnce()
    fireEvent.click(stopped.getByRole('button', { name: 'Retry' }))
    expect(onRunAction).toHaveBeenCalledWith('retry')
  })
})

describe('ChatComposer', () => {
  it('renders 2-tier unified composer card with diff summary, stats slot, Open in CLI icon, queued follow-up banner, + menu, and Stop button', () => {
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
        model="claude-opus-5-6"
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
    fireEvent.change(textarea, { target: { value: 'Add unit tests for the cart' } })
    fireEvent.keyDown(textarea, { key: 'Enter' })
    expect(onSend).toHaveBeenCalledWith('Add unit tests for the cart')

    // Streaming switches the primary button to Stop, and Send comes back when text is entered.
    rerender(
      <ChatComposer
        ticketId="t1"
        sessionId="sess-1"
        provider="claudeCode"
        providers={[makeProvider()]}
        model="claude-opus-5-6"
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
        model="gemini-4-neon"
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
        model="gemini-4-neon"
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
  it('calls PATCH /settings for mid-session model/effort switches and asks once before Full access, which then applies to the whole ticket (D15)', async () => {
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
          return Promise.resolve(Response.json({ ...activeSession, model: 'claude-opus-5-6', effort: 'high' }))
        }

        if (method === 'PUT' && url.endsWith('/tickets/t1/workflow/models')) {
          return Promise.resolve(Response.json(makeWorkflow({ codeModel: 'claude-opus-5-6', codeEffort: 'high' })))
        }

        if (method === 'PUT' && url.endsWith('/tickets/t1/approval-mode')) {
          return Promise.resolve(Response.json({ approvalMode: 'fullAccess' }))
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

    // Mid-session effort switch calls PATCH /api/sessions/sess-live/settings when workflow.lead is not set.
    fireEvent.click(screen.getByRole('button', { name: 'Model Opus 5.6, effort Medium' }))
    const modelDialog = screen.getByRole('dialog', { name: 'Model and reasoning' })
    fireEvent.click(within(modelDialog).getByRole('radio', { name: 'High' }))
    fireEvent.click(within(modelDialog).getByRole('button', { name: 'Apply' }))

    await waitFor(() =>
      expect(calls).toContainEqual({
        method: 'PATCH',
        url: '/api/sessions/sess-live/settings',
        body: { model: 'claude-opus-5-6', effort: 'high' },
      }),
    )

    // Selecting Full access opens the D15 confirmation dialog before anything is saved.
    fireEvent.click(screen.getByRole('button', { name: /Permission mode: Auto/ }))
    fireEvent.click(screen.getByRole('radio', { name: /Full access/ }))

    const confirmDialog = await screen.findByRole('alertdialog')
    expect(calls.some((c) => c.method !== 'GET' && c.url.endsWith('/approval-mode'))).toBe(false)

    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Enable Full access' }))

    await waitFor(() =>
      expect(calls).toContainEqual({
        method: 'PUT',
        url: '/api/tickets/t1/approval-mode',
        body: { provider: 'claudeCode', approvalMode: 'fullAccess', confirmFullAccess: true },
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
              issueKey: 'SHOP-1053',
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

  it('preserves composer draft on send failure and Full-Access confirmation gate, and clears draft only once accepted', async () => {
    localStorage.clear()
    let sendAttempt = 0
    let sessionHydrated = false
    const activeSession = makeSession({ id: 'sess-err', status: 'idle', approvalMode: 'fullAccess' })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              fullAccessConfirmed: false,
              providers: [
                {
                  provider: 'claudeCode',
                  approvalMode: 'fullAccess',
                  supportedModes: ['ask', 'autoEdits', 'fullAccess'],
                  updatedAt: 1,
                },
              ],
            }),
          )
        }

        if (url.endsWith('/tickets/t-err')) {
          return Promise.resolve(Response.json({ id: 't-err', projectId: 'p1', issueKey: 'PROJ-99', title: 'Draft preserve' }))
        }

        if (url.endsWith('/tickets/t-err/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-err', column: 'implement', substate: 'idle' })))
        }

        if (method === 'GET' && url.endsWith('/tickets/t-err/sessions')) {
          return Promise.resolve(Response.json([activeSession]))
        }

        if (method === 'GET' && url.endsWith('/sessions/sess-err')) {
          sessionHydrated = true
          return Promise.resolve(Response.json({ session: activeSession, messages: [], events: [] }))
        }

        if (method === 'GET' && url.endsWith('/sessions/sess-err/queue')) {
          return Promise.resolve(Response.json([]))
        }

        if (method === 'POST' && url.endsWith('/sessions/sess-err/messages')) {
          sendAttempt += 1

          if (sendAttempt === 1) {
            return Promise.resolve(
              new Response(JSON.stringify({ code: 'internal_error', error: 'Temporary backend failure' }), {
                status: 500,
                headers: { 'Content-Type': 'application/json' },
              }),
            )
          }

          if (sendAttempt === 2) {
            return Promise.resolve(
              new Response(JSON.stringify({ code: 'full_access_confirmation_required', error: 'Confirm full access' }), {
                status: 409,
                headers: { 'Content-Type': 'application/json' },
              }),
            )
          }

          return Promise.resolve(Response.json(activeSession))
        }

        if (method === 'PATCH' && url.endsWith('/sessions/sess-err/approval-mode')) {
          return Promise.resolve(Response.json(activeSession))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-err"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    await waitFor(() => expect(sessionHydrated).toBe(true))
    const textarea = screen.getByRole('textbox', { name: 'Message to agent' }) as HTMLTextAreaElement
    fireEvent.change(textarea, { target: { value: 'Keep my typed prompt safe' } })

    // Attempt 1 fails (500): draft remains in textarea!
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))
    await waitFor(() => expect(screen.getByText('Temporary backend failure')).toBeInTheDocument())
    expect(textarea.value).toBe('Keep my typed prompt safe')

    // Attempt 2 triggers full_access_confirmation_required: dialog opens and draft stays intact on Cancel.
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(textarea.value).toBe('Keep my typed prompt safe')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    expect(textarea.value).toBe('Keep my typed prompt safe')

    // Attempt 3 succeeds (accepted): draft clears from textarea and localStorage!
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))
    await waitFor(() => expect(textarea.value).toBe(''))
    expect(localStorage.getItem('kanbanshift.chatDraft.t-err')).toBeNull()
  })

  function stubLeadSave(
    session: Session | null,
    initialWorkflow: Workflow,
    saveLead: (body: unknown) => Response,
  ) {
    const saves: Array<{ url: string; keepalive: boolean | undefined; body: unknown }> = []
    const codexProvider = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      models: [
        {
          id: 'gpt-5.4',
          displayName: 'GPT-5.4',
          isDefault: true,
          efforts: ['low', 'medium', 'high'],
          defaultEffort: 'high',
        },
      ],
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'PUT' && url.endsWith('/workflow/lead')) {
          const body = init?.body ? JSON.parse(String(init.body)) : undefined
          saves.push({ url, keepalive: init?.keepalive, body })
          return Promise.resolve(saveLead(body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider(), codexProvider]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-save')) {
          return Promise.resolve(Response.json({ id: 't-save', projectId: 'p1', issueKey: 'PROJ-90', title: 'Save the model' }))
        }

        if (url.endsWith('/tickets/t-save/workflow')) {
          return Promise.resolve(Response.json(initialWorkflow))
        }

        if (url.endsWith('/tickets/t-save/sessions')) {
          return Promise.resolve(Response.json(session ? [session] : []))
        }

        if (session && url.endsWith(`/sessions/${session.id}`)) {
          return Promise.resolve(Response.json({ session, messages: [], events: [] }))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-save"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    return saves
  }

  async function pickSonnet() {
    fireEvent.click(await screen.findByRole('button', { name: 'Model Opus 5.6, effort Medium' }))
    const dialog = screen.getByRole('dialog', { name: 'Model and reasoning' })
    fireEvent.click(within(dialog).getByRole('radio', { name: /Sonnet 5\.6/ }))
    fireEvent.click(within(dialog).getByRole('button', { name: 'Apply' }))
  }

  it('calls PUT /workflow/lead for set-up tickets without confirmation and shows Next badge while a turn runs', async () => {
    const initialWf = makeWorkflow({
      ticketId: 't-save',
      column: 'implement',
      substate: 'idle',
      lead: {
        selected: { provider: 'claudeCode', model: 'claude-opus-5-6', effort: 'medium' },
        switches: [],
      },
    })
    const saves = stubLeadSave(makeSession({ id: 'sess-save', status: 'running' }), initialWf, () =>
      Response.json(
        makeWorkflow({
          ticketId: 't-save',
          column: 'implement',
          substate: 'idle',
          codeModel: 'claude-sonnet-5-6',
          codeEffort: 'medium',
          lead: {
            selected: { provider: 'claudeCode', model: 'claude-sonnet-5-6', effort: 'medium' },
            switches: [
              {
                id: 'sw-1',
                from: { provider: 'claudeCode', model: 'claude-opus-5-6', effort: 'medium' },
                to: { provider: 'claudeCode', model: 'claude-sonnet-5-6', effort: 'medium' },
                status: 'pending',
                detail: null,
                createdAt: 2000,
                settledAt: null,
              },
            ],
          },
        }),
      ),
    )

    await screen.findByRole('button', { name: 'Stop response' })
    await pickSonnet()

    await waitFor(() => expect(saves.map((save) => save.url)).toContain('/api/tickets/t-save/workflow/lead'))
    expect(saves[0]?.keepalive).toBe(true)
    expect(saves[0]?.body).toEqual({ provider: 'claudeCode', model: 'claude-sonnet-5-6', effort: 'medium' })
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()

    // While running with a pending change, shows both current model and Next: <model>.
    expect(screen.getByRole('button', { name: 'Model Opus 5.6, effort Medium' })).toBeInTheDocument()
    expect(screen.getByTestId('pending-lead-badge')).toHaveTextContent('Next: Sonnet 5.6 · Medium')
    // Lead change also shows in the stream.
    expect(screen.getByText('Lead changed to Claude Code · Sonnet 5.6 · Medium')).toBeInTheDocument()
  })

  it('shows backend validation message when PUT /workflow/lead fails and shows failed LeadSwitch detail once', async () => {
    const failedWf = makeWorkflow({
      ticketId: 't-save',
      column: 'implement',
      substate: 'idle',
      lead: {
        selected: { provider: 'claudeCode', model: 'claude-opus-5-6', effort: 'medium' },
        switches: [
          {
            id: 'sw-fail-once',
            from: { provider: 'claudeCode', model: 'claude-opus-5-6', effort: 'medium' },
            to: { provider: 'codex', model: 'gpt-5.4', effort: 'high' },
            status: 'failed',
            detail: 'Codex sandbox is not ready.',
            createdAt: 1000,
            settledAt: 1010,
          },
        ],
      },
    })

    stubLeadSave(null, failedWf, () => Response.json({ error: 'Codex is not signed in.' }, { status: 400 }))

    // Failed LeadSwitch detail appears once as a dismissible notice.
    const notice = await screen.findByTestId('chat-notice')
    expect(notice).toHaveTextContent('Codex sandbox is not ready.')
    fireEvent.click(within(notice).getByRole('button', { name: 'Dismiss notice' }))
    expect(screen.queryByTestId('chat-notice')).not.toBeInTheDocument()

    // Rejected switchLead surfaces the 400 validation message.
    await pickSonnet()
    expect(await screen.findByRole('alert')).toHaveTextContent('Codex is not signed in.')
    expect(screen.queryByTestId('chat-notice')).not.toBeInTheDocument()
  })

  it('reloads session queue when cancelQueuedFollowUp fails with 404/409 so already-dequeued prompts clear', async () => {
    let queueReads = 0
    const runningSession = makeSession({ id: 'sess-stale-q', status: 'running' })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-stale-q')) {
          return Promise.resolve(Response.json({ id: 't-stale-q', projectId: 'p1', issueKey: 'PROJ-88', title: 'Stale queue' }))
        }

        if (url.endsWith('/tickets/t-stale-q/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-stale-q', column: 'implement', substate: 'running' })))
        }

        if (url.endsWith('/tickets/t-stale-q/sessions')) {
          return Promise.resolve(Response.json([runningSession]))
        }

        if (url.endsWith('/sessions/sess-stale-q')) {
          return Promise.resolve(Response.json({ session: runningSession, messages: [], events: [] }))
        }

        if (method === 'GET' && url.endsWith('/sessions/sess-stale-q/queue')) {
          queueReads += 1
          return Promise.resolve(
            Response.json(queueReads === 1 ? [{ id: 'q-gone', seq: 2, text: 'Already sent', createdAt: 2000 }] : []),
          )
        }

        if (method === 'DELETE' && url.endsWith('/sessions/sess-stale-q/queue/q-gone')) {
          return Promise.resolve(
            new Response(JSON.stringify({ code: 'not_found', message: 'Queued message already dequeued' }), {
              status: 404,
              headers: { 'Content-Type': 'application/json' },
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-stale-q"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    const banner = await screen.findByTestId('queued-followup-banner')
    fireEvent.click(within(banner).getByRole('button', { name: 'Cancel queued message' }))

    await waitFor(() => expect(screen.queryByTestId('queued-followup-banner')).not.toBeInTheDocument())
    expect(queueReads).toBeGreaterThanOrEqual(2)
  })

  it('does not double-launch or focus terminal when handleOpenChatInTerminal fails or hits 409 conflict', async () => {
    const activeSession = makeSession({ id: 'sess-term', status: 'completed', cliSessionId: 'cli-abc' })
    const onFocusTerminal = vi.fn()
    const onPromoteTerminal = vi.fn()
    const onResumeSessionInTerminal = vi
      .fn()
      .mockResolvedValueOnce(false)
      .mockRejectedValueOnce(new Error('Terminal failed'))
      .mockResolvedValueOnce(true)

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-term')) {
          return Promise.resolve(Response.json({ id: 't-term', projectId: 'p1', issueKey: 'PROJ-55', title: 'Term handoff' }))
        }

        if (url.endsWith('/tickets/t-term/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-term', column: 'implement', substate: 'idle' })))
        }

        if (url.endsWith('/tickets/t-term/sessions')) {
          return Promise.resolve(Response.json([activeSession]))
        }

        if (url.endsWith('/sessions/sess-term')) {
          return Promise.resolve(
            Response.json({
              session: activeSession,
              messages: [
                { id: 'm1', role: 'assistant', content: 'Ready for handoff', seq: 1, seqLast: 1, status: 'complete', createdAt: 1000, completedAt: 1000 },
              ],
              events: [],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-term"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={onFocusTerminal}
        onPromoteTerminal={onPromoteTerminal}
        onResumeSessionInTerminal={onResumeSessionInTerminal}
      />,
    )

    const openBtn = await screen.findByRole('button', { name: 'Open in terminal' })

    // 1. 409 conflict returns false -> neither onPromoteTerminal nor onFocusTerminal is called!
    fireEvent.click(openBtn)
    await waitFor(() => expect(onResumeSessionInTerminal).toHaveBeenCalledTimes(1))
    expect(onFocusTerminal).not.toHaveBeenCalled()
    expect(onPromoteTerminal).not.toHaveBeenCalled()

    // 2. Rejection -> neither onPromoteTerminal nor onFocusTerminal is called!
    fireEvent.click(openBtn)
    await waitFor(() => expect(onResumeSessionInTerminal).toHaveBeenCalledTimes(2))
    expect(onFocusTerminal).not.toHaveBeenCalled()
    expect(onPromoteTerminal).not.toHaveBeenCalled()

    // 3. Success returns true -> promotes terminal cleanly without double-launching onFocusTerminal!
    fireEvent.click(openBtn)
    await waitFor(() => expect(onPromoteTerminal).toHaveBeenCalledTimes(1))
    expect(onFocusTerminal).not.toHaveBeenCalled()
  })

  it('deduplicates queued user messages across > 3 intervening events and MessageCompleted arriving at seqLast + 1', () => {
    // Queued user message persisted at seq 2, followed by 8 tool/delta events, then userMessage event at seq 11.
    const queuedTimeline = buildChatTimeline(
      [
        {
          id: 'u-queued-1',
          role: 'user',
          content: 'Verify edge cases',
          seq: 2,
          seqLast: 2,
          status: 'queued',
          createdAt: 1000,
          completedAt: null,
        },
        {
          id: 'a-flushed-1',
          role: 'assistant',
          content: 'Checking edge cases',
          seq: 4,
          seqLast: 12,
          status: 'partial',
          createdAt: 1002,
          completedAt: null,
        },
      ],
      [
        { seq: 3, type: 'toolStarted', at: 1001, data: { callId: 'c1', name: 'Read', input: { file_path: 'a.ts' } } },
        { seq: 5, type: 'toolCompleted', at: 1003, data: { callId: 'c1', name: 'Read', output: 'ok' } },
        { seq: 6, type: 'toolStarted', at: 1004, data: { callId: 'c2', name: 'Read', input: { file_path: 'b.ts' } } },
        { seq: 7, type: 'toolCompleted', at: 1005, data: { callId: 'c2', name: 'Read', output: 'ok' } },
        { seq: 11, type: 'userMessage', at: 1009, data: { messageId: 'u-queued-1', text: 'Verify edge cases', status: 'complete' } },
        { seq: 13, type: 'message', at: 1011, data: { messageId: 'a-flushed-1', text: 'Checking edge cases — all passed.' } },
      ],
      false,
    )

    const users = queuedTimeline.filter((e) => e.kind === 'user')
    expect(users).toHaveLength(1)
    expect(users[0]?.text).toBe('Verify edge cases')

    const assistants = queuedTimeline.filter((e) => e.kind === 'assistant')
    expect(assistants).toHaveLength(1)
    expect(assistants[0]?.text).toBe('Checking edge cases — all passed.')

    // Also deduplicates without messageId when userMessage has > 3 seq gap and message arrives at seqLast + 1 with matching text.
    const noIdTimeline = buildChatTimeline(
      [
        {
          id: 'u-noid',
          role: 'user',
          content: 'Check again',
          seq: 1,
          seqLast: 1,
          status: 'queued',
          createdAt: 2000,
          completedAt: null,
        },
        {
          id: 'a-noid',
          role: 'assistant',
          content: 'Everything looks clean.',
          seq: 5,
          seqLast: 9,
          status: 'complete',
          createdAt: 2005,
          completedAt: 2009,
        },
      ],
      [
        { seq: 8, type: 'userMessage', at: 2008, data: { text: 'Check again' } },
        { seq: 10, type: 'message', at: 2010, data: { text: 'Everything looks clean.' } },
      ],
      false,
    )

    expect(noIdTimeline.filter((e) => e.kind === 'user')).toHaveLength(1)
    expect(noIdTimeline.filter((e) => e.kind === 'assistant')).toHaveLength(1)

    // Distinct repeated user prompts with different messageIds are both kept, and cancelled queued messages are removed.
    const multiPromptTimeline = buildChatTimeline(
      [
        { id: 'u-1', role: 'user', content: 'continue', seq: 1, seqLast: 1, status: 'complete', createdAt: 1000, completedAt: 1000 },
        { id: 'u-cancel', role: 'user', content: 'abort me', seq: 2, seqLast: 2, status: 'queued', createdAt: 1001, completedAt: null },
      ],
      [
        { seq: 3, type: 'userMessageCancelled', at: 1002, data: { messageId: 'u-cancel' } },
        { seq: 4, type: 'userMessage', at: 1003, data: { messageId: 'u-2', text: 'continue' } },
      ],
      false,
    )

    expect(multiPromptTimeline.filter((e) => e.kind === 'user').map((e) => e.text)).toEqual(['continue', 'continue'])

    // Multi-session timeline preserves chronological session order with unique IDs.
    const multi = buildMultiSessionTimeline(
      [
        {
          session: makeSession({ id: 'sess-first', mode: 'ask', createdAt: 100 }),
          messages: [{ id: 'm1', role: 'user', content: 'First prompt', seq: 1, seqLast: 1, status: 'complete', createdAt: 101, completedAt: 101 }],
          events: [],
        },
      ],
      {
        session: makeSession({ id: 'sess-second', mode: 'write', createdAt: 200 }),
        messages: [{ id: 'm1', role: 'user', content: 'Second prompt', seq: 1, seqLast: 1, status: 'complete', createdAt: 201, completedAt: 201 }],
        events: [],
      },
      false,
    )

    expect(multi.filter((e) => e.kind === 'user').map((e) => e.text)).toEqual(['First prompt', 'Second prompt'])
    expect(new Set(multi.map((e) => e.id)).size).toBe(2)
  })

  it('never submits mid-composition for Vietnamese IME (isComposing / compositionStart / keyCode 229) or Shift+Enter', () => {
    const onSend = vi.fn()

    render(
      <ChatComposer
        ticketId="t-ime"
        sessionId={null}
        provider="claudeCode"
        providers={[makeProvider()]}
        model="claude-opus-5-6"
        effort="medium"
        approvalMode="autoEdits"
        intent="changeCode"
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        tokenUsage={null}
        contextPercent={null}
        streaming={false}
        busy={false}
        onSend={onSend}
        onIntentChange={vi.fn()}
        onModelEffortChange={vi.fn()}
        onApprovalModeChange={vi.fn()}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    const textarea = screen.getByRole('textbox', { name: 'Message to agent' }) as HTMLTextAreaElement
    // ASCII-escaped Vietnamese sample to satisfy EnglishOnlyCodeTest while exercising Vietnamese IME composition.
    const vietnameseDraft = 'Ki\u1EC3m tra nh\u00E1nh'
    fireEvent.change(textarea, { target: { value: vietnameseDraft } })

    // 1. Shift+Enter inserts newline rather than submitting.
    fireEvent.keyDown(textarea, { key: 'Enter', shiftKey: true })
    expect(onSend).not.toHaveBeenCalled()

    // 2. Active Vietnamese IME composition via compositionStart -> Enter must NOT submit.
    fireEvent.compositionStart(textarea)
    fireEvent.keyDown(textarea, { key: 'Enter' })
    expect(onSend).not.toHaveBeenCalled()
    fireEvent.compositionEnd(textarea)

    // 3. Native isComposing=true or Process / keyCode 229 must NOT submit.
    fireEvent.keyDown(textarea, { key: 'Enter', isComposing: true })
    fireEvent.keyDown(textarea, { key: 'Process', keyCode: 229 })
    fireEvent.keyDown(textarea, { key: 'Enter', keyCode: 229 })
    expect(onSend).not.toHaveBeenCalled()

    // 4. Plain Enter after composition ends submits cleanly.
    fireEvent.keyDown(textarea, { key: 'Enter' })
    expect(onSend).toHaveBeenCalledTimes(1)
    expect(onSend).toHaveBeenCalledWith(vietnameseDraft)
  })

  it('retains prior multi-session history across provider switch, supports Ask -> Apply as code change, and clears stale session when sessions list is empty', async () => {
    const claudeProvider = makeProvider({ kind: 'claudeCode', displayName: 'Claude Code' })
    const codexProvider = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      models: [
        {
          id: 'gpt-6.2-sol',
          displayName: 'GPT-6.2 Sol',
          isDefault: true,
          efforts: ['low', 'medium', 'high'],
          defaultEffort: 'medium',
        },
      ],
    })

    const askSession = makeSession({
      id: 'sess-ask-1',
      provider: 'claudeCode',
      mode: 'ask',
      status: 'completed',
      createdAt: 1000,
    })
    const writeSession = makeSession({
      id: 'sess-write-2',
      provider: 'claudeCode',
      mode: 'write',
      status: 'completed',
      createdAt: 2000,
    })
    const codexSession = makeSession({
      id: 'sess-codex-3',
      provider: 'codex',
      model: 'gpt-6.2-sol',
      mode: 'write',
      status: 'completed',
      createdAt: 3000,
    })

    let currentTicketSessions: Session[] = [askSession, writeSession]
    const startedBodies: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([claudeProvider, codexProvider]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-hist') || url.endsWith('/tickets/t-empty')) {
          const id = url.endsWith('/tickets/t-empty') ? 't-empty' : 't-hist'
          return Promise.resolve(Response.json({ id, projectId: 'p1', issueKey: 'PROJ-101', title: 'History test', acceptanceCriteria: [] }))
        }

        if (url.endsWith('/tickets/t-hist/workflow') || url.endsWith('/tickets/t-empty/workflow')) {
          const id = url.includes('t-empty') ? 't-empty' : 't-hist'
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: id, column: 'implement', substate: 'idle' })))
        }

        if (method === 'GET' && url.endsWith('/tickets/t-hist/sessions')) {
          return Promise.resolve(Response.json(currentTicketSessions))
        }

        if (method === 'GET' && url.endsWith('/tickets/t-empty/sessions')) {
          return Promise.resolve(Response.json([]))
        }

        if (method === 'POST' && url.endsWith('/tickets/t-hist/sessions')) {
          startedBodies.push(init?.body ? JSON.parse(String(init.body)) : undefined)
          currentTicketSessions = [askSession, writeSession, codexSession]
          return Promise.resolve(Response.json(codexSession))
        }

        if (url.endsWith('/sessions/sess-ask-1')) {
          return Promise.resolve(
            Response.json({
              session: askSession,
              messages: [
                { id: 'u-ask', role: 'user', content: 'Explain token refresh', seq: 1, seqLast: 1, status: 'complete', createdAt: 1001, completedAt: 1001 },
                { id: 'a-ask', role: 'assistant', content: 'Rotate refresh tokens on every use.', seq: 2, seqLast: 2, status: 'complete', createdAt: 1002, completedAt: 1002 },
              ],
              events: [],
            }),
          )
        }

        if (url.endsWith('/sessions/sess-write-2')) {
          return Promise.resolve(
            Response.json({
              session: writeSession,
              messages: [
                { id: 'u-write', role: 'user', content: 'Add rotation helper', seq: 1, seqLast: 1, status: 'complete', createdAt: 2001, completedAt: 2001 },
                { id: 'a-write', role: 'assistant', content: 'Implemented rotateToken().', seq: 2, seqLast: 2, status: 'complete', createdAt: 2002, completedAt: 2002 },
              ],
              events: [],
            }),
          )
        }

        if (url.endsWith('/sessions/sess-codex-3')) {
          return Promise.resolve(
            Response.json({
              session: codexSession,
              messages: [
                { id: 'u-codex', role: 'user', content: 'Add unit tests', seq: 1, seqLast: 1, status: 'complete', createdAt: 3001, completedAt: 3001 },
                { id: 'a-codex', role: 'assistant', content: 'Added unit tests with Codex.', seq: 2, seqLast: 2, status: 'complete', createdAt: 3002, completedAt: 3002 },
              ],
              events: [],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    const { rerender } = render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-hist"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // Both prior Ask session AND latest Write session messages appear chronologically!
    expect(await screen.findByText('Explain token refresh')).toBeInTheDocument()
    expect(screen.getByText('Rotate refresh tokens on every use.')).toBeInTheDocument()
    expect(screen.getByText('Add rotation helper')).toBeInTheDocument()
    expect(screen.getByText('Implemented rotateToken().')).toBeInTheDocument()

    // Ask reply retains "Apply as code change" CTA and promotes into Change code draft!
    fireEvent.click(screen.getByRole('button', { name: 'Apply as code change' }))
    const textarea = screen.getByRole('textbox', { name: 'Message to agent' }) as HTMLTextAreaElement
    expect(textarea.value).toContain('Rotate refresh tokens on every use.')

    // Switch provider to Codex directly without a confirmation dialog -> prior history is NEVER wiped!
    fireEvent.click(screen.getByRole('button', { name: 'Model Opus 5.6, effort Medium' }))
    const switchPopover = screen.getByRole('dialog', { name: 'Model and reasoning' })
    fireEvent.click(within(switchPopover).getByRole('radio', { name: 'Codex' }))
    fireEvent.click(within(switchPopover).getByRole('button', { name: 'Apply' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(startedBodies).toHaveLength(0)

    fireEvent.change(textarea, { target: { value: 'Add unit tests' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    expect(await screen.findByText('Added unit tests with Codex.')).toBeInTheDocument()
    expect(startedBodies).toHaveLength(1)
    expect(startedBodies[0]).toMatchObject({
      provider: 'codex',
      model: 'gpt-6.2-sol',
      text: 'Add unit tests',
      continueConversation: true,
      includeSummary: true,
    })
    expect(screen.getByText('Switched from Claude Code to Codex')).toBeInTheDocument()
    expect(screen.getByText('Explain token refresh')).toBeInTheDocument()
    expect(screen.getByText('Implemented rotateToken().')).toBeInTheDocument()

    // Switching to a ticket whose sessions list is [] clears prior session & messages cleanly!
    rerender(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-empty"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    await waitFor(() => expect(screen.queryByText('Explain token refresh')).not.toBeInTheDocument())
    expect(screen.queryByText('Added unit tests with Codex.')).not.toBeInTheDocument()
  })

  it('sends messages into a turn that is starting, interrupts cleanly on Stop, and unlocks Backlog chat once started', async () => {
    const sentMessages: unknown[] = []
    let interruptedCount = 0
    let startingStatus: Session['status'] = 'starting'
    const startingSession = () => makeSession({ id: 'sess-start', status: startingStatus })

    let savedLevel: string | null = null
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-start')) {
          return Promise.resolve(Response.json({ id: 't-start', projectId: 'p1', issueKey: 'PROJ-50', title: 'Queue start', acceptanceCriteria: [] }))
        }

        if (url.endsWith('/tickets/t-start/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-start', column: 'implement', substate: 'running' })))
        }

        if (url.endsWith('/tickets/t-start/sessions')) {
          return Promise.resolve(Response.json([startingSession()]))
        }

        if (url.endsWith('/sessions/sess-start')) {
          return Promise.resolve(Response.json({ session: startingSession(), messages: [], events: [] }))
        }

        if (url.endsWith('/sessions/sess-start/queue')) {
          return Promise.resolve(Response.json([]))
        }

        if (method === 'POST' && url.endsWith('/sessions/sess-start/messages')) {
          sentMessages.push(init?.body ? JSON.parse(String(init.body)) : undefined)
          return Promise.resolve(Response.json(startingSession()))
        }

        if (method === 'POST' && url.endsWith('/sessions/sess-start/interrupt')) {
          interruptedCount += 1
          startingStatus = 'idle'
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (url.endsWith('/tickets/t-backlog/approval-mode')) {
          return Promise.resolve(Response.json({ approvalMode: savedLevel }))
        }

        if (url.endsWith('/tickets/t-backlog')) {
          return Promise.resolve(Response.json({ id: 't-backlog', projectId: 'p-backlog', issueKey: 'PROJ-51', title: 'Backlog ticket', acceptanceCriteria: [] }))
        }

        if (url.endsWith('/tickets/t-backlog/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-backlog', projectId: 'p-backlog', column: 'backlog', branch: null, workspacePath: null })))
        }

        if (url.endsWith('/tickets/t-backlog/sessions')) {
          return Promise.resolve(Response.json([]))
        }

        if (url.endsWith('/projects/p-backlog/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                ticketId: 't-backlog',
                column: 'explain',
                substate: 'running',
                reason: null,
                revision: 1,
                branch: 'PROJ-51-Backlog',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 5000,
              },
            ]),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    const { unmount } = render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-start"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // A session in 'starting' shows Stop, and a message goes to the agent right away instead of waiting for the turn to end.
    const stopBtn = await screen.findByRole('button', { name: 'Stop response' })
    const textarea = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(textarea, { target: { value: 'Follow up while starting' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    await waitFor(() => expect(sentMessages).toHaveLength(1))
    expect(sentMessages[0]).toMatchObject({ text: 'Follow up while starting', delivery: 'now' })

    // Clicking Stop calls /interrupt and refreshes session snapshot so streaming ends!
    fireEvent.click(stopBtn)
    await waitFor(() => expect(interruptedCount).toBe(1))
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Stop response' })).not.toBeInTheDocument())
    unmount()

    // Unconfigured Backlog ticket shows inline "Start ticket" CTA and immediately enables typing once started!
    const onRequestStart = vi.fn()
    render(
      <TicketChatPane
        projectId="p-backlog"
        projectName="shop-api"
        ticketId="t-backlog"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
        onRequestStart={onRequestStart}
      />,
    )

    const startBtn = await screen.findByRole('button', { name: 'Start ticket' })
    const backlogInput = screen.getByRole('textbox', { name: 'Message to agent' }) as HTMLTextAreaElement
    expect(backlogInput).toBeDisabled()
    fireEvent.click(startBtn)
    expect(onRequestStart).toHaveBeenCalledWith('t-backlog')

    // The Start dialog saves its permission level while the chat is open.
    expect(screen.getByRole('button', { name: /Permission mode: Manual/ })).toBeInTheDocument()
    savedLevel = 'fullAccess'
    refreshWorkflowCards('p-backlog')
    await waitFor(() => expect(backlogInput).toBeEnabled())
    expect(await screen.findByRole('button', { name: /Permission mode: Full access/ })).toBeInTheDocument()
  })

  it('asks who writes when an edit comes during a step, can hand it to the running agent, and answers its open question by switching to Full access', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = []
    const stepMessages: unknown[] = []
    const writer = { holder: 'workflow', phase: 'idle', waitingFor: null, request: null as unknown, queued: [] }
    let approval: unknown = {
      requestId: 'req-1',
      toolName: 'Bash',
      description: 'npm install',
      input: { command: 'npm install' },
      reason: null,
      canRemember: false,
      createdAt: 1,
    }
    const step = () =>
      makeSession({ id: 'sess-step', workflowStep: 'implement', status: approval ? 'awaitingApproval' : 'running', pendingApproval: approval as never })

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
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: true, providers: [] }))
        }

        if (url.endsWith('/tickets/t1/approval-mode')) {
          if (method === 'PUT') {
            approval = null
          }

          return Promise.resolve(Response.json({ approvalMode: method === 'PUT' ? 'fullAccess' : 'autoEdits' }))
        }

        if (url.endsWith('/tickets/t1/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ column: 'implement', substate: 'running' })))
        }

        if (url.endsWith('/sessions/step-messages')) {
          return Promise.resolve(Response.json(stepMessages))
        }

        if (url.endsWith('/tickets/t1/writer/request')) {
          writer.request = { id: 'req-w', text: (body as { text: string }).text, createdAt: 1 }
          return Promise.resolve(Response.json({ outcome: 'needsDecision' }))
        }

        if (url.endsWith('/tickets/t1/writer/decide')) {
          writer.request = null
          return Promise.resolve(Response.json(writer))
        }

        if (url.endsWith('/tickets/t1/writer')) {
          return Promise.resolve(Response.json(writer))
        }

        if (method === 'POST' && url.endsWith('/sessions/sess-step/messages')) {
          stepMessages.push({ id: 'm1', sessionId: 'sess-step', step: 'implement', text: (body as { text: string }).text, at: 5 })
          return Promise.resolve(Response.json(step()))
        }

        if (url.endsWith('/tickets/t1/sessions')) {
          return Promise.resolve(Response.json([step()]))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        ticketId="t1"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // The level saved for the ticket is shown, and the box says who reads the message.
    expect(await screen.findByRole('button', { name: /Permission mode: Auto/ })).toBeInTheDocument()
    const box = screen.getByRole('textbox', { name: 'Message to agent' })
    await waitFor(() => expect(box).toHaveAttribute('placeholder', 'Ask for an edit. You choose when it runs...'))
    fireEvent.change(box, { target: { value: 'Use the existing form' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    // Nothing reaches an agent before the user chose.
    expect(await screen.findByRole('button', { name: 'Pause & take over' })).toBeInTheDocument()
    expect(box).toHaveValue('')
    expect(stepMessages).toHaveLength(0)
    fireEvent.click(screen.getByRole('button', { name: 'Tell the running agent' }))

    expect(await screen.findByText('Use the existing form', { selector: 'div' })).toBeInTheDocument()
    expect(screen.getByText('To Implement')).toBeInTheDocument()
    await waitFor(() => expect(calls.filter((c) => c.method === 'POST')).toEqual([
      { method: 'POST', url: '/api/tickets/t1/writer/request', body: { text: 'Use the existing form' } },
      { method: 'POST', url: '/api/sessions/sess-step/messages', body: { text: 'Use the existing form', delivery: 'now' } },
      { method: 'POST', url: '/api/tickets/t1/writer/decide', body: { requestId: 'req-w', choice: 'cancel' } },
    ]))

    // Full access answers the question that is on screen; nobody has to click Allow.
    expect(screen.getAllByText(/npm install/).length).toBeGreaterThan(0)
    fireEvent.click(screen.getByRole('button', { name: /Permission mode: Auto/ }))
    fireEvent.click(screen.getByRole('radio', { name: /Full access/ }))
    await waitFor(() => expect(screen.queryAllByText(/npm install/)).toHaveLength(0))
    expect(calls).toContainEqual({
      method: 'PUT',
      url: '/api/tickets/t1/approval-mode',
      body: { provider: 'claudeCode', approvalMode: 'fullAccess', confirmFullAccess: true },
    })
  })

  it('never switches models automatically on error and still renders stored notices from older versions', async () => {
    const claudeProvider = makeProvider({ kind: 'claudeCode', displayName: 'Claude Code' })
    const startBodies: Array<{ provider: string; model?: string | null; text: string }> = []
    const priorWithLegacyNotice = makeSession({ id: 'sess-legacy', status: 'completed', createdAt: 500 })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([claudeProvider]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-switch')) {
          return Promise.resolve(Response.json({ id: 't-switch', projectId: 'p1', issueKey: 'PROJ-70', title: 'No auto switch', acceptanceCriteria: [] }))
        }

        if (url.endsWith('/tickets/t-switch/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-switch', column: 'implement', substate: 'idle' })))
        }

        if (method === 'GET' && url.endsWith('/tickets/t-switch/sessions')) {
          return Promise.resolve(Response.json([priorWithLegacyNotice]))
        }

        if (url.endsWith('/sessions/sess-legacy')) {
          return Promise.resolve(
            Response.json({
              session: priorWithLegacyNotice,
              messages: [],
              events: [
                { seq: 1, type: 'notice', at: 501, data: { message: 'Switched to Sonnet by an older version.' } },
              ],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/tickets/t-switch/sessions')) {
          const body = JSON.parse(String(init?.body ?? '{}')) as { provider: string; model?: string | null; text: string }
          startBodies.push(body)
          return Promise.resolve(
            new Response(JSON.stringify({ code: 'model_unavailable', error: 'Opus 5.6 is temporarily unavailable' }), {
              status: 503,
              headers: { 'Content-Type': 'application/json' },
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-switch"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // Stored notice from an older version still renders in the stream.
    expect(await screen.findByText('Switched to Sonnet by an older version.')).toBeInTheDocument()

    const textarea = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(textarea, { target: { value: 'Refactor the cart' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    // Reports the failure directly and NEVER retries on another model.
    expect(await screen.findByRole('alert')).toHaveTextContent('Opus 5.6 is temporarily unavailable')
    expect(startBodies).toEqual([expect.objectContaining({ provider: 'claudeCode', model: 'claude-opus-5-6', text: 'Refactor the cart' })])
    expect(textarea).toHaveValue('Refactor the cart')
    expect(screen.getByRole('button', { name: 'Model Opus 5.6, effort Medium' })).toBeInTheDocument()
  })

  it('explains a failed answer and lets the user decide who gets the message next, without sending it twice in the chat', async () => {
    const claudeProvider = makeProvider({ kind: 'claudeCode', displayName: 'Claude Code' })
    const codexProvider = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      models: [
        {
          id: 'gpt-6.2-sol',
          displayName: 'GPT-6.2 Sol',
          isDefault: true,
          efforts: ['low', 'medium', 'high'],
          defaultEffort: 'medium',
        },
      ],
    })

    const subscribers = new Set<(batch: EventEnvelope[]) => void>()
    const fakeRealtime = {
      subscribe: (fn: (batch: EventEnvelope[]) => void) => {
        subscribers.add(fn)
        return () => {
          subscribers.delete(fn)
        }
      },
      subscribeProject: () => () => undefined,
      subscribeTicket: () => () => undefined,
      subscribeTerminal: () => () => undefined,
      onReconnected: () => () => undefined,
    } as unknown as Realtime

    const oldFailedSession = makeSession({
      id: 'sess-old-failed',
      provider: 'claudeCode',
      status: 'failed',
      statusCode: 'rate_limited',
      statusDetail: 'Old rate limit',
      createdAt: 500,
    })
    let liveClaudeSession = makeSession({
      id: 'sess-async-claude',
      provider: 'claudeCode',
      status: 'running',
      createdAt: 1000,
    })
    const fallbackCodexSession = makeSession({
      id: 'sess-async-codex',
      provider: 'codex',
      model: 'gpt-6.2-sol',
      status: 'completed',
      createdAt: 2000,
    })

    const startBodies: Array<{ provider: string; model?: string | null; text: string }> = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([claudeProvider, codexProvider]))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-async')) {
          return Promise.resolve(Response.json({ id: 't-async', projectId: 'p1', issueKey: 'PROJ-71', title: 'Async switch', acceptanceCriteria: [] }))
        }

        if (url.endsWith('/tickets/t-async/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-async', column: 'implement', substate: 'idle' })))
        }

        if (method === 'GET' && url.endsWith('/tickets/t-async/sessions')) {
          return Promise.resolve(Response.json([oldFailedSession]))
        }

        if (method === 'POST' && url.endsWith('/tickets/t-async/sessions')) {
          const body = JSON.parse(String(init?.body ?? '{}')) as { provider: string; model?: string | null; text: string }
          startBodies.push(body)

          if (body.provider === 'claudeCode') {
            return Promise.resolve(Response.json(liveClaudeSession))
          }

          return Promise.resolve(Response.json(fallbackCodexSession))
        }

        if (url.endsWith('/sessions/sess-old-failed')) {
          return Promise.resolve(
            Response.json({
              session: oldFailedSession,
              messages: [{ id: 'u-old', role: 'user', content: 'Old failed prompt', seq: 1, seqLast: 1, status: 'complete', createdAt: 501, completedAt: 501 }],
              events: [],
            }),
          )
        }

        if (url.endsWith('/sessions/sess-async-claude')) {
          return Promise.resolve(
            Response.json({
              session: liveClaudeSession,
              messages: [{ id: 'u-live', role: 'user', content: 'Fix async bug', seq: 1, seqLast: 1, status: 'complete', createdAt: 1001, completedAt: 1001 }],
              events: [],
            }),
          )
        }

        if (url.endsWith('/sessions/sess-async-claude/queue')) {
          return Promise.resolve(Response.json([]))
        }

        if (url.endsWith('/sessions/sess-async-codex')) {
          return Promise.resolve(
            Response.json({
              session: fallbackCodexSession,
              messages: [
                { id: 'u-live-fb', role: 'user', content: 'Fix async bug', seq: 1, seqLast: 1, status: 'complete', createdAt: 2001, completedAt: 2001 },
                { id: 'a-live-fb', role: 'assistant', content: 'Recovered via Codex async fallback', seq: 2, seqLast: 2, status: 'complete', createdAt: 2001, completedAt: 2001 }],
              events: [],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        projectName="shop-api"
        ticketId="t-async"
        realtime={fakeRealtime}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // Historical failed session renders its history but NEVER auto-resends on mount!
    expect(await screen.findByText('Old failed prompt')).toBeInTheDocument()
    expect(startBodies).toHaveLength(0)

    // The answer fails while it runs.
    const textarea = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(textarea, { target: { value: 'Fix async bug' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    await waitFor(() => expect(startBodies).toHaveLength(1))
    expect(startBodies[0]?.provider).toBe('claudeCode')

    liveClaudeSession = {
      ...liveClaudeSession,
      status: 'failed',
      statusCode: 'rate_limited',
      statusDetail: 'Claude quota exceeded',
    }
    act(() => {
      for (const sub of subscribers) {
        sub([
          {
            id: 'env-err-1',
            type: 'SessionEvent',
            projectId: 'p1',
            ticketId: 't-async',
            sessionId: 'sess-async-claude',
            seq: 2,
            at: 1005,
            payload: {
              seq: 2,
              type: 'error',
              at: 1005,
              data: { code: 'rate_limited', message: 'Claude quota exceeded' },
            },
          },
        ])
      }
    })

    const stopped = await screen.findByRole('region', { name: 'Agent stopped' })
    expect(stopped).toHaveTextContent('Claude Code reached its usage limit')
    expect(stopped).toHaveTextContent('Your message was not answered.')
    expect(within(stopped).getByRole('button', { name: 'Try again' })).toBeEnabled()
    expect(startBodies).toHaveLength(1)

    fireEvent.click(within(stopped).getByRole('button', { name: 'Switch to Codex' }))

    expect(await screen.findByText('Recovered via Codex async fallback')).toBeInTheDocument()
    expect(startBodies).toHaveLength(2)
    expect(startBodies[1]).toMatchObject({ provider: 'codex', model: 'gpt-6.2-sol', text: 'Fix async bug' })
    expect(screen.queryByRole('region', { name: 'Agent stopped' })).not.toBeInTheDocument()
    expect(screen.getAllByText('Fix async bug')).toHaveLength(1)
    expect(screen.getByText('Switched from Claude Code to Codex')).toBeInTheDocument()
    expect(screen.getByText('Old failed prompt')).toBeInTheDocument()
  })
})

describe('StartTicketModal', () => {
  it('shows both agent roles, uses the preview base, and starts with the refreshed model and live terminal', async () => {
    const startRequests: unknown[] = []
    const accessRequests: unknown[] = []
    const claudeProvider = makeProvider({ kind: 'claudeCode', displayName: 'Claude Code' })
    const codexProvider = makeProvider({
      kind: 'codex',
      displayName: 'Codex',
      models: [{ id: 'gpt-6.2-sol', displayName: 'GPT-6.2 Sol', isDefault: true, efforts: ['medium', 'high'], defaultEffort: 'high' }],
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([claudeProvider, codexProvider]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(Response.json([]))
        }

        if (url === '/api/providers/codex/refresh') {
          return Promise.resolve(Response.json({
            ...codexProvider,
            models: [
              { id: 'gpt-6.3-astra', displayName: 'GPT-6.3 Astra', isDefault: true, efforts: ['medium', 'high'] },
              { ...codexProvider.models[0], older: true, isDefault: false },
            ],
          }))
        }

        if (url.endsWith('/workflow-defaults')) {
          return Promise.resolve(Response.json({ codeProvider: 'codex', codeModel: 'gpt-6.2-sol', reviewProvider: 'claudeCode' }))
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(
            Response.json({
              current: 'feature/existing-work',
              defaultBase: 'main',
              local: [
                { name: 'master', isCurrent: false },
                { name: 'feature/existing-work', isCurrent: true },
              ],
              remote: [],
            }),
          )
        }

        if (url.endsWith('/start/preview')) {
          const body = JSON.parse(String(init?.body ?? '{}')) as { workspaceMode?: string; branchName?: string; baseBranch?: string; reuseExisting?: boolean }
          return Promise.resolve(
            Response.json({
              branch: body.branchName || 'PROJ-42-Quick-Start',
              path: body.workspaceMode === 'localBranch' ? 'C:/repo' : 'C:/repo.worktrees/PROJ-42',
              mode: body.workspaceMode ?? 'worktree',
              baseBranch: body.baseBranch ?? 'master',
              branchExists: false,
              pathExists: false,
              branchCheckedOutAt: null,
              canReuse: false,
              mainTreeDirty: false,
              commands: [],
              problems: body.baseBranch === 'main' ? ['Base branch main does not exist.'] : [],
            }),
          )
        }

        if (method === 'PUT' && url.includes('/approval-mode')) {
          accessRequests.push([url, JSON.parse(String(init?.body ?? '{}'))])
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: true, fullAccessConfirmedAt: 1, providers: [] }))
        }

        if (method === 'POST' && url.endsWith('/workflow/start')) {
          const body = JSON.parse(String(init?.body ?? '{}'))
          startRequests.push(body)
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-quick', column: 'explain', substate: 'running' })))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    const onStarted = vi.fn()
    const onClose = vi.fn()

    render(
      <StartTicketModal
        open
        projectId="p1"
        ticketId="t-quick"
        ticketKey="PROJ-42"
        ticketTitle="Quick-start worktree modal"
        targetColumn="explain"
        onClose={onClose}
        onStarted={onStarted}
      />,
    )

    const dialog = await screen.findByRole('dialog')

    const agentDisclosure = await within(dialog).findByRole('button', { name: /Agent & options/ })
    expect(agentDisclosure).toHaveAttribute('aria-expanded', 'true')
    await waitFor(() => expect(agentDisclosure).toHaveTextContent('Codex → Claude Code'))
    expect(within(dialog).getByRole('region', { name: 'Implementation' })).toBeVisible()
    expect(within(dialog).getByRole('region', { name: 'Code Review' })).toHaveTextContent('Read-only')
    expect(within(dialog).getByRole('checkbox', { name: 'Open live interactive terminal' })).toBeChecked()

    const model = within(dialog).getByRole('combobox', { name: 'Code agent model' })
    expect(model).toHaveValue('gpt-6.2-sol')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Refresh code agent models' }))
    expect(await within(model).findByRole('option', { name: 'GPT-6.3 Astra' })).toBeInTheDocument()
    expect(within(model).getAllByRole('option').map((option) => option.textContent)).toEqual(['GPT-6.3 Astra', 'GPT-6.2 Sol'])
    expect(model).toHaveValue('gpt-6.2-sol')
    fireEvent.change(model, { target: { value: 'gpt-6.3-astra' } })

    // 1. Workspace side-by-side buttons: Worktree (default) vs Local branch.
    const worktreeBtn = within(dialog).getByRole('button', { name: /Worktree/ })
    const localBtn = within(dialog).getByRole('button', { name: /Local branch/ })
    expect(worktreeBtn).toHaveAttribute('aria-pressed', 'true')
    expect(localBtn).toHaveAttribute('aria-pressed', 'false')

    // 2. Branch controls: Base branch picker, pre-filled editable Branch name, and Use existing branch checkbox.
    const branchInput = within(dialog).getByLabelText('Branch name') as HTMLInputElement
    await waitFor(() => expect(branchInput.value).toBe('PROJ-42-Quick-Start'))
    expect(within(dialog).getByLabelText('Base branch')).toHaveValue('master')

    // Toggling "Use existing branch" swaps Base branch for Existing local branch dropdown.
    const reuseCheckbox = within(dialog).getByLabelText('Use existing branch')
    fireEvent.click(reuseCheckbox)
    expect(within(dialog).getByLabelText('Existing local branch')).toBeInTheDocument()
    expect(within(dialog).queryByLabelText('Base branch')).not.toBeInTheDocument()

    // Uncheck back to Worktree + custom branch name, then submit [Start Explain].
    fireEvent.click(reuseCheckbox)
    fireEvent.click(localBtn)
    expect(localBtn).toHaveAttribute('aria-pressed', 'true')
    fireEvent.change(branchInput, { target: { value: 'PROJ-42-Custom' } })

    const submitBtn = within(dialog).getByRole('button', { name: 'Start Explain' })
    await waitFor(() => expect(submitBtn).toBeEnabled())
    fireEvent.click(submitBtn)

    // Implementation has Full access by default. The user confirms it once per project; Escape goes back to the form.
    expect(within(dialog).getByRole('alertdialog')).toHaveTextContent('Enable Full access')
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(within(dialog).queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(within(dialog).getByLabelText('Implementation permissions')).toHaveValue('fullAccess')
    expect(onClose).not.toHaveBeenCalled()
    expect(startRequests).toHaveLength(0)

    fireEvent.click(submitBtn)
    fireEvent.click(within(dialog).getByRole('button', { name: 'Enable Full access' }))
    await waitFor(() => expect(startRequests).toHaveLength(1))
    expect(accessRequests).toEqual([
      ['/api/projects/p1/approval-modes/codex', { approvalMode: 'fullAccess', confirmFullAccess: true }],
      ['/api/tickets/t-quick/approval-mode', { provider: 'codex', approvalMode: 'fullAccess', confirmFullAccess: false }],
    ])
    expect(startRequests[0]).toMatchObject({
      workspaceMode: 'localBranch',
      baseBranch: 'master',
      branchName: 'PROJ-42-Custom',
      reuseExisting: false,
      codeProvider: 'codex',
      codeModel: 'gpt-6.3-astra',
      reviewProvider: 'claudeCode',
      openTerminal: true,
    })
    expect(onStarted).toHaveBeenCalledTimes(1)
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('auto-expands Agent & options in compact mode when no project defaults exist and no ready provider is signed in', async () => {
    const signedOutClaude = makeProvider({
      kind: 'claudeCode',
      displayName: 'Claude Code',
      auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([signedOutClaude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(Response.json([]))
        }

        if (url.endsWith('/workflow-defaults')) {
          return Promise.resolve(Response.json(null))
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(Response.json({ local: [{ name: 'main', isCurrent: true }], remote: [], defaultBase: 'main' }))
        }

        if (url.endsWith('/start/preview')) {
          return Promise.resolve(
            Response.json({
              branch: 'PROJ-99-First',
              path: 'C:/repo.worktrees/PROJ-99',
              mode: 'worktree',
              baseBranch: 'main',
              branchExists: false,
              pathExists: false,
              branchCheckedOutAt: null,
              canReuse: false,
              mainTreeDirty: false,
              commands: [],
              problems: [],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <StartTicketModal
        open
        projectId="p-first"
        ticketId="t-first"
        ticketKey="PROJ-99"
        ticketTitle="First project ticket"
        onClose={vi.fn()}
      />,
    )

    const dialog = await screen.findByRole('dialog')
    const agentDisclosure = within(dialog).getByRole('button', { name: /Agent & options/ })
    await waitFor(() => expect(agentDisclosure).toHaveAttribute('aria-expanded', 'true'))
    expect(within(dialog).getByLabelText('Code agent provider')).toBeInTheDocument()
  })

  it('names the ticket and says why its workspace must be set up again', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json([]))))

    render(
      <StartTicketModal
        open
        projectId="p-lost"
        ticketId="t-lost"
        ticketKey="PROJ-7"
        reason="The ticket workspace folder is missing. Set up the ticket again to recover it."
        onClose={vi.fn()}
      />,
    )

    const dialog = await screen.findByRole('dialog', { name: /Start PROJ-7/ })
    expect(within(dialog).getByText(/workspace folder is missing/)).toBeInTheDocument()
  })
})

describe('automatic compaction', () => {
  const NOTICE = 'Context reached 200K, so older messages were summarized.'

  function setup(options: {
    threshold: number | null
    /** Context size per session, as the server reports it. */
    used: Record<string, { used: number | null; start: number | null }>
    session?: Partial<Session>
    queued?: Array<{ id: string; text: string; createdAt: number }>
  }) {
    const posts: Array<{ url: string; body: Record<string, unknown> }> = []
    const details = new Map<string, { session: Session; messages: SessionMessage[]; events: SessionEvent[] }>()
    const message = (id: string, content: string, seq: number): SessionMessage => ({
      id, role: 'user', content, seq, seqLast: seq, status: 'complete', createdAt: 1, completedAt: 1,
    })
    const first = makeSession({ id: 's1', status: 'idle', cliSessionId: 'cli-s1', endedAt: null, ...options.session })
    details.set('s1', { session: first, messages: [message('m1', 'First message', 1)], events: [] })

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = String(input)
        const method = (init?.method ?? 'GET').toUpperCase()
        const id = /\/sessions\/([^/]+)/.exec(url)?.[1] ?? ''

        if (method === 'POST') {
          const body = JSON.parse(String(init?.body)) as Record<string, unknown>
          posts.push({ url, body })

          if (url.endsWith('/messages')) {
            return Promise.resolve(Response.json(details.get(id)!.session))
          }

          const next = `s${details.size + 1}`
          const at = body.autoCompactedAt
          details.forEach((item) => {
            item.session = { ...item.session, status: 'completed' }
          })
          const session = makeSession({ id: next, status: 'idle', cliSessionId: `cli-${next}`, createdAt: 1000 + details.size, endedAt: null })
          details.set(next, {
            session,
            messages: [message(`m-${next}`, String(body.text), at ? 2 : 1)],
            events: at ? [{ seq: 1, type: 'notice', at: 1, data: { code: 'context_compacted', message: NOTICE } }] : [],
          })
          return Promise.resolve(Response.json(session))
        }

        if (url === '/api/settings/auto-compact') {
          return Promise.resolve(Response.json({ thresholdTokens: options.threshold }))
        }

        if (url.endsWith('/stats')) {
          const size = options.used[id]
          return Promise.resolve(Response.json({ totalTokens: 1, contextUsedTokens: size?.used ?? null, contextStartTokens: size?.start ?? null }))
        }

        if (url.endsWith('/queue')) {
          return Promise.resolve(Response.json(options.queued ?? []))
        }

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([makeProvider()]))
        }

        if (url.endsWith('/tickets/t1/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ column: 'implement' })))
        }

        if (url.endsWith('/tickets/t1/sessions')) {
          return Promise.resolve(Response.json([...details.values()].map((item) => item.session)))
        }

        return Promise.resolve(Response.json(details.get(id) ?? {}))
      }),
    )
    render(
      <TicketChatPane
        projectId="p1"
        ticketId="t1"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )
    return posts
  }

  async function send(posts: unknown[], text: string) {
    const before = posts.length
    fireEvent.change(screen.getByRole('textbox', { name: 'Message to agent' }), { target: { value: text } })
    fireEvent.click(await screen.findByRole('button', { name: /^(Send|Queue)/ }))
    await waitFor(() => expect(posts).toHaveLength(before + 1))
    await waitFor(() => expect(screen.getByRole('textbox', { name: 'Message to agent' })).toHaveValue(''))
  }

  it('summarizes once at the size, says so, and then continues the new conversation', async () => {
    const posts = setup({ threshold: 200_000, used: { s1: { used: 200_000, start: 20_000 }, s2: { used: 30_000, start: 30_000 } } })
    await screen.findByText('First message')
    await send(posts, 'Second message')
    expect(posts[0]).toMatchObject({
      url: '/api/tickets/t1/sessions',
      body: { text: 'Second message', continueConversation: false, includeSummary: true, autoCompactedAt: 200_000 },
    })
    expect(await screen.findByText(NOTICE)).toBeInTheDocument()
    expect(screen.getAllByText('Second message')).toHaveLength(1)

    await send(posts, 'Third message')
    expect(posts[1]).toMatchObject({ url: '/api/sessions/s2/messages', body: { text: 'Third message' } })
  })

  it('does not repeat when the compacted conversation is already above the size', async () => {
    const posts = setup({ threshold: 200_000, used: { s1: { used: 250_000, start: 20_000 }, s2: { used: 230_000, start: 210_000 } } })
    await screen.findByText('First message')
    await send(posts, 'Second message')
    await screen.findByText(NOTICE)
    await send(posts, 'Third message')
    await send(posts, 'Fourth message')
    expect(posts.map((post) => post.url)).toEqual([
      '/api/tickets/t1/sessions', '/api/sessions/s2/messages', '/api/sessions/s2/messages',
    ])
  })

  it.each([
    ['below the size', { threshold: 200_000, used: { s1: { used: 199_999, start: 1 } } }],
    ['with Default', { threshold: null, used: { s1: { used: 900_000, start: 1 } } }],
    ['when the size is unknown', { threshold: 200_000, used: { s1: { used: null, start: null } } }],
    ['during a turn', { threshold: 200_000, used: { s1: { used: 900_000, start: 1 } }, session: { status: 'running' as const } }],
    ['while a message waits', {
      threshold: 200_000,
      used: { s1: { used: 900_000, start: 1 } },
      queued: [{ id: 'q1', text: 'Waiting message', createdAt: 1 }],
    }],
  ])('sends normally %s', async (_name, options) => {
    const posts = setup(options)
    await screen.findByText('First message')

    if ('queued' in options) {
      await screen.findByTestId('queued-followup-banner')
    }

    await send(posts, 'Second message')
    expect(posts).toHaveLength(1)
    expect(posts[0]!.url).toBe('/api/sessions/s1/messages')
    expect(screen.queryByText(NOTICE)).not.toBeInTheDocument()
  })
})

describe('TicketChatPane Lead side chat routing (LEAD-01, LEAD-03)', () => {
  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  it('LEAD-01: never routes Ask or WriterBar through Worker 1 when workers and reviewer appear first in sessions list', async () => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = []
    const worker1 = {
      ...makeSession({ id: 'sess-w1', workflowStep: 'implement', status: 'running', agentLabel: 'Worker 1' }),
      agentRole: 'worker',
    }
    const worker2 = {
      ...makeSession({ id: 'sess-w2', workflowStep: 'implement', status: 'running', agentLabel: 'Worker 2' }),
      agentRole: 'worker',
    }
    const reviewer = {
      ...makeSession({ id: 'sess-rev', workflowStep: 'codeReview', status: 'running', agentLabel: 'Reviewer 1' }),
      agentRole: 'reviewer',
    }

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
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith('/tickets/t-43/workflow')) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: 't-43', column: 'implement', substate: 'running' })))
        }

        if (url.endsWith('/tickets/t-43/sessions')) {
          return Promise.resolve(Response.json([worker1, worker2, reviewer]))
        }

        if (url.endsWith('/tickets/t-43/lead-chat/messages') && method === 'POST') {
          const payload = body as { text: string; requestId: string }
          return Promise.resolve(
            Response.json({
              ticketId: 't-43',
              lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
              column: 'implement',
              substate: 'running',
              reason: null,
              revision: 1,
              workers: [],
              messages: [
                {
                  id: 'lm-1',
                  text: payload.text,
                  state: 'waiting',
                  answer: null,
                  problem: null,
                  proposalId: null,
                  lead: null,
                  createdAt: 1000,
                  answeredAt: null,
                },
              ],
              proposals: [],
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        ticketId="t-43"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    // Switch intent to Ask and submit a progress question.
    const modeBtn = await screen.findByRole('button', { name: 'Prompt options and intent' })
    fireEvent.click(modeBtn)
    fireEvent.click(screen.getByRole('menuitemradio', { name: /Ask/ }))

    const input = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(input, { target: { value: 'How far are both workers?' } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    await waitFor(() => {
      const posts = calls.filter((c) => c.method === 'POST')
      expect(posts).toHaveLength(1)
      expect(posts[0]?.url).toBe('/api/tickets/t-43/lead-chat/messages')
      expect((posts[0]?.body as { text: string; requestId: string }).text).toBe('How far are both workers?')
    })

    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/sessions/'))).toBe(false)
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/sessions'))).toBe(false)
    expect(calls.some((c) => c.url.includes('/interrupt'))).toBe(false)
  })

  it.each(['plan', 'implement', 'codeReview'] as const)(
    'LEAD-03: sends %s Ask progress questions immediately to lead-chat without queuing or touching step sessions',
    async (column) => {
    const calls: Array<{ method: string; url: string; body?: unknown }> = []
    const stepSession = {
      ...makeSession({ id: `sess-${column}`, workflowStep: column, status: 'running' }),
      agentRole: column === 'codeReview' ? 'reviewer' : 'lead',
    }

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
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, providers: [] }))
        }

        if (url.endsWith(`/tickets/t-${column}/workflow`)) {
          return Promise.resolve(Response.json(makeWorkflow({ ticketId: `t-${column}`, column, substate: 'running' })))
        }

        if (url.endsWith(`/tickets/t-${column}/sessions`)) {
          return Promise.resolve(Response.json([stepSession]))
        }

        if (url.endsWith(`/tickets/t-${column}/lead-chat/messages`) && method === 'POST') {
          const payload = body as { text: string; requestId: string }
          return Promise.resolve(
            Response.json({
              ticketId: `t-${column}`,
              lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
              column,
              substate: 'running',
              reason: null,
              revision: 1,
              workers: [],
              messages: [
                {
                  id: 'lm-1',
                  text: payload.text,
                  state: 'waiting',
                  answer: null,
                  problem: null,
                  proposalId: null,
                  lead: null,
                  createdAt: 1000,
                  answeredAt: null,
                },
              ],
              proposals: [],
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <TicketChatPane
        projectId="p1"
        ticketId={`t-${column}`}
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        activeTerminal={null}
        onFocusChanges={vi.fn()}
        onFocusTerminal={vi.fn()}
      />,
    )

    if (column !== 'plan') {
      const modeBtn = await screen.findByRole('button', { name: 'Prompt options and intent' })
      fireEvent.click(modeBtn)
      fireEvent.click(screen.getByRole('menuitemradio', { name: /Ask/ }))
    } else {
      await waitFor(() => expect(screen.getByRole('textbox', { name: 'Message to agent' })).toBeEnabled())
    }

    const input = screen.getByRole('textbox', { name: 'Message to agent' })
    fireEvent.change(input, { target: { value: `Status of ${column}?` } })
    fireEvent.click(screen.getByRole('button', { name: 'Send message' }))

    await waitFor(() => {
      const posts = calls.filter((c) => c.method === 'POST')
      expect(posts).toHaveLength(1)
      expect(posts[0]?.url).toBe(`/api/tickets/t-${column}/lead-chat/messages`)
      expect((posts[0]?.body as { text: string }).text).toBe(`Status of ${column}?`)
    })

    // Never queued in React state, never sent to the running step/reviewer session, never mutated workflow.
    expect(screen.queryByText(/Question queued until planning pauses/i)).not.toBeInTheDocument()
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/sessions'))).toBe(false)
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/workflow'))).toBe(false)
  })
})
