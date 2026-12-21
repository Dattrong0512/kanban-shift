import { useState } from 'react'
import { fireEvent, render, screen, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { refreshWorkflowCards } from '../features/board/useWorkflowCards'
import { resetDiffStore, resetDiffViewPrefs, setTicketChangesSnapshot } from '../features/git/diffStore'
import { getWorkspaceLayoutState, resetWorkspaceLayoutForTests } from '../features/workspace'
import { TicketWorkspaceOverlay } from './TicketWorkspaceOverlay'

describe('TicketWorkspaceOverlay', () => {
  beforeEach(() => {
    localStorage.clear()
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1440 })
    resetDiffStore()
    resetDiffViewPrefs()
    resetWorkspaceLayoutForTests()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders nothing when closed', () => {
    render(
      <TicketWorkspaceOverlay
        open={false}
        projectId="p1"
        ticketId={null}
        onClose={vi.fn()}
        chatPane={<div>Chat pane body</div>}
        infoPanel={<div>Info panel body</div>}
        changesPanel={<div>Changes body</div>}
      />,
    )

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(screen.queryByText('Chat pane body')).not.toBeInTheDocument()
    expect(screen.queryByText('Info panel body')).not.toBeInTheDocument()
    expect(screen.queryByText('Changes body')).not.toBeInTheDocument()
  })

  it('opens full-viewport 4-zone workspace defaulting right pane to Changes (even with 0 changes), zero Activity/Logs leakage, theme toggle, Ticket accordion, terminal promotion, Escape close, and focus restoration', () => {
    const onOpenCustomTerminalDialog = vi.fn()
    const onOpenAgentCli = vi.fn()
    const onThemeChange = vi.fn()

    function Harness({ nestedOverlayOpen = false }: { nestedOverlayOpen?: boolean }) {
      const [open, setOpen] = useState(false)

      return (
        <div>
          <button type="button" data-card="t1" onClick={() => setOpen(true)}>
            Open card
          </button>
          <TicketWorkspaceOverlay
            open={open}
            projectId="p1"
            projectName="kanban-shift"
            ticketId={open ? 't1' : null}
            theme="light"
            onThemeChange={onThemeChange}
            nestedOverlayOpen={nestedOverlayOpen}
            onOpenAgentCli={onOpenAgentCli}
            onOpenCustomTerminalDialog={onOpenCustomTerminalDialog}
            onClose={() => setOpen(false)}
            chatPane={<div data-testid="chat-pane">Chat pane</div>}
            infoPanel={<div data-testid="info-pane">Ticket accordion body</div>}
          />
        </div>
      )
    }

    const { rerender } = render(<Harness />)
    const card = screen.getByRole('button', { name: 'Open card' })
    card.focus()
    fireEvent.click(card)

    const dialog = screen.getByRole('dialog')
    expect(dialog).toHaveAttribute('aria-modal', 'true')
    // Full-viewport fixed inset-0 with no wasted rounded-dialog modal frame!
    expect(dialog.className).toContain('fixed inset-0')
    expect(dialog.className).not.toContain('rounded-dialog')

    const backBtn = within(dialog).getByRole('button', { name: 'Back to board' })
    expect(backBtn).toHaveFocus()
    expect(within(dialog).getByTestId('chat-pane')).toBeInTheDocument()

    // PRIMARY DEFAULT right pane is ALWAYS 'changes' — even with 0 changes!
    const changesRegion = within(dialog).getByRole('region', { name: 'Workspace changes' })
    expect(within(changesRegion).getByText('No changes yet')).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Toggle changes pane' })).toHaveAttribute('aria-pressed', 'true')

    // ZERO Activity tab, ZERO Logs tab, ZERO project-global AgentDock leakage!
    expect(within(dialog).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('tab', { name: 'Logs' })).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('region', { name: 'Agent terminals' })).not.toBeInTheDocument()

    // Light/Dark theme toggle works directly inside workspace navbar!
    fireEvent.click(within(dialog).getByRole('button', { name: 'Switch to dark theme' }))
    expect(onThemeChange).toHaveBeenCalledWith('dark')

    // Right sidebar: Changes & Git expanded, Terminal & Ticket collapsed by default.
    expect(within(dialog).queryByTestId('info-pane')).not.toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: /^Ticket/ }))
    expect(within(dialog).getByTestId('info-pane')).toBeInTheDocument()

    // Clicking ⤢ promotes Terminal into Center-Right, and ⤡ collapses it back to Changes!
    fireEvent.click(within(dialog).getByRole('button', { name: 'Expand terminal to main pane' }))
    expect(within(dialog).getByTestId('promoted-workspace-terminal')).toBeInTheDocument()
    expect(within(dialog).queryByRole('region', { name: 'Workspace changes' })).not.toBeInTheDocument()

    const promotedPanel = within(dialog).getByTestId('promoted-workspace-terminal')
    fireEvent.click(within(promotedPanel).getByRole('button', { name: 'Collapse terminal to sidebar' }))
    expect(within(dialog).getByRole('region', { name: 'Workspace changes' })).toBeInTheDocument()

    // Demoted Custom launch… lives inside the ⋯ overflow menu.
    fireEvent.click(within(dialog).getByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Custom launch…' }))
    expect(onOpenCustomTerminalDialog).toHaveBeenCalledWith('t1')

    // Escape is ignored while a nested overlay owns it.
    rerender(<Harness nestedOverlayOpen />)
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.getByRole('dialog')).toBeInTheDocument()

    // Escape closes once no nested overlay is open and restores focus to the card trigger.
    rerender(<Harness nestedOverlayOpen={false} />)
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    expect(card).toHaveFocus()
  })

  it('wires renderChatPane callbacks to focus Changes and Open in CLI', () => {
    const onOpenAgentCli = vi.fn()

    render(
      <TicketWorkspaceOverlay
        open
        projectId="p1"
        ticketId="t1"
        onOpenAgentCli={onOpenAgentCli}
        onClose={vi.fn()}
        renderChatPane={({ onFocusChanges, onFocusTerminal }) => (
          <div>
            <button type="button" onClick={onFocusChanges}>
              Jump changes
            </button>
            <button type="button" onClick={onFocusTerminal}>
              Jump CLI
            </button>
          </div>
        )}
        changesPanel={<div data-testid="custom-changes">Custom Changes</div>}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Jump changes' }))
    expect(screen.getByRole('button', { name: 'Toggle changes pane' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByTestId('custom-changes')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Jump CLI' }))
    expect(onOpenAgentCli).toHaveBeenCalledWith('t1')
  })

  it('stops bare j/k keydowns from propagating out to the Board window listener', () => {
    const onWindowKey = vi.fn()
    window.addEventListener('keydown', onWindowKey)

    try {
      render(
        <TicketWorkspaceOverlay
          open
          projectId="p1"
          ticketId="t1"
          onClose={vi.fn()}
          chatPane={<button type="button">Inside</button>}
          changesPanel={<div>Changes</div>}
        />,
      )

      fireEvent.keyDown(screen.getByRole('button', { name: 'Inside' }), { key: 'j' })
      expect(onWindowKey).not.toHaveBeenCalled()
    } finally {
      window.removeEventListener('keydown', onWindowKey)
    }
  })

  it('ignores Escape when an alertdialog is open inside the overlay', () => {
    const onClose = vi.fn()

    render(
      <TicketWorkspaceOverlay
        open
        projectId="p1"
        ticketId="t1"
        onClose={onClose}
        chatPane={
          <div role="alertdialog" aria-label="Confirm action">
            <button type="button">Keep running</button>
          </div>
        }
        changesPanel={<div>Changes</div>}
      />,
    )

    fireEvent.keyDown(screen.getByRole('button', { name: 'Keep running' }), { key: 'Escape' })
    expect(onClose).not.toHaveBeenCalled()
  })

  it('wires lazy MultiFileDiffFeed, RightSidebar FileTree, and WorkspaceNavbar Split/Unified + Collapse/Expand All controls', async () => {
    const sampleChanges = {
      mode: 'current' as const,
      baseRef: 'HEAD',
      mergeBaseSha: null,
      headSha: 'abc1234',
      generation: 1,
      totalFiles: 2,
      totalAdditions: 2,
      totalDeletions: 1,
      contentBudgetBytes: 8 * 1024 * 1024,
      contentUsedBytes: 128,
      files: [
        {
          path: 'src/app.ts',
          oldPath: null,
          status: 'modified' as const,
          kind: 'file' as const,
          untracked: false,
          staged: false,
          unstaged: true,
          binary: false,
          tooLarge: false,
          contentOmitted: false,
          additions: 1,
          deletions: 1,
          oldContent: 'const x = 1\n',
          newContent: 'const x = 2\n',
          patch: null,
        },
        {
          path: 'README.md',
          oldPath: null,
          status: 'modified' as const,
          kind: 'file' as const,
          untracked: false,
          staged: false,
          unstaged: true,
          binary: false,
          tooLarge: false,
          contentOmitted: false,
          additions: 1,
          deletions: 0,
          oldContent: '# Old\n',
          newContent: '# New\n',
          patch: null,
        },
      ],
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                ticketId: 't-diff',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'DSDR-2469-vibe-workspace',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1000,
              },
            ]),
          )
        }

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(sampleChanges))
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            Response.json({
              branch: 'DSDR-2469-vibe-workspace',
              detached: false,
              headSha: 'abc1234',
              upstream: null,
              ahead: 0,
              behind: 0,
              hasCommits: true,
              lastFetchedAt: null,
              hasTrackedChanges: true,
              isClean: false,
              files: [],
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    refreshWorkflowCards('p-diff')
    setTicketChangesSnapshot('t-diff', sampleChanges, { immediate: true })

    render(
      <TicketWorkspaceOverlay
        open
        projectId="p-diff"
        projectName="kanban-shift"
        ticketId="t-diff"
        onClose={vi.fn()}
        chatPane={<div>Chat</div>}
      />,
    )

    const feed = await screen.findByTestId('multi-file-diff-feed', undefined, { timeout: 5000 })
    expect(feed).toBeInTheDocument()

    // RightSidebar Changes accordion renders folder-first FileTree synced with diffStore.
    const tree = screen.getByRole('tree', { name: 'Changed files' })
    expect(within(tree).getByRole('button', { name: /app\.ts/ })).toBeInTheDocument()
    expect(within(tree).getByRole('button', { name: /README\.md/ })).toBeInTheDocument()

    // Navbar Split -> Unified and Wrap Lines toggle switch MultiFileDiffFeed cleanly.
    const splitDiff = feed.querySelector('[data-diff-mode="split"]')
    expect(splitDiff).toBeInTheDocument()
    expect(splitDiff).toHaveAttribute('data-diff-wrap', 'on')
    const wrapBtn = screen.getByRole('button', { name: 'Wrap diff lines' })
    expect(wrapBtn).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(wrapBtn)
    expect(wrapBtn).toHaveAttribute('aria-pressed', 'false')
    expect(feed.querySelector('[data-diff-mode="split"]')).toHaveAttribute('data-diff-wrap', 'off')
    fireEvent.click(wrapBtn)
    expect(feed.querySelector('[data-diff-mode="split"]')).toHaveAttribute('data-diff-wrap', 'on')

    fireEvent.click(screen.getByRole('button', { name: 'Unified diff view' }))
    expect(feed.querySelector('[data-diff-mode="unified"]')).toBeInTheDocument()

    // Navbar Collapse All / Expand All collapses & expands every diff card in MultiFileDiffFeed.
    fireEvent.click(screen.getByRole('button', { name: 'Collapse all diffs' }))
    expect(screen.getByRole('button', { name: 'Expand src/app.ts' })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('button', { name: 'Expand README.md' })).toHaveAttribute('aria-expanded', 'false')

    // Clicking a file in FileTree expands & selects it in MultiFileDiffFeed.
    fireEvent.click(within(tree).getByRole('button', { name: /README\.md/ }))
    expect(screen.getByRole('button', { name: 'Collapse README.md' })).toHaveAttribute('aria-expanded', 'true')
  })

  it('keeps WorkspaceLeftSidebar open on ticket switch at <= 1600px and does not re-expand collapsed Terminal accordion on promote', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                ticketId: 't1',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'DSDR-2469-one',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1000,
              },
              {
                ticketId: 't2',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'DSDR-2470-two',
                codeProvider: 'claudeCode',
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 1001,
              },
            ]),
          )
        }

        if (url.includes('/terminals') && url.endsWith('/terminals')) {
          return Promise.resolve(
            new Response(JSON.stringify({ code: 'shell_failed', message: 'Shell failed on t1' }), {
              status: 500,
              headers: { 'Content-Type': 'application/json' },
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    refreshWorkflowCards('p-nav')

    const { rerender } = render(
      <TicketWorkspaceOverlay
        open
        projectId="p-nav"
        projectName="kanban-shift"
        ticketId="t1"
        onClose={vi.fn()}
        chatPane={<div>Chat</div>}
        changesPanel={<div>Changes</div>}
      />,
    )

    // At 1440px, left sidebar starts auto-collapsed on initial open.
    expect(screen.queryByTestId('workspace-left-sidebar')).not.toBeInTheDocument()

    // User opens left sidebar explicitly -> switching ticketId must NOT slam it shut!
    fireEvent.click(screen.getByRole('button', { name: 'Toggle workspaces sidebar' }))
    expect(screen.getByTestId('workspace-left-sidebar')).toBeInTheDocument()

    rerender(
      <TicketWorkspaceOverlay
        open
        projectId="p-nav"
        projectName="kanban-shift"
        ticketId="t2"
        onClose={vi.fn()}
        chatPane={<div>Chat</div>}
        changesPanel={<div>Changes</div>}
      />,
    )

    expect(screen.getByTestId('workspace-left-sidebar')).toBeInTheDocument()

    // Clicking ⤢ (Expand terminal to main pane) while Terminal accordion is collapsed keeps it collapsed!
    expect(getWorkspaceLayoutState().rightSectionsExpanded.terminal).toBe(false)
    fireEvent.click(screen.getByRole('button', { name: 'Expand terminal to main pane' }))
    expect(screen.getByTestId('promoted-workspace-terminal')).toBeInTheDocument()
    expect(getWorkspaceLayoutState().rightSectionsExpanded.terminal).toBe(false)

    // Crossing from > 1600px down to <= 1600px on window resize DOES auto-collapse left sidebar.
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1700 })
    fireEvent(window, new Event('resize'))
    fireEvent.click(screen.getByRole('button', { name: 'Toggle workspaces sidebar' }))
    expect(screen.getByTestId('workspace-left-sidebar')).toBeInTheDocument()

    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1500 })
    fireEvent(window, new Event('resize'))
    expect(screen.queryByTestId('workspace-left-sidebar')).not.toBeInTheDocument()
  })
})
