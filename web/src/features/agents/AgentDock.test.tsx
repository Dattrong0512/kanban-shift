import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { TerminalDescriptor } from '../../lib/terminals'
import type { ActivityEntry } from './activityFeed'
import { ACTIVITY_TAB_ID, AgentDock, DOCK } from './AgentDock'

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
    vi.restoreAllMocks()
  })

  it('renders Activity tab plus coding and read-only review terminal tabs with exact role labels and no chat composer', () => {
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

    // Ctrl+click on Activity never toggles broadcast grouping.
    fireEvent.click(screen.getByRole('tab', { name: 'Activity' }), { ctrlKey: true })
    expect(onToggleTerminalGroup).toHaveBeenCalledTimes(1)
    expect(onSelectTab).toHaveBeenCalledWith(ACTIVITY_TAB_ID)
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
    onTerminalInput.mockClear()
    fireEvent.click(broadcastBtn)
    expect(broadcastBtn).toHaveAttribute('aria-pressed', 'false')
    fireEvent.click(screen.getByRole('button', { name: 'Type in term-a' }))
    expect(onTerminalInput).toHaveBeenCalledTimes(1)
    expect(onTerminalInput).toHaveBeenCalledWith('term-a', 'run tests\r')
  })
})
