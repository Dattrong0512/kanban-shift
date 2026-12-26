import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../agents/terminalApi'
import { defaultTerminalPool } from '../agents/terminalPool'
import { TerminalSession } from '../agents/terminalSession'
import { TerminalSurface } from '../agents/TerminalSurface'
import { refreshWorkflowCards } from '../board/useWorkflowCards'
import {
  getTicketLayout,
  getWorkspaceLayoutState,
  mainModeOf,
  promoteTerminal,
  resetWorkspaceLayoutForTests,
  RightSidebarGitCard,
  setRightMainMode,
  setRightSidebarWidth,
  syncTicketStep,
  WORKSPACE_LAYOUT_STORAGE_KEY,
  WorkspaceLeftSidebar,
  WorkspaceNavbar,
  WorkspaceRightSidebar,
  WorkspaceTerminalPanel,
} from './index'
import { useWorkspaceShortcuts } from './useWorkspaceShortcuts'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

let workspaceFitCalls = 0
let workspaceClearAtlasCalls = 0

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
    clearTextureAtlas() {
      workspaceClearAtlasCalls += 1
    }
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
    fit() {
      workspaceFitCalls += 1
    }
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
    ticketKey: 'SHOP-1052',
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
    workspacePath: 'C:\\wt\\SHOP-1052',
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
    workspaceFitCalls = 0
    workspaceClearAtlasCalls = 0
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 })
    resetWorkspaceLayoutForTests()
  })

  afterEach(() => {
    defaultTerminalPool.disposeAll()
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('opens the tab that fits the step, keeps the tab the user picked until the step group changes, and never takes a terminal away', () => {
    const tab = () => mainModeOf(getTicketLayout(getWorkspaceLayoutState(), 't1'))
    syncTicketStep('t1', 'explain')
    expect(tab()).toBe('ticket')
    syncTicketStep('t1', 'plan')
    expect(tab()).toBe('plan')

    setRightMainMode('t1', 'ticket')
    syncTicketStep('t1', 'planReview')
    expect(tab()).toBe('ticket')
    syncTicketStep('t1', 'implement')
    expect(tab()).toBe('changes')

    promoteTerminal('t1')
    syncTicketStep('t1', 'plan')
    expect(tab()).toBe('terminal')

    setRightMainMode('t1', null)
    syncTicketStep('t1', 'implement')
    expect(tab()).toBeNull()
  })

  it('keeps the saved widths and moves the v1 layout over', () => {
    const state = getWorkspaceLayoutState()
    expect(state.leftSidebarOpen).toBe(false)
    expect(state.rightSidebarOpen).toBe(true)
    expect(state.rightSidebarWidth).toBe(300)
    expect(state.rightSectionsExpanded).toEqual({ files: true, git: true })

    setRightSidebarWidth(900)
    expect(getWorkspaceLayoutState().rightSidebarWidth).toBe(480)
    setRightSidebarWidth(100)
    expect(getWorkspaceLayoutState().rightSidebarWidth).toBe(240)
    expect(JSON.parse(localStorage.getItem(WORKSPACE_LAYOUT_STORAGE_KEY)!)).toMatchObject({ rightSidebarWidth: 240 })

    // On > 1600px viewports, the left sidebar opens by default.
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1720 })
    resetWorkspaceLayoutForTests()
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(true)
  })

  it('reads the v1 layout once there is no v2 layout', async () => {
    localStorage.setItem(
      'kanbanshift.workspaceLayout.v1',
      JSON.stringify({ rightSidebarWidth: 320, rightSectionsExpanded: { changes: false, git: true, terminal: true, ticket: true } }),
    )
    vi.resetModules()
    const fresh = await import('./workspaceLayoutStore')
    expect(fresh.getWorkspaceLayoutState()).toMatchObject({ rightSidebarWidth: 320, rightSectionsExpanded: { files: false, git: true } })
  })

  it('renders WorkspaceNavbar with theme toggle, contextual diff controls (including Wrap toggle) only in changes mode, single-line title, 4 pane toggles, and overflow actions', () => {
    const onThemeChange = vi.fn()
    const onDiffViewModeChange = vi.fn()
    const onToggleWrapDiffLines = vi.fn()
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
        wrapDiffLines
        allDiffsCollapsed={false}
        onToggleLeftSidebar={vi.fn()}
        onToggleChat={vi.fn()}
        onToggleMainPane={vi.fn()}
        onToggleRightSidebar={vi.fn()}
        onDiffViewModeChange={onDiffViewModeChange}
        onToggleWrapDiffLines={onToggleWrapDiffLines}
        onToggleCollapseAllDiffs={onToggleCollapseAllDiffs}
        onOpenAgentCli={onOpenAgentCli}
        onRemoveWorktree={onRemoveWorktree}
        onClose={vi.fn()}
      />,
    )

    // Title stays single-line at xl+ without xl:not-sr-only overriding truncate.
    const heading = screen.getByRole('heading', { level: 2 })
    expect(heading.className).toContain('truncate')
    expect(heading.className).not.toContain('xl:not-sr-only')

    // Contextual diff controls appear when rightMainMode === 'changes'.
    const diffGroup = screen.getByRole('group', { name: 'Diff view controls' })
    expect(within(diffGroup).getByRole('button', { name: 'Split diff view' })).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(within(diffGroup).getByRole('button', { name: 'Unified diff view' }))
    expect(onDiffViewModeChange).toHaveBeenCalledWith('unified')
    const wrapBtn = within(diffGroup).getByRole('button', { name: 'Wrap diff lines' })
    expect(wrapBtn).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(wrapBtn)
    expect(onToggleWrapDiffLines).toHaveBeenCalledTimes(1)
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
        onToggleLeftSidebar={vi.fn()}
        onToggleChat={vi.fn()}
        onToggleMainPane={vi.fn()}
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

  it('shows Open in Jira and Agents controls in WorkspaceNavbar when provided, and hides Open in Jira for unsafe or missing URLs', () => {
    const onOpenAgents = vi.fn()
    const { rerender } = render(
      <WorkspaceNavbar
        projectId="p1"
        ticketId="t1"
        titleId="ws-title"
        backButtonRef={{ current: null }}
        theme="light"
        leftSidebarOpen={false}
        rightSidebarOpen={false}
        isChatVisible
        rightMainMode="plan"
        diffViewMode="split"
        allDiffsCollapsed={false}
        jiraUrl="https://acme.atlassian.net/browse/PROJ-1"
        onOpenAgents={onOpenAgents}
        onToggleLeftSidebar={vi.fn()}
        onToggleChat={vi.fn()}
        onToggleMainPane={vi.fn()}
        onToggleRightSidebar={vi.fn()}
        onDiffViewModeChange={vi.fn()}
        onToggleCollapseAllDiffs={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    const jiraLink = screen.getByRole('link', { name: 'Open in Jira' })
    expect(jiraLink).toHaveAttribute('href', 'https://acme.atlassian.net/browse/PROJ-1')
    expect(jiraLink).toHaveAttribute('target', '_blank')
    expect(jiraLink).toHaveAttribute('rel', 'noreferrer noopener')

    fireEvent.click(screen.getByRole('button', { name: 'Agents' }))
    expect(onOpenAgents).toHaveBeenCalledTimes(1)

    rerender(
      <WorkspaceNavbar
        projectId="p1"
        ticketId="t1"
        titleId="ws-title"
        backButtonRef={{ current: null }}
        theme="light"
        leftSidebarOpen={false}
        rightSidebarOpen={false}
        isChatVisible
        rightMainMode="plan"
        diffViewMode="split"
        allDiffsCollapsed={false}
        jiraUrl="javascript:alert(1)"
        onToggleLeftSidebar={vi.fn()}
        onToggleChat={vi.fn()}
        onToggleMainPane={vi.fn()}
        onToggleRightSidebar={vi.fn()}
        onDiffViewModeChange={vi.fn()}
        onToggleCollapseAllDiffs={vi.fn()}
        onClose={vi.fn()}
      />,
    )
    expect(screen.queryByRole('link', { name: 'Open in Jira' })).not.toBeInTheDocument()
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

  it('renders WorkspaceRightSidebar with Files, Git, and a resize handle', () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json({}))))

    render(
      <WorkspaceRightSidebar
        projectId="p1"
        projectName="kanban-shift"
        ticketId="t1"
        realtime={null}
        diffStats={{ filesChanged: 0, linesAdded: 0, linesRemoved: 0 }}
        selectedFilePath={null}
        expandedSections={{ files: true, git: true }}
        width={300}
        onWidthChange={vi.fn()}
        onToggleSection={vi.fn()}
        onSelectFile={vi.fn()}
        onOpenFile={vi.fn()}
        onOpenPullRequest={vi.fn()}
      />,
    )

    expect(screen.getByRole('button', { name: /^Files/ })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByRole('button', { name: /^Git/ })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByRole('separator', { name: 'Resize files and Git' })).toHaveAttribute('aria-valuenow', '300')

    // Two distinct white Git cards render inside the Git accordion.
    expect(screen.getByTestId('right-sidebar-git-repo-card')).toHaveTextContent('kanban-shift')
    expect(screen.getByTestId('right-sidebar-working-branch-card')).toHaveTextContent('Working Branch')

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

  it('resets RightSidebarGitCard and FileTree state on ticket switch, renders read-only base branch, and shows secret warnings above push confirmation', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/workflows')) {
          return Promise.resolve(
            json([
              {
                ticketId: 't-a',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'SHOP-1052-alpha',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1000,
              },
              {
                ticketId: 't-b',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'SHOP-1053-beta',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1001,
              },
            ]),
          )
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ current: 'main', defaultBase: 'main', local: [{ name: 'main', isCurrent: true }], remote: [] }))
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            json({
              branch: url.includes('t-a') ? 'SHOP-1052-alpha' : 'SHOP-1053-beta',
              detached: false,
              headSha: 'abc1234',
              upstream: null,
              ahead: 1,
              behind: 0,
              hasCommits: true,
              hasRemote: true,
              files: [{ path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: '.', kind: 'staged' }],
              lastFetchedAt: null,
              hasTrackedChanges: true,
              isClean: false,
            }),
          )
        }

        if (url.includes('/git/publish/preview')) {
          return Promise.resolve(
            json({
              branch: 'SHOP-1052-alpha',
              remote: 'origin',
              hasUpstream: false,
              remoteBranchExists: false,
              commitsToPush: 1,
              command: 'git push -u origin SHOP-1052-alpha',
              secretWarnings: ['src/config.ts:12 Possible API key'],
              secretScanFailed: false,
              previewToken: 'tok-a',
            }),
          )
        }

        return Promise.resolve(json({}))
      }),
    )

    refreshWorkflowCards('p-reset')

    const { rerender, container } = render(
      <WorkspaceRightSidebar
        projectId="p-reset"
        projectName="kanban-shift"
        ticketId="t-a"
        realtime={null}
        diffStats={{ filesChanged: 1, linesAdded: 2, linesRemoved: 0 }}
        selectedFilePath={null}
        expandedSections={{ files: true, git: true }}
        width={300}
        onWidthChange={vi.fn()}
        onToggleSection={vi.fn()}
        onSelectFile={vi.fn()}
        onOpenFile={vi.fn()}
        onOpenPullRequest={vi.fn()}
      />,
    )

    // No dead <select> base-branch control; base branch renders read-only metadata.
    expect(container.querySelector('select')).toBeNull()
    expect(screen.getByTestId('right-sidebar-base-branch')).toHaveTextContent('main')

    // No sub-12px font size violations.
    expect(container.innerHTML).not.toContain('text-[11.5px]')

    // Enter commit message and FileTree filter on ticket A.
    const filterInput = screen.getByLabelText('Filter files') as HTMLInputElement
    fireEvent.change(filterInput, { target: { value: 'oidc' } })
    expect(filterInput.value).toBe('oidc')

    const commitInput = (await screen.findByLabelText('Commit message')) as HTMLTextAreaElement
    await waitFor(() => expect(commitInput).toBeEnabled())
    fireEvent.change(commitInput, { target: { value: 'LEAK_FROM_A' } })
    expect(commitInput.value).toBe('LEAK_FROM_A')

    // Secret scan warnings are displayed above the push confirmation checkbox.
    fireEvent.click(screen.getByRole('button', { name: /Push/ }))
    const warningBox = await screen.findByTestId('right-sidebar-secret-warnings')
    expect(warningBox).toHaveTextContent('Possible secrets in outgoing commits')
    expect(warningBox).toHaveTextContent('src/config.ts:12 Possible API key')

    // Switching to ticket B cleanly resets FileTree filter, commitMessage, and push preview!
    rerender(
      <WorkspaceRightSidebar
        projectId="p-reset"
        projectName="kanban-shift"
        ticketId="t-b"
        realtime={null}
        diffStats={{ filesChanged: 1, linesAdded: 2, linesRemoved: 0 }}
        selectedFilePath={null}
        expandedSections={{ files: true, git: true }}
        width={300}
        onWidthChange={vi.fn()}
        onToggleSection={vi.fn()}
        onSelectFile={vi.fn()}
        onOpenFile={vi.fn()}
        onOpenPullRequest={vi.fn()}
      />,
    )

    expect((screen.getByLabelText('Filter files') as HTMLInputElement).value).toBe('')
    expect((screen.getByLabelText('Commit message') as HTMLTextAreaElement).value).toBe('')
    expect(screen.queryByTestId('right-sidebar-secret-warnings')).not.toBeInTheDocument()
  })

  it('uses bg-surface on WorkspaceTerminalPanel to match xterm canvas without white bezel', () => {
    render(
      <WorkspaceTerminalPanel
        projectId="p1"
        ticketId="t1"
        realtime={null}
        canLaunchShell
        onLaunchShell={vi.fn()}
        onOpenAgentCli={vi.fn()}
      />,
    )

    const panel = screen.getByTestId('workspace-terminal')
    expect(panel.className).toContain('bg-surface')
    expect(panel.className).not.toContain('bg-card')
  })

  it('renders secretScanFailed notice in RightSidebarGitCard when secret scan could not run', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/workflows')) {
          return Promise.resolve(
            json([
              {
                ticketId: 't-scan-fail',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'SHOP-1054-scan',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1000,
              },
            ]),
          )
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            json({
              branch: 'SHOP-1054-scan',
              detached: false,
              headSha: 'abc1234',
              upstream: null,
              ahead: 1,
              behind: 0,
              hasCommits: true,
              hasRemote: true,
              files: [],
              lastFetchedAt: null,
              hasTrackedChanges: false,
              isClean: true,
            }),
          )
        }

        if (url.includes('/git/publish/preview')) {
          return Promise.resolve(
            json({
              branch: 'SHOP-1054-scan',
              remote: 'origin',
              hasUpstream: false,
              remoteBranchExists: false,
              commitsToPush: 1,
              command: 'git push -u origin SHOP-1054-scan',
              secretWarnings: [],
              secretScanFailed: true,
              previewToken: 'tok-fail',
            }),
          )
        }

        return Promise.resolve(json({ current: 'main', defaultBase: 'main', local: [], remote: [] }))
      }),
    )

    refreshWorkflowCards('p-scan')

    render(
      <RightSidebarGitCard
        projectId="p-scan"
        projectName="kanban-shift"
        ticketId="t-scan-fail"
        realtime={null}
      />,
    )

    const pushBtn = await screen.findByRole('button', { name: /Push/ })
    await waitFor(() => expect(pushBtn).toBeEnabled())
    fireEvent.click(pushBtn)

    const warningBox = await screen.findByTestId('right-sidebar-secret-warnings')
    expect(warningBox).toHaveTextContent('Could not verify outgoing commits for secrets')
  })

  it('ignores transient tiny terminal measurements (93x154) until layout settles and clears WebGL texture atlas on document.fonts.ready', async () => {
    vi.useFakeTimers()

    let resolveFontsReady!: () => void
    const fontsReady = new Promise<void>((resolve) => {
      resolveFontsReady = resolve
    })
    const originalFonts = Object.getOwnPropertyDescriptor(document, 'fonts')

    Object.defineProperty(document, 'fonts', {
      configurable: true,
      value: {
        ready: fontsReady,
        load: vi.fn(() => Promise.resolve([])),
        addEventListener: vi.fn(),
        removeEventListener: vi.fn(),
      },
    })

    const container = document.createElement('div')
    let width = 93
    let height = 154
    Object.defineProperty(container, 'clientWidth', { configurable: true, get: () => width })
    Object.defineProperty(container, 'clientHeight', { configurable: true, get: () => height })
    document.body.appendChild(container)

    const session = new TerminalSession({ terminalId: 'term-tiny-guard', realtime: null })

    try {
      session.attach(container)

      // Frame 1 with 93x154 is ignored (never locks PTY to tiny cols/rows).
      await vi.advanceTimersByTimeAsync(20)
      expect(workspaceFitCalls).toBe(0)

      // Once container expands to normal workspace size, rescheduled rAF fits cleanly.
      width = 640
      height = 480
      await vi.advanceTimersByTimeAsync(20)
      expect(workspaceFitCalls).toBe(1)

      // When web fonts finish loading, xterm clears its texture atlas and re-fits.
      resolveFontsReady()
      await Promise.resolve()
      await Promise.resolve()
      expect(workspaceClearAtlasCalls).toBeGreaterThanOrEqual(1)

      await vi.advanceTimersByTimeAsync(20)
      expect(workspaceFitCalls).toBeGreaterThanOrEqual(2)
    } finally {
      session.dispose()
      container.remove()

      if (originalFonts) {
        Object.defineProperty(document, 'fonts', originalFonts)
      } else {
        delete (document as unknown as Record<string, unknown>).fonts
      }
    }
  })

  it('supports Sync (merge/rebase), Recent Commits + Revert 1-step confirm, and Working Branch Clean up confirm in RightSidebarGitCard', async () => {
    const syncBodies: unknown[] = []
    const revertBodies: unknown[] = []
    const cleanupBodies: unknown[] = []
    let failNextSync = false
    let commits = [
      {
        sha: 'a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2',
        shortSha: 'a1b2c3d',
        subject: 'feat: wire sync and revert UI',
        author: 'Dev',
        committedAt: 1_765_700_000_000,
        isMerge: false,
      },
      {
        sha: 'f0e1d2c3b4a5f0e1d2c3b4a5f0e1d2c3b4a5f0e1',
        shortSha: 'f0e1d2c',
        subject: 'Merge branch main into feature',
        author: 'Dev',
        committedAt: 1_765_699_000_000,
        isMerge: true,
      },
    ]

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url.includes('/workflows')) {
          return Promise.resolve(
            json([
              {
                ticketId: 't-git-life',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'SHOP-1056-git',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1000,
              },
            ]),
          )
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(
            json({
              current: 'main',
              defaultBase: 'main',
              local: [{ name: 'main', isCurrent: true }],
              remote: [],
            }),
          )
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            json({
              branch: 'SHOP-1056-git',
              detached: false,
              headSha: 'a1b2c3d4',
              upstream: null,
              ahead: 1,
              behind: 1,
              hasCommits: true,
              hasRemote: true,
              files: [],
              lastFetchedAt: null,
              hasTrackedChanges: false,
              isClean: true,
            }),
          )
        }

        if (method === 'POST' && url === '/api/tickets/t-git-life/workflow/git/sync') {
          const body = JSON.parse(String(init?.body ?? '{}')) as { baseBranch?: string; strategy?: string }
          syncBodies.push(body)

          if (failNextSync) {
            return Promise.resolve(json({ error: 'Sync conflicted and was aborted cleanly.', code: 'sync_conflict' }, 409))
          }

          return Promise.resolve(
            json({
              branch: 'SHOP-1056-git',
              baseBranch: body.baseBranch ?? 'main',
              strategy: body.strategy ?? 'merge',
              headSha: 'beef1234',
              alreadyUpToDate: false,
              output: 'Fast-forward',
            }),
          )
        }

        if (method === 'GET' && url === '/api/tickets/t-git-life/workflow/git/commits?limit=8') {
          return Promise.resolve(json(commits))
        }

        if (method === 'POST' && url === '/api/tickets/t-git-life/workflow/git/revert') {
          const body = JSON.parse(String(init?.body ?? '{}')) as { sha: string }
          revertBodies.push(body)
          commits = [
            {
              sha: '9988776655443322110099887766554433221100',
              shortSha: '9988776',
              subject: 'Revert "feat: wire sync and revert UI"',
              author: 'Dev',
              committedAt: 1_765_700_500_000,
              isMerge: false,
            },
            ...commits,
          ]
          return Promise.resolve(
            json({
              revertedSha: body.sha,
              newHeadSha: '9988776655443322110099887766554433221100',
              summary: 'Revert "feat: wire sync and revert UI"',
              output: '',
            }),
          )
        }

        if (method === 'POST' && url === '/api/tickets/t-git-life/workflow/git/cleanup') {
          cleanupBodies.push(JSON.parse(String(init?.body ?? '{}')))
          return Promise.resolve(
            json({
              removedWorktreePath: 'C:/wt/SHOP-1056',
              deletedBranch: 'SHOP-1056-git',
              worktreeRemoved: true,
              branchDeleted: true,
            }),
          )
        }

        return Promise.resolve(json({}))
      }),
    )

    refreshWorkflowCards('p-git-life')

    render(
      <RightSidebarGitCard
        projectId="p-git-life"
        projectName="kanban-shift"
        ticketId="t-git-life"
        realtime={null}
      />,
    )

    // 1. Sync (Rebase) flow
    const syncBtn = await screen.findByRole('button', { name: 'Sync' })
    await waitFor(() => expect(syncBtn).toBeEnabled())
    fireEvent.click(syncBtn)

    const syncPanel = screen.getByTestId('right-sidebar-sync-panel')
    expect(syncPanel).toHaveTextContent('Sync from main')
    const rebaseRadio = within(syncPanel).getByRole('radio', { name: 'Rebase' })
    fireEvent.click(rebaseRadio)
    expect(rebaseRadio).toHaveAttribute('aria-checked', 'true')

    fireEvent.click(within(syncPanel).getByRole('button', { name: 'Confirm sync' }))
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Synced with main (rebase)'))
    expect(syncBodies).toEqual([{ baseBranch: 'main', strategy: 'rebase', fetch: true }])

    // Sync conflict error displays clearly
    failNextSync = true
    fireEvent.click(screen.getByRole('button', { name: 'Sync' }))
    fireEvent.click(screen.getByRole('button', { name: 'Confirm sync' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Sync conflicted and was aborted cleanly.')
    fireEvent.click(within(screen.getByTestId('right-sidebar-sync-panel')).getByRole('button', { name: 'Cancel' }))

    // 2. Recent Commits + Revert 1-step confirmation flow
    fireEvent.click(screen.getByRole('button', { name: 'Revert' }))
    const commitsPanel = await screen.findByTestId('right-sidebar-commits-panel')
    expect(await within(commitsPanel).findByText('a1b2c3d')).toBeInTheDocument()
    expect(within(commitsPanel).getByText('feat: wire sync and revert UI')).toBeInTheDocument()

    // Merge commit cannot be reverted automatically
    const mergeRevertBtn = within(commitsPanel).getByRole('button', { name: 'Revert f0e1d2c' })
    expect(mergeRevertBtn).toBeDisabled()
    expect(mergeRevertBtn).toHaveAttribute('title', expect.stringMatching(/Merge commits/i))

    // Normal commit requires 1-step inline confirm before calling /revert
    fireEvent.click(within(commitsPanel).getByRole('button', { name: 'Revert a1b2c3d' }))
    expect(within(commitsPanel).getByText('Revert a1b2c3d?')).toBeInTheDocument()
    expect(revertBodies).toHaveLength(0)

    fireEvent.click(within(commitsPanel).getByRole('button', { name: 'Confirm' }))
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Reverted a1b2c3d (9988776)'))
    expect(revertBodies).toEqual([{ sha: 'a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4e5f6a1b2' }])
    expect(await within(commitsPanel).findByText('9988776')).toBeInTheDocument()

    // 3. Working Branch Clean up 1-step confirmation flow
    const branchCard = screen.getByTestId('right-sidebar-working-branch-card')
    fireEvent.click(within(branchCard).getByRole('button', { name: 'Clean up' }))
    const cleanupBox = within(branchCard).getByTestId('right-sidebar-cleanup-confirm')
    expect(cleanupBox).toHaveTextContent('Remove worktree & delete merged branch?')
    expect(cleanupBodies).toHaveLength(0)

    fireEvent.click(within(cleanupBox).getByRole('button', { name: 'Confirm' }))
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Cleaned up (worktree removed, deleted SHOP-1056-git)'))
    expect(cleanupBodies).toEqual([{ deleteBranch: true }])
  })

  it.each([
    { name: 'the base branch itself', branch: 'main', workspaceMode: 'localBranch', merge: false, cleanUp: false },
    { name: 'another local branch', branch: 'feature/login', workspaceMode: 'localBranch', merge: true, cleanUp: false },
    { name: 'a worktree', branch: 'PROJ-7-Login', workspaceMode: 'worktree', merge: true, cleanUp: true },
  ])('offers only the Git actions that can work on $name', async ({ branch, workspaceMode, merge, cleanUp }) => {
    const projectId = `p-actions-${branch}`

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/workflows')) {
          return Promise.resolve(
            json([
              {
                ticketId: 't-actions',
                column: 'done',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch,
                workspaceMode,
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1000,
              },
            ]),
          )
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ current: 'main', defaultBase: 'main', local: [{ name: 'main', isCurrent: true }], remote: [] }))
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            json({
              branch,
              detached: false,
              headSha: 'a1b2c3d4',
              upstream: null,
              ahead: 0,
              behind: 0,
              hasCommits: true,
              hasRemote: true,
              files: [],
              lastFetchedAt: null,
              hasTrackedChanges: false,
              isClean: true,
            }),
          )
        }

        return Promise.resolve(json({}))
      }),
    )

    refreshWorkflowCards(projectId)
    render(<RightSidebarGitCard projectId={projectId} projectName="shop" ticketId="t-actions" realtime={null} />)

    expect(await screen.findByRole('button', { name: 'Revert' })).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Merge' }) !== null).toBe(merge))
    expect(screen.queryByRole('button', { name: 'Sync' }) !== null).toBe(merge)
    expect(screen.queryByRole('button', { name: 'Clean up' }) !== null).toBe(cleanUp)
  })
})
