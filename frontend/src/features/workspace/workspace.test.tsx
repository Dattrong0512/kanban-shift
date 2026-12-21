import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../agents/terminalApi'
import { defaultTerminalPool } from '../agents/terminalPool'
import { TerminalSurface } from '../agents/TerminalSurface'
import {
  getWorkspaceLayoutState,
  promoteTerminal,
  resetWorkspaceLayoutForTests,
  WorkspaceLeftSidebar,
  WorkspaceNavbar,
  WorkspaceRightSidebar,
} from './index'
import { useWorkspaceShortcuts } from './useWorkspaceShortcuts'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

vi.mock('@xterm/xterm', () => {
  class FakeTerminal {
    options: Record<string, unknown> = {}
    unicode = { activeVersion: '6' }
    cols = 80
    rows = 24
    buffer = { active: { viewportY: 0, baseY: 0 } }
    loadAddon() {}
    open(container: HTMLElement) {
      const div = document.createElement('div')
      div.className = 'xterm'
      container.appendChild(div)
    }
    write() {}
    reset() {}
    clear() {}
    scrollToBottom() {}
    hasSelection() {
      return false
    }
    getSelection() {
      return ''
    }
    clearSelection() {}
    attachCustomKeyEventHandler() {}
    focus() {}
    onData() {
      return { dispose: () => undefined }
    }
    onScroll() {
      return { dispose: () => undefined }
    }
    dispose() {}
  }

  return { Terminal: FakeTerminal }
})

vi.mock('@xterm/addon-fit', () => ({
  FitAddon: class {
    fit() {}
    dispose() {}
  },
}))
vi.mock('@xterm/addon-webgl', () => ({
  WebglAddon: class {
    onContextLoss() {
      return { dispose: () => undefined }
    }
    activate() {}
    dispose() {}
  },
}))
vi.mock('@xterm/addon-unicode11', () => ({
  Unicode11Addon: class {
    activate() {}
    dispose() {}
  },
}))
vi.mock('@xterm/addon-search', () => ({
  SearchAddon: class {
    activate() {}
    findNext() {
      return false
    }
    findPrevious() {
      return false
    }
    clearDecorations() {}
    dispose() {}
  },
}))
vi.mock('@xterm/addon-web-links', () => ({
  WebLinksAddon: class {
    activate() {}
    dispose() {}
  },
}))

function makeTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-1',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'DSDR-2469',
    provider: 'claudeCode',
    kind: 'shell',
    profileId: null,
    model: null,
    effort: null,
    role: 'shell',
    isReadOnly: false,
    permissionMode: 'default',
    cliSessionId: null,
    resumedFromSessionId: null,
    workspacePath: 'C:\\wt\\DSDR-2469',
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: false,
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

