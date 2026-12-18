import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { TerminalDescriptor } from '../../lib/terminals'
import type { ActivityEntry } from './activityFeed'
import { ACTIVITY_TAB_ID, AgentDock, DOCK, LOGS_TAB_ID } from './AgentDock'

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
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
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

  it('fans out terminal input to all Ctrl+clicked grouped tabs when Broadcast is enabled', () => {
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
    const broadcastBtn = screen.getByRole('button', { name: /Broadcast input/ })
    expect(broadcastBtn).toHaveAttribute('aria-pressed', 'false')

    fireEvent.click(tabA, { ctrlKey: true })
    fireEvent.click(tabB, { ctrlKey: true })

    expect(tabA).toHaveAttribute('data-grouped', 'true')
    expect(tabB).toHaveAttribute('data-grouped', 'true')
    expect(broadcastBtn).toHaveAttribute('aria-pressed', 'true')

    fireEvent.click(screen.getByRole('button', { name: 'Type in term-a' }))
    expect(onTerminalInput).toHaveBeenCalledWith('term-a', 'run tests\r')
    expect(onTerminalInput).toHaveBeenCalledWith('term-b', 'run tests\r')

    // Turning Broadcast off routes input only to the active terminal while keeping tabs underlined.
    expect(screen.getByTestId('broadcast-active-indicator')).toHaveTextContent('Broadcast · 2 tabs')
    onTerminalInput.mockClear()
    fireEvent.click(broadcastBtn)
    expect(broadcastBtn).toHaveAttribute('aria-pressed', 'false')
    expect(screen.queryByTestId('broadcast-active-indicator')).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Type in term-a' }))
    expect(onTerminalInput).toHaveBeenCalledTimes(1)
    expect(onTerminalInput).toHaveBeenCalledWith('term-a', 'run tests\r')
  })

  it('closes any running or exited terminal tab via per-tab × or header × button, launches via +, and maximizes on handle double-click', () => {
    const runningTerm = makeTerminal({ terminalId: 'term-run', ticketId: 't1', ticketKey: 'DSDR-2468', status: 'running' })
    const exitedTerm = makeTerminal({
      terminalId: 'term-done',
      ticketId: 't2',
      ticketKey: 'DSDR-2469',
      provider: 'codex',
      status: 'exited',
      exitCode: 0,
    })
    const onDismissTerminal = vi.fn()
    const onOpenTerminalForSelected = vi.fn()
    const onHeightChange = vi.fn()
    const onSelectTab = vi.fn()

    render(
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
        onOpenTerminalForSelected={onOpenTerminalForSelected}
        onTerminalInput={vi.fn()}
        onTerminalResize={vi.fn()}
        onDismissTerminal={onDismissTerminal}
      />,
    )

    // Per-tab × works on running terminal tab without selecting another tab.
    fireEvent.click(screen.getByRole('button', { name: 'Close DSDR-2468 · Claude Code terminal' }))
    expect(onDismissTerminal).toHaveBeenCalledWith('term-run')

    // Per-tab × works on exited terminal tab.
    fireEvent.click(screen.getByRole('button', { name: 'Close DSDR-2469 · Codex terminal' }))
    expect(onDismissTerminal).toHaveBeenCalledWith('term-done')

    // Dock header × button also closes the active running terminal tab.
    fireEvent.click(screen.getByRole('button', { name: 'Close DSDR-2468 terminal tab' }))
    expect(onDismissTerminal).toHaveBeenCalledTimes(3)

    // + Open terminal button triggers quick launch for selected ticket.
    fireEvent.click(screen.getByRole('button', { name: 'Open terminal for DSDR-2468' }))
    expect(onOpenTerminalForSelected).toHaveBeenCalledTimes(1)

    // Double-clicking the resize handle toggles maximize height.
    fireEvent.doubleClick(screen.getByRole('separator', { name: 'Resize terminal dock' }))
    expect(onHeightChange).toHaveBeenCalled()
    expect(onHeightChange.mock.calls[0]?.[0]).toBeGreaterThan(300)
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
})
