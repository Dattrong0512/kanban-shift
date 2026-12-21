import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, describe, expect, it, vi } from 'vitest'
import type { AgentSummary } from './agentApi'
import { ApiError } from '../../lib/api'
import type { TerminalDescriptor } from './terminalApi'
import type { ActivityEntry } from './activityFeed'
import { ACTIVITY_TAB_ID, AgentDock, DOCK, LOGS_TAB_ID } from './AgentDock'
import { resetDockProvidersStore } from './useDockProviders'

vi.mock('./TerminalView', () => ({
  TerminalView: ({
    terminal,
    active,
    onInput,
  }: {
    terminal: TerminalDescriptor
    active: boolean
    onInput: (terminalId: string, data: string) => void
  }) => (
    <div data-testid={`mock-term-${terminal.terminalId}`} data-active={active ? 'true' : 'false'}>
      Mock terminal {terminal.ticketKey}
      <button type="button" onClick={() => onInput(terminal.terminalId, 'run tests\r')}>
        Type in {terminal.terminalId}
      </button>
    </div>
  ),
}))

function makeTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-code',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'DSDR-2471',
    provider: 'claudeCode',
    profileId: null,
    model: 'sonnet',
    effort: 'medium',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: 'cli-1',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo.worktrees\\DSDR-2471',
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: true,
    exitCode: null,
    errorDetail: null,
    cols: 80,
    rows: 24,
    createdAt: 1000,
    startedAt: 1001,
    endedAt: null,
    ...over,
  }
}

const sampleActivities: ActivityEntry[] = [
  { id: 'a1', at: 1_765_700_000_000, ticketId: 't1', ticketKey: 'DSDR-2471', message: 'Implement · edited MatchStatusMapper.cs' },
  { id: 'a2', at: 1_765_699_900_000, ticketId: 't2', ticketKey: 'DSDR-2450', message: 'Code Review approved · 0 blockers' },
]