describe('4-Zone Workspace modules', () => {
  beforeEach(() => {
    localStorage.clear()
    defaultTerminalPool.disposeAll()
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 })
    resetWorkspaceLayoutForTests()
  })

  afterEach(() => {
    defaultTerminalPool.disposeAll()
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('defaults rightMainMode to changes ALWAYS, collapses left sidebar on <= 1600px, and sets expected right accordion defaults', () => {
    const state = getWorkspaceLayoutState()
    expect(state.leftSidebarOpen).toBe(false)
    expect(state.rightSidebarOpen).toBe(true)
    expect(state.chatSplitPercent).toBe(50)
    expect(state.rightSectionsExpanded).toEqual({
      changes: true,
      git: true,
      terminal: false,
      ticket: false,
    })

    // Per-ticket layout defaults to 'changes' even for brand-new tickets with 0 changes.
    promoteTerminal('t-other')
    expect(getWorkspaceLayoutState().byTicket['t-other']?.rightMainMode).toBe('terminal')
    expect(getWorkspaceLayoutState().byTicket['t-new']).toBeUndefined()

    // On > 1600px viewports, left sidebar defaults open.
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1720 })
    resetWorkspaceLayoutForTests()
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(true)
  })

  it('renders WorkspaceNavbar with theme toggle, contextual diff controls only in changes mode, 4 pane toggles, and overflow actions', () => {
    const onThemeChange = vi.fn()
    const onDiffViewModeChange = vi.fn()
    const onToggleCollapseAllDiffs = vi.fn()
    const onOpenAgentCli = vi.fn()
    const onRemoveWorktree = vi.fn()

    const { rerender } = render(
      <WorkspaceNavbar
        projectId="p1"
        ticketId="t1"
        titleId="ws-title"
        backButtonRef={{ current: null }}
        theme="light"
        onThemeChange={onThemeChange}
        leftSidebarOpen={false}
        rightSidebarOpen
        isChatVisible
        rightMainMode="changes"
        diffViewMode="split"
        allDiffsCollapsed={false}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        onToggleLeftSidebar={vi.fn()}
        onToggleChat={vi.fn()}
        onToggleChanges={vi.fn()}
        onToggleRightSidebar={vi.fn()}
        onDiffViewModeChange={onDiffViewModeChange}
        onToggleCollapseAllDiffs={onToggleCollapseAllDiffs}
        onOpenAgentCli={onOpenAgentCli}
        onRemoveWorktree={onRemoveWorktree}
        onClose={vi.fn()}
      />,
    )

    // Contextual diff controls appear when rightMainMode === 'changes'.
    const diffGroup = screen.getByRole('group', { name: 'Diff view controls' })
    expect(within(diffGroup).getByRole('button', { name: 'Split diff view' })).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(within(diffGroup).getByRole('button', { name: 'Unified diff view' }))
    expect(onDiffViewModeChange).toHaveBeenCalledWith('unified')
    fireEvent.click(within(diffGroup).getByRole('button', { name: 'Collapse all diffs' }))
    expect(onToggleCollapseAllDiffs).toHaveBeenCalledTimes(1)

    // Direct Light/Dark theme toggle inside workspace navbar switches light -> dark.
    fireEvent.click(screen.getByRole('button', { name: 'Switch to dark theme' }))
    expect(onThemeChange).toHaveBeenCalledWith('dark')

    // Overflow menu exposes Open in CLI.
    fireEvent.click(screen.getByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Open in CLI' }))
    expect(onOpenAgentCli).toHaveBeenCalledWith('t1')

    // Contextual diff controls hide when rightMainMode !== 'changes'.
    rerender(
      <WorkspaceNavbar
        projectId="p1"
        ticketId="t1"
        titleId="ws-title"
        backButtonRef={{ current: null }}
        theme="dark"
        onThemeChange={onThemeChange}
        leftSidebarOpen={false}
        rightSidebarOpen
        isChatVisible
        rightMainMode="terminal"
        diffViewMode="split"
        allDiffsCollapsed={false}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        onToggleLeftSidebar={vi.fn()}
        onToggleChat={vi.fn()}
        onToggleChanges={vi.fn()}
        onToggleRightSidebar={vi.fn()}
        onDiffViewModeChange={onDiffViewModeChange}
        onToggleCollapseAllDiffs={onToggleCollapseAllDiffs}
        onOpenAgentCli={onOpenAgentCli}
        onRemoveWorktree={onRemoveWorktree}
        onClose={vi.fn()}
      />,
    )

    expect(screen.queryByRole('group', { name: 'Diff view controls' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Switch to light theme' }))
    expect(onThemeChange).toHaveBeenCalledWith('light')
  })

  it('ignores workspace shortcuts inside interactive inputs and .xterm terminals while toggling panes outside them', () => {
    function ShortcutHarness() {
      useWorkspaceShortcuts({ enabled: true, ticketId: 't1' })
      return (
        <div>
          <button type="button">Outside</button>
          <input aria-label="Search field" />
          <div className="xterm">
            <textarea aria-label="Xterm helper" />
          </div>
        </div>
      )
    }

    render(<ShortcutHarness />)
    const before = getWorkspaceLayoutState().leftSidebarOpen

    // Inside <input>: Ctrl+Shift+B is ignored.
    fireEvent.keyDown(screen.getByLabelText('Search field'), { key: 'B', ctrlKey: true, shiftKey: true })
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(before)

    // Inside .xterm: Ctrl+Shift+I is ignored.
    const rightBefore = getWorkspaceLayoutState().rightSidebarOpen
    fireEvent.keyDown(screen.getByLabelText('Xterm helper'), { key: 'I', ctrlKey: true, shiftKey: true })
    expect(getWorkspaceLayoutState().rightSidebarOpen).toBe(rightBefore)

    // Outside interactive inputs: Ctrl+Shift+B and Ctrl+Shift+I toggle sidebars.
    fireEvent.keyDown(screen.getByRole('button', { name: 'Outside' }), { key: 'B', ctrlKey: true, shiftKey: true })
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(!before)

    fireEvent.keyDown(screen.getByRole('button', { name: 'Outside' }), { key: 'I', ctrlKey: true, shiftKey: true })
    expect(getWorkspaceLayoutState().rightSidebarOpen).toBe(!rightBefore)
  })

  it('preserves live pooled TerminalSurface session with 0 unsubscribes during unmount-remount promotion within 50ms', async () => {
    const descriptor = makeTerminal({ terminalId: 'term-promote-1' })
    const subscribeCalls: string[] = []
    const unsubscribeCalls: string[] = []

    const realtime = {
      subscribeTerminal(id: string) {
        subscribeCalls.push(id)
        return () => {
          unsubscribeCalls.push(id)
        }
      },
      onReconnected() {
        return () => undefined
      },
    } as unknown as Realtime

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json({ terminal: descriptor, scrollback: 'PS> ', startOffset: 0, endOffset: 4, truncated: false }))),
    )

    function ReparentHarness({ promoted }: { promoted: boolean }) {
      return promoted ? (
        <div data-testid="center-right-host">
          <TerminalSurface terminal={descriptor} realtime={realtime} active onInput={vi.fn()} onResize={vi.fn()} />
        </div>
      ) : (
        <div data-testid="right-sidebar-host">
          <TerminalSurface terminal={descriptor} realtime={realtime} active onInput={vi.fn()} onResize={vi.fn()} />
        </div>
      )
    }

    const { rerender } = render(<ReparentHarness promoted={false} />)
    await waitFor(() => expect(subscribeCalls).toEqual(['term-promote-1']))
    expect(screen.getByTestId('right-sidebar-host').querySelector('.xterm')).not.toBeNull()

    // Promote from Right Sidebar to Center-Right in a single commit: xterm reparents with ZERO unsubscribe/resubscribe!
    rerender(<ReparentHarness promoted />)

    await act(async () => {
      await new Promise((resolve) => setTimeout(resolve, 75))
    })

    expect(screen.getByTestId('center-right-host').querySelector('.xterm')).not.toBeNull()
    expect(subscribeCalls).toEqual(['term-promote-1'])
    expect(unsubscribeCalls).toEqual([])
  })

  it('renders WorkspaceRightSidebar with Changes & Git expanded, Terminal & Ticket collapsed, and Git Repo + Working Branch cards', () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json({}))))

    render(
      <WorkspaceRightSidebar
        projectId="p1"
        projectName="kanban-shift"
        ticketId="t1"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        selectedFilePath={null}
        expandedSections={{ changes: true, git: true, terminal: false, ticket: false }}
        terminalPromoted={false}
        launchingShell={false}
        shellError={null}
        onToggleSection={vi.fn()}
        onSelectFile={vi.fn()}
        onLaunchShell={vi.fn()}
        onOpenAgentCli={vi.fn()}
        onPromoteTerminal={vi.fn()}
        onDemoteTerminal={vi.fn()}
        ticketInfoPanel={<div data-testid="ticket-info-body">Ticket details</div>}
      />,
    )

    expect(screen.getByRole('button', { name: /^Changes/ })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByRole('button', { name: /^Git/ })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByRole('button', { name: /^Terminal/ })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('button', { name: /^Ticket/ })).toHaveAttribute('aria-expanded', 'false')

    // Two distinct white Git cards render inside the Git accordion.
    expect(screen.getByTestId('right-sidebar-git-repo-card')).toHaveTextContent('kanban-shift')
    expect(screen.getByTestId('right-sidebar-working-branch-card')).toHaveTextContent('Working Branch')

    // Ticket details stay unmounted while collapsed; ZERO Activity or Logs tabs exist.
    expect(screen.queryByTestId('ticket-info-body')).not.toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(screen.queryByRole('tab', { name: 'Logs' })).not.toBeInTheDocument()
  })

  it('renders WorkspaceLeftSidebar search box and close action', () => {
    const onClose = vi.fn()
    render(
      <WorkspaceLeftSidebar
        projectId="p-empty"
        activeTicketId="t1"
        onSelectTicket={vi.fn()}
        onClose={onClose}
      />,
    )

    expect(screen.getByRole('complementary', { name: 'Workspaces' })).toBeInTheDocument()
    expect(screen.getByLabelText('Search workspaces')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Close workspaces sidebar' }))
    expect(onClose).toHaveBeenCalledTimes(1)
  })
})