describe('AgentDock', () => {
  beforeAll(async () => {
    await Promise.all([import('../tickets/TicketLogs'), import('./TerminalTabPanel')])
  }, 15000)

  afterEach(() => {
    resetDockProvidersStore()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('mounts only the visible terminal pane and keeps inactive tab targets', async () => {
    const first = makeTerminal()
    const second = makeTerminal({ terminalId: 'term-review', ticketKey: 'DSDR-2472' })
    const props = {
      terminals: [first, second],
      onSelectTab: vi.fn(),
      collapsed: false,
      onCollapsedChange: vi.fn(),
      height: 360,
      onHeightChange: vi.fn(),
      activities: [],
      realtime: null,
      selectedTicketId: first.ticketId,
      selectedTicketKey: first.ticketKey,
      onTerminalInput: vi.fn(),
      onTerminalResize: vi.fn(),
    }

    const { rerender } = render(<AgentDock {...props} activeTab={first.terminalId} />)
    expect(await screen.findByTestId('mock-term-term-code')).toHaveAttribute('data-active', 'true')
    expect(screen.queryByTestId('mock-term-term-review')).not.toBeInTheDocument()
    const reviewTab = screen.getByRole('tab', { name: /DSDR-2472/ })
    const inactivePanel = document.getElementById(reviewTab.getAttribute('aria-controls') ?? '')
    expect(inactivePanel).toHaveAttribute('hidden')

    rerender(<AgentDock {...props} activeTab={ACTIVITY_TAB_ID} />)
    expect(screen.queryByTestId('mock-term-term-code')).not.toBeInTheDocument()
  })

  it('renders Activity and Logs tabs plus coding and read-only review terminal tabs with exact role labels and no chat composer', () => {
    const codeTerm = makeTerminal()
    const reviewTerm = makeTerminal({
      terminalId: 'term-review',
      ticketId: 't2',
      ticketKey: 'DSDR-2471',
      provider: 'codex',
      role: 'review',
      isReadOnly: true,
      permissionMode: 'readOnly',
      holdsWorkspaceLease: false,
      status: 'exited',
      exitCode: 0,
    })

    const onSelectTicket = vi.fn()
    render(
      <AgentDock
        terminals={[codeTerm, reviewTerm]}
        activeTab={ACTIVITY_TAB_ID}
        onSelectTab={vi.fn()}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={DOCK.initial}
        onHeightChange={vi.fn()}
        activities={sampleActivities}
        realtime={null}
        onSelectTicket={onSelectTicket}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    const tablist = screen.getByRole('tablist', { name: 'Terminal tabs' })
    expect(within(tablist).queryByRole('button')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Close DSDR-2471 · Claude/ })).toHaveClass('size-6')
    expect(screen.getByRole('tab', { name: 'DSDR-2471 · Claude Code, Your turn' })).toHaveAttribute('data-tab-status', 'your_turn')
    const tabs = within(tablist).getAllByRole('tab')
    expect(tabs.map((tab) => tab.textContent?.trim())).toEqual([
      'Activity',
      'Logs',
      'DSDR-2471 · Claude Code',
      'DSDR-2471 · Codex review',
    ])

    // Activity feed renders ticket keys and messages, and clicking a ticket key selects it.
    const activityList = screen.getByRole('list', { name: 'Project activity' })
    expect(activityList).toHaveTextContent('DSDR-2471')
    expect(activityList).toHaveTextContent('Implement · edited MatchStatusMapper.cs')
    fireEvent.click(within(activityList).getByRole('button', { name: 'DSDR-2471' }))
    expect(onSelectTicket).toHaveBeenCalledWith('t1')

    // No separate chat composer, no Clear button, no textarea.
    expect(screen.queryByRole('textbox')).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Clear/i })).not.toBeInTheDocument()
  })

  it('collapses down to the tab bar and resizes vertically via keyboard on the horizontal ResizeHandle', () => {
    const onCollapsedChange = vi.fn()
    const onHeightChange = vi.fn()
    const { rerender } = render(
      <AgentDock
        terminals={[makeTerminal()]}
        activeTab="term-code"
        onSelectTab={vi.fn()}
        collapsed={false}
        onCollapsedChange={onCollapsedChange}
        height={300}
        onHeightChange={onHeightChange}
        activities={[]}
        realtime={null}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    const dock = screen.getByRole('region', { name: 'Agent terminals' })
    expect(dock.style.height).toBe('300px')

    const sep = screen.getByRole('separator', { name: 'Resize terminal dock' })
    expect(sep).toHaveAttribute('aria-orientation', 'horizontal')
    fireEvent.keyDown(sep, { key: 'ArrowUp' })
    expect(onHeightChange).toHaveBeenCalledWith(316)

    fireEvent.click(screen.getByRole('button', { name: 'Collapse terminal dock' }))
    expect(onCollapsedChange).toHaveBeenCalledWith(true)

    rerender(
      <AgentDock
        terminals={[makeTerminal()]}
        activeTab="term-code"
        onSelectTab={vi.fn()}
        collapsed
        onCollapsedChange={onCollapsedChange}
        height={300}
        onHeightChange={onHeightChange}
        activities={[]}
        realtime={null}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    expect(dock.style.height).toBe(`${DOCK.collapsedHeight}px`)
    expect(screen.queryByRole('separator', { name: 'Resize terminal dock' })).not.toBeInTheDocument()
  })

  it('supports Ctrl+click tab grouping seam for Phase 3 broadcast without grouping Activity', () => {
    const onSelectTab = vi.fn()
    const onToggleTerminalGroup = vi.fn()

    render(
      <AgentDock
        terminals={[makeTerminal()]}
        activeTab={ACTIVITY_TAB_ID}
        onSelectTab={onSelectTab}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={vi.fn()}
        activities={[]}
        realtime={null}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
        groupedTerminalIds={new Set(['term-code'])}
        onToggleTerminalGroup={onToggleTerminalGroup}
      />,
    )

    const termTab = screen.getByRole('tab', { name: /DSDR-2471 · Claude Code/ })
    expect(termTab).toHaveAttribute('data-grouped', 'true')

    fireEvent.click(termTab, { ctrlKey: true })
    expect(onToggleTerminalGroup).toHaveBeenCalledWith('term-code')
    expect(onSelectTab).not.toHaveBeenCalled()

    // Ctrl+click on Activity or Logs never toggles broadcast grouping.
    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }), { ctrlKey: true })
    expect(onToggleTerminalGroup).toHaveBeenCalledTimes(1)
    expect(onSelectTab).toHaveBeenCalledWith(ACTIVITY_TAB_ID)

    fireEvent.click(screen.getByRole('tab', { name: 'Logs' }), { ctrlKey: true })
    expect(onToggleTerminalGroup).toHaveBeenCalledTimes(1)
    expect(onSelectTab).toHaveBeenCalledWith(LOGS_TAB_ID)
  })

  it('renders selected ticket Logs inside the dock with Open in terminal for read-only review sessions', async () => {
    const onResume = vi.fn(async () => undefined)
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url.endsWith('/sessions')) {
          return Promise.resolve(
            Response.json([
              {
                id: 'sess-review',
                projectId: 'p1',
                ticketId: 't1',
                provider: 'codex',
                profileId: null,
                model: 'gpt-6.2-sol',
                mode: 'review',
                status: 'completed',
                statusCode: null,
                statusDetail: null,
                lastSeq: 1,
                steering: 'none',
                usage: null,
                createdAt: 2000,
                startedAt: 2000,
                endedAt: 2500,
                queuePosition: null,
                cliSessionId: 'codex-cli-9',
                workflowStep: 'codeReview',
              },
              {
                id: 'sess-code',
                projectId: 'p1',
                ticketId: 't1',
                provider: 'claudeCode',
                profileId: null,
                model: 'sonnet',
                mode: 'write',
                status: 'completed',
                statusCode: null,
                statusDetail: null,
                lastSeq: 1,
                steering: 'none',
                usage: null,
                createdAt: 1000,
                startedAt: 1000,
                endedAt: 1500,
                queuePosition: null,
                cliSessionId: 'claude-cli-4',
                workflowStep: 'implement',
              },
            ]),
          )
        }

        if (url.endsWith('/workflow')) {
          return Promise.resolve(Response.json({ steps: [] }))
        }

        return Promise.resolve(Response.json({ events: [] }))
      }),
    )

    render(
      <AgentDock
        terminals={[makeTerminal()]}
        activeTab={LOGS_TAB_ID}
        onSelectTab={vi.fn()}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={vi.fn()}
        activities={[]}
        realtime={null}
        projectId="p1"
        selectedTicketId="t1"
        selectedTicketKey="DSDR-2471"
        onResumeSessionInTerminal={onResume}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    const reviewToggle = await screen.findByRole('button', { name: /Codex · Review agent/ })
    expect(screen.getByRole('button', { name: /Claude Code · Code agent/ })).toBeInTheDocument()

    fireEvent.click(reviewToggle)
    expect(screen.getByText('Read-only · does not change the verdict')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Open in terminal' }))
    await waitFor(() =>
      expect(onResume).toHaveBeenCalledWith('t1', {
        provider: 'codex',
        role: 'review',
        permissionMode: 'readOnly',
        resumeSessionId: 'sess-review',
        cliSessionId: 'codex-cli-9',
      }),
    )
  })

  it('moves Broadcast toggle into the overflow menu, shows Broadcast indicator in tab bar only while ON, and fans out input to grouped tabs', () => {
    const first = makeTerminal({ terminalId: 'term-a', ticketId: 't1', ticketKey: 'DSDR-2471' })
    const second = makeTerminal({ terminalId: 'term-b', ticketId: 't2', ticketKey: 'DSDR-2472', provider: 'codex' })
    const onTerminalInput = vi.fn()

    render(
      <AgentDock
        terminals={[first, second]}
        activeTab="term-a"
        onSelectTab={vi.fn()}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={vi.fn()}
        activities={[]}
        realtime={null}
        onTerminalInput={onTerminalInput}
        onTerminalResize={vi.fn()}
      />,
    )

    const tabA = screen.getByRole('tab', { name: /DSDR-2471 · Claude Code/ })
    const tabB = screen.getByRole('tab', { name: /DSDR-2472 · Codex/ })

    // Tab bar does NOT show a Broadcast pill when broadcast is OFF.
    expect(screen.queryByTestId('broadcast-active-indicator')).not.toBeInTheDocument()

    fireEvent.click(tabA, { ctrlKey: true })
    fireEvent.click(tabB, { ctrlKey: true })

    expect(tabA).toHaveAttribute('data-grouped', 'true')
    expect(tabB).toHaveAttribute('data-grouped', 'true')
    expect(screen.getByTestId('broadcast-active-indicator')).toHaveTextContent('Broadcast · 2 tabs')

    fireEvent.click(screen.getByRole('button', { name: 'Type in term-a' }))
    expect(onTerminalInput).toHaveBeenCalledWith('term-a', 'run tests\r')
    expect(onTerminalInput).toHaveBeenCalledWith('term-b', 'run tests\r')

    // Turning Broadcast off via the ⋯ overflow menu hides the tab-bar pill and routes input only to the active terminal.
    onTerminalInput.mockClear()
    const panelA = document.getElementById('dock-panel-term-a')!
    fireEvent.click(within(panelA).getByRole('button', { name: 'More terminal actions' }))
    const broadcastItem = screen.getByRole('menuitemcheckbox', { name: /Broadcast input/ })
    expect(broadcastItem).toHaveAttribute('aria-checked', 'true')
    fireEvent.click(broadcastItem)

    expect(screen.queryByTestId('broadcast-active-indicator')).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Type in term-a' }))
    expect(onTerminalInput).toHaveBeenCalledTimes(1)
    expect(onTerminalInput).toHaveBeenCalledWith('term-a', 'run tests\r')
  })

  it('confirms before closing an active terminal tab (Keep running vs Stop agent), closes ended tabs immediately, launches via +, and maximizes on double-click (B17)', () => {
    const runningTerm = makeTerminal({ terminalId: 'term-run', ticketId: 't1', ticketKey: 'DSDR-2468', status: 'running' })
    const exitedTerm = makeTerminal({
      terminalId: 'term-done',
      ticketId: 't2',
      ticketKey: 'DSDR-2469',
      provider: 'codex',
      status: 'exited',
      exitCode: 0,
    })
    const onHideTerminal = vi.fn()
    const onDismissTerminal = vi.fn()
    const onStopTerminal = vi.fn()
    const onOpenTerminalForSelected = vi.fn()
    const onHeightChange = vi.fn()
    const onSelectTab = vi.fn()

    const { rerender } = render(
      <AgentDock
        terminals={[runningTerm, exitedTerm]}
        activeTab="term-run"
        onSelectTab={onSelectTab}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={onHeightChange}
        activities={sampleActivities}
        realtime={null}
        selectedTicketId="t1"
        selectedTicketKey="DSDR-2468"
        focusRequest={0}
        onOpenTerminalForSelected={onOpenTerminalForSelected}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
        onStopTerminal={onStopTerminal}
        onHideTerminal={onHideTerminal}
        onDismissTerminal={onDismissTerminal}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Close ended tabs' }))
    expect(onDismissTerminal.mock.calls).toEqual([['term-done']])
    onDismissTerminal.mockClear()

    // Clicking × on an already-ended tab closes immediately without confirmation.
    fireEvent.click(screen.getByRole('button', { name: 'Close DSDR-2469 · Codex terminal' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(onDismissTerminal).toHaveBeenCalledWith('term-done')

    // Clicking × on a running tab opens the Keep running / Stop agent confirmation dialog.
    fireEvent.click(screen.getByRole('button', { name: 'Close DSDR-2468 · Claude Code terminal' }))
    const dialog = screen.getByRole('alertdialog')
    expect(within(dialog).getByRole('button', { name: 'Keep running' })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Stop agent' })).toBeInTheDocument()

    // Keep running hides the tab without stopping or dismissing the PTY.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Keep running' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(onHideTerminal).toHaveBeenCalledWith('term-run')
    expect(onDismissTerminal).toHaveBeenCalledTimes(1)
    expect(onStopTerminal).not.toHaveBeenCalled()

    // Refocusing the hidden running terminal restores its tab.
    rerender(
      <AgentDock
        terminals={[runningTerm, exitedTerm]}
        activeTab="term-run"
        onSelectTab={onSelectTab}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={onHeightChange}
        activities={sampleActivities}
        realtime={null}
        selectedTicketId="t1"
        selectedTicketKey="DSDR-2468"
        focusRequest={1}
        onOpenTerminalForSelected={onOpenTerminalForSelected}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
        onStopTerminal={onStopTerminal}
        onDismissTerminal={onDismissTerminal}
      />,
    )
    expect(screen.getByRole('tab', { name: /DSDR-2468 · Claude Code/ })).toBeInTheDocument()

    // Tab close × confirms on an active tab, and Stop agent dismisses it.
    fireEvent.click(screen.getByRole('button', { name: 'Close DSDR-2468 · Claude Code terminal' }))
    const stopDialog = screen.getByRole('alertdialog')
    fireEvent.click(within(stopDialog).getByRole('button', { name: 'Stop agent' }))
    expect(onDismissTerminal).toHaveBeenCalledWith('term-run')

    // + Open terminal button triggers quick launch for selected ticket.
    fireEvent.click(screen.getByRole('button', { name: 'Open terminal for DSDR-2468' }))
    expect(onOpenTerminalForSelected).toHaveBeenCalledTimes(1)

    // Tab bar maximize button toggles maximize height.
    fireEvent.click(screen.getByRole('button', { name: 'Maximize terminal dock height' }))
    expect(onHeightChange).toHaveBeenCalled()
    expect(onHeightChange.mock.calls[0]?.[0]).toBeGreaterThan(300)

    // Double-clicking the resize handle restores height.
    fireEvent.doubleClick(screen.getByRole('separator', { name: 'Resize terminal dock' }))
    expect(onHeightChange).toHaveBeenCalledTimes(2)
  })

  it('surfaces inline errors and 409 terminal_already_open conflict dialog with Go to open terminal and Stop it and resume from Logs (B03, B14)', async () => {
    const codexRunning = makeTerminal({
      terminalId: 'term-codex-open',
      ticketId: 't1',
      ticketKey: 'DSDR-2471',
      provider: 'codex',
      status: 'running',
    })
    const onSelectTab = vi.fn()
    let resumeAttempts = 0
    const onResume = vi.fn(async () => {
      resumeAttempts += 1

      if (resumeAttempts === 1) {
        throw new ApiError(409, 'This ticket already has an active terminal.', 'terminal_already_open', null, {
          activeTerminalId: 'term-codex-open',
        })
      }

      if (resumeAttempts === 2) {
        throw new ApiError(409, 'This ticket already has an active terminal.', 'terminal_already_open', null, {
          activeTerminalId: 'term-codex-open',
        })
      }
    })

    const fetchCalls: Array<{ url: string; method: string; body?: string }> = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        fetchCalls.push({ url, method: init?.method ?? 'GET', body: typeof init?.body === 'string' ? init.body : undefined })

        if (url.endsWith('/sessions')) {
          return Promise.resolve(
            Response.json([
              {
                id: 'sess-claude',
                projectId: 'p1',
                ticketId: 't1',
                provider: 'claudeCode',
                profileId: null,
                model: 'sonnet',
                mode: 'write',
                status: 'awaitingApproval',
                statusCode: null,
                statusDetail: null,
                lastSeq: 2,
                steering: 'none',
                usage: null,
                createdAt: 2000,
                startedAt: 2000,
                endedAt: null,
                queuePosition: null,
                cliSessionId: 'claude-cli-42',
                workflowStep: 'implement',
                pendingApproval: {
                  requestId: 'req-99',
                  toolName: 'Bash',
                  description: 'Run deployment script',
                  input: { command: 'make deploy' },
                  reason: 'Commands outside the allowlist require approval.',
                  canRemember: true,
                  createdAt: 2005,
                },
              },
            ]),
          )
        }

        if (url.endsWith('/workflow')) {
          return Promise.resolve(Response.json({ steps: [] }))
        }

        if (url === '/api/terminals/term-codex-open/stop') {
          return Promise.resolve(Response.json({ ...codexRunning, status: 'stopped' }))
        }

        if (url === '/api/sessions/sess-claude/approvals/req-99') {
          return Promise.resolve(Response.json({ id: 'sess-claude', status: 'running' }))
        }

        return Promise.resolve(Response.json({ events: [] }))
      }),
    )

    render(
      <AgentDock
        terminals={[codexRunning]}
        activeTab={LOGS_TAB_ID}
        onSelectTab={onSelectTab}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={vi.fn()}
        activities={[]}
        realtime={null}
        projectId="p1"
        selectedTicketId="t1"
        selectedTicketKey="DSDR-2471"
        onResumeSessionInTerminal={onResume}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    // B14: awaitingApproval session auto-opens with ApprovalCard showing tool, command, and Allow/Deny buttons.
    expect(await screen.findByText(/The agent asks to use Bash/)).toBeInTheDocument()
    expect(screen.getByText('make deploy')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Allow once' }))
    await waitFor(() =>
      expect(fetchCalls).toContainEqual(
        expect.objectContaining({
          url: '/api/sessions/sess-claude/approvals/req-99',
          method: 'POST',
          body: JSON.stringify({ decision: 'allow' }),
        }),
      ),
    )

    // B03: First click hits 409 terminal_already_open -> dialog opens -> Go to open terminal focuses active terminal.
    fireEvent.click(screen.getByRole('button', { name: 'Open in terminal' }))
    const dialog1 = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog1).getByRole('button', { name: 'Go to open terminal' }))
    expect(onSelectTab).toHaveBeenCalledWith('term-codex-open')

    // B03/PR4: Second click hits 409 -> Stop it and resume atomically replaces active terminal via replaceTerminalId.
    fireEvent.click(screen.getByRole('button', { name: 'Open in terminal' }))
    const dialog2 = await screen.findByRole('alertdialog')
    fireEvent.click(within(dialog2).getByRole('button', { name: 'Stop it and resume this one' }))

    await waitFor(() => expect(onResume).toHaveBeenCalledTimes(3))
    expect(onResume).toHaveBeenLastCalledWith('t1', {
      provider: 'claudeCode',
      role: 'code',
      resumeSessionId: 'sess-claude',
      cliSessionId: 'claude-cli-42',
      replaceTerminalId: 'term-codex-open',
    })
  })

  it('mutates dock height directly on the DOM during pointer drag and commits React state only on pointer-up', () => {
    const onHeightChange = vi.fn()
    render(
      <AgentDock
        terminals={[makeTerminal()]}
        activeTab="term-code"
        onSelectTab={vi.fn()}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={onHeightChange}
        activities={[]}
        realtime={null}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    const dock = screen.getByRole('region', { name: 'Agent terminals' })
    const handle = screen.getByRole('separator', { name: 'Resize terminal dock' })
    expect(dock.style.height).toBe('300px')

    fireEvent.pointerDown(handle, { pointerId: 1, clientY: 500 })
    fireEvent.pointerMove(handle, { pointerId: 1, clientY: 460 })
    fireEvent.pointerMove(handle, { pointerId: 1, clientY: 420 })

    // DOM height updates live during drag without calling React state setter.
    expect(dock.style.height).toBe('380px')
    expect(onHeightChange).not.toHaveBeenCalled()

    // React state commits once on pointer-up.
    fireEvent.pointerUp(handle, { pointerId: 1, clientY: 420 })
    expect(onHeightChange).toHaveBeenCalledTimes(1)
    expect(onHeightChange).toHaveBeenCalledWith(380)
  })

  it('drives tab status icons, tooltips, and aria-labels from AgentSummary activity across Working, Needs you, Your turn, Resumable, and Failed (B21)', () => {
    const working = makeTerminal({ terminalId: 'term-w', ticketId: 't1', ticketKey: 'DSDR-101', status: 'running' })
    const needsYou = makeTerminal({ terminalId: 'term-n', ticketId: 't2', ticketKey: 'DSDR-102', status: 'running' })
    const yourTurn = makeTerminal({ terminalId: 'term-y', ticketId: 't3', ticketKey: 'DSDR-103', status: 'running' })
    const resumable = makeTerminal({
      terminalId: 'term-r',
      ticketId: 't4',
      ticketKey: 'DSDR-104',
      status: 'interrupted',
      resume: { state: 'ready', reason: null },
    })
    const failed = makeTerminal({
      terminalId: 'term-f',
      ticketId: 't5',
      ticketKey: 'DSDR-105',
      status: 'failed',
      errorDetail: 'CLI crashed',
    })

    const baseSummary = (over: Partial<AgentSummary>): AgentSummary => ({
      ticketId: 't1',
      projectId: 'p1',
      status: 'running',
      provider: 'claudeCode',
      model: 'opus',
      effort: 'high',
      lastLine: null,
      contextPercent: 40,
      needsUser: false,
      needsUserReason: null,
      updatedAt: 1000,
      ...over,
    })

    const summaries = new Map<string, AgentSummary>([
      ['t1', baseSummary({ ticketId: 't1', status: 'running', needsUser: false })],
      ['t2', baseSummary({ ticketId: 't2', status: 'needs_user', needsUser: true, needsUserReason: 'Waiting for answer' })],
      ['t3', baseSummary({ ticketId: 't3', status: 'completed', needsUser: false })],
    ])

    render(
      <AgentDock
        terminals={[working, needsYou, yourTurn, resumable, failed]}
        activeTab="term-r"
        onSelectTab={vi.fn()}
        collapsed={false}
        onCollapsedChange={vi.fn()}
        height={300}
        onHeightChange={vi.fn()}
        activities={[]}
        realtime={null}
        agentSummaries={summaries}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    expect(screen.getByRole('tab', { name: 'DSDR-101 · Claude Code, Working' })).toHaveAttribute('data-tab-status', 'working')
    expect(screen.getByRole('tab', { name: 'DSDR-102 · Claude Code, Needs you' })).toHaveAttribute('data-tab-status', 'needs_you')
    expect(screen.getByRole('tab', { name: 'DSDR-103 · Claude Code, Your turn' })).toHaveAttribute('data-tab-status', 'your_turn')
    expect(screen.getByRole('tab', { name: 'DSDR-104 · Claude Code, Resumable' })).toHaveAttribute('data-tab-status', 'resumable')
    expect(screen.getByRole('tab', { name: 'DSDR-105 · Claude Code, Failed' })).toHaveAttribute('data-tab-status', 'failed')

    // Ended/interrupted active terminal keeps scrollback surface mounted AND renders SessionEndedBar.
    expect(screen.getByTestId('mock-term-term-r')).toBeInTheDocument()
    expect(screen.getByRole('status', { name: 'Session ended for DSDR-104' })).toBeInTheDocument()
  })

  it('handles Alt+1..9 tab focus and Alt+` dock collapse/expand keyboard shortcuts (B26)', () => {
    const first = makeTerminal({ terminalId: 'term-1', ticketId: 't1', ticketKey: 'DSDR-2468' })
    const second = makeTerminal({ terminalId: 'term-2', ticketId: 't2', ticketKey: 'DSDR-2471', provider: 'codex' })
    const onSelectTab = vi.fn()
    const onCollapsedChange = vi.fn()

    render(
      <AgentDock
        terminals={[first, second]}
        activeTab={ACTIVITY_TAB_ID}
        onSelectTab={onSelectTab}
        collapsed
        onCollapsedChange={onCollapsedChange}
        height={300}
        onHeightChange={vi.fn()}
        activities={[]}
        realtime={null}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
      />,
    )

    // Alt+` toggles dock expand when collapsed.
    fireEvent.keyDown(window, { key: '`', code: 'Backquote', altKey: true })
    expect(onCollapsedChange).toHaveBeenCalledWith(false)

    // Alt+2 selects Logs and expands dock.
    fireEvent.keyDown(window, { key: '2', code: 'Digit2', altKey: true })
    expect(onSelectTab).toHaveBeenCalledWith(LOGS_TAB_ID)

    // Alt+3 selects first terminal tab; Alt+4 selects second terminal tab.
    fireEvent.keyDown(window, { key: '3', code: 'Digit3', altKey: true })
    expect(onSelectTab).toHaveBeenCalledWith('term-1')

    fireEvent.keyDown(window, { key: '4', code: 'Digit4', altKey: true })
    expect(onSelectTab).toHaveBeenCalledWith('term-2')

    // Alt+1 selects Activity.
    fireEvent.keyDown(window, { key: '1', code: 'Digit1', altKey: true })
    expect(onSelectTab).toHaveBeenCalledWith(ACTIVITY_TAB_ID)
  })

  it('clamps visible dock height to compact workspace without overwriting saved height and restores when workspace grows', () => {
    let observerCallback: ResizeObserverCallback | null = null
    class MockResizeObserver {
      constructor(cb: ResizeObserverCallback) {
        observerCallback = cb
      }

      observe() {}
      unobserve() {}
      disconnect() {}
    }

    vi.stubGlobal('ResizeObserver', MockResizeObserver)

    let workspaceHeight = 428
    const onHeightChange = vi.fn()
    const { container } = render(
      <div data-testid="workspace">
        <AgentDock
          terminals={[makeTerminal()]}
          activeTab={LOGS_TAB_ID}
          onSelectTab={vi.fn()}
          collapsed={false}
          onCollapsedChange={vi.fn()}
          height={448}
          onHeightChange={onHeightChange}
          activities={[]}
          realtime={null}
          onTerminalInput={vi.fn()}
          onTerminalResize={vi.fn()}
        />
      </div>,
    )

    const workspace = container.firstElementChild as HTMLDivElement
    Object.defineProperty(workspace, 'clientHeight', {
      configurable: true,
      get: () => workspaceHeight,
    })

    const dock = screen.getByRole('region', { name: 'Agent terminals' })
    const sep = screen.getByRole('separator', { name: 'Resize terminal dock' })

    // Shrinking workspace to 428px reserves 192px for Board toolbar + content -> 236px dock limit.
    act(() => {
      observerCallback?.([], {} as ResizeObserver)
    })
    expect(dock.style.height).toBe('236px')
    expect(sep).toHaveAttribute('aria-valuemax', '236')
    expect(onHeightChange).not.toHaveBeenCalled()

    // Growing workspace back to 908px restores the preserved 448px saved height.
    workspaceHeight = 908
    act(() => {
      observerCallback?.([], {} as ResizeObserver)
    })
    expect(dock.style.height).toBe('448px')
    expect(sep).toHaveAttribute('aria-valuemax', '716')
    expect(onHeightChange).not.toHaveBeenCalled()
  })
})
