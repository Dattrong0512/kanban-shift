import { useState } from 'react'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { refreshWorkflowCards } from '../features/board/useWorkflowCards'
import type { EventEnvelope, Realtime } from '../lib/realtime'
import { resetDiffStore, resetDiffViewPrefs, setTicketChangesSnapshot } from '../features/git/diffStore'
import { resetWorkspaceLayoutForTests } from '../features/workspace'
import { TicketWorkspaceOverlay } from './TicketWorkspaceOverlay'

/** A ticket workspace without changed files, as `GET …/git/changes` returns it. */
const NO_CHANGES = {
  mode: 'current',
  baseRef: 'HEAD',
  mergeBaseSha: null,
  headSha: 'abc1234',
  generation: 1,
  totalFiles: 0,
  totalAdditions: 0,
  totalDeletions: 0,
  contentBudgetBytes: 8 * 1024 * 1024,
  contentUsedBytes: 0,
  files: [],
}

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

  it('opens the full-viewport workspace with Plan, Changes, Test, Ticket and Terminal tabs, theme toggle, Escape close, and focus restoration', () => {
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

    // A ticket without a plan opens on its Ticket tab.
    const tabs = within(within(dialog).getByRole('tablist', { name: 'Ticket workspace' })).getAllByRole('tab')
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Plan', 'Changes', 'Verification', 'Ticket', 'Terminal'])
    expect(within(dialog).getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true')
    expect(within(dialog).getByTestId('info-pane')).toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('tab', { name: 'Changes' }))
    const changesRegion = within(dialog).getByRole('region', { name: 'Workspace changes' })
    expect(within(changesRegion).getByText('No changes yet')).toBeInTheDocument()

    // ZERO Activity tab, ZERO Logs tab, ZERO project-global AgentDock leakage!
    expect(within(dialog).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('tab', { name: 'Logs' })).not.toBeInTheDocument()
    expect(within(dialog).queryByRole('region', { name: 'Agent terminals' })).not.toBeInTheDocument()

    // Light/Dark theme toggle works directly inside workspace navbar!
    fireEvent.click(within(dialog).getByRole('button', { name: 'Switch to dark theme' }))
    expect(onThemeChange).toHaveBeenCalledWith('dark')

    // The right column holds only Files and Git.
    const sidebar = within(dialog).getByRole('complementary', { name: 'Workspace sidebar' })
    expect(within(sidebar).getByRole('button', { name: /^Files/ })).toHaveAttribute('aria-expanded', 'true')
    expect(within(sidebar).getByRole('button', { name: /^Git/ })).toHaveAttribute('aria-expanded', 'true')
    expect(within(sidebar).queryByRole('button', { name: /^(Terminal|Ticket)/ })).not.toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('tab', { name: 'Terminal' }))
    expect(within(dialog).getByTestId('workspace-terminal')).toBeInTheDocument()
    expect(within(dialog).queryByRole('region', { name: 'Workspace changes' })).not.toBeInTheDocument()

    // The main pane can be hidden and comes back on the tab for the step.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Toggle main pane' }))
    expect(within(dialog).queryByRole('tablist', { name: 'Ticket workspace' })).not.toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Toggle main pane' }))
    expect(within(dialog).getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true')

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
    expect(screen.getByRole('tab', { name: 'Changes' })).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByTestId('custom-changes')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Jump CLI' }))
    expect(onOpenAgentCli).toHaveBeenCalledWith('t1')
  })

  describe('when Explain is ready', () => {
    const explained = {
      ticketId: 't1',
      projectId: 'p1',
      column: 'explain',
      substate: 'idle',
      reviews: [],
      steps: [],
      tests: [],
      plan: null,
      allowedActions: ['startPlan', 'runStep'],
      explain: { id: 'e-tabs', stepRunId: 's0', ticketVersion: 1, revision: 1, summary: 'Login', questions: ['Per IP or per user?'], notes: [], createdAt: 1 },
    }
    let workflow: object

    const openWorkspace = async () => {
      vi.stubGlobal(
        'fetch',
        vi.fn((input: string) => {
          if (input === '/api/tickets/t1/workflow') {
            return Promise.resolve(Response.json(workflow))
          }

          return Promise.resolve(input === '/api/projects/p1/workflows' ? Response.json([{ ...explained, branch: null }]) : new Response(null, { status: 404 }))
        }),
      )
      refreshWorkflowCards('p1')
      const listeners = new Set<(events: EventEnvelope[]) => void>()
      const realtime = {
        subscribeProject: () => () => undefined,
        subscribeTicket: () => () => undefined,
        subscribe(listener: (events: EventEnvelope[]) => void) {
          listeners.add(listener)
          return () => {
            listeners.delete(listener)
          }
        },
      } as unknown as Realtime
      render(<TicketWorkspaceOverlay open projectId="p1" ticketId="t1" realtime={realtime} onClose={vi.fn()} chatPane={<p>Chat</p>} infoPanel={<p>Ticket body</p>} />)
      await waitFor(() => expect(screen.getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true'))
      const finishExplain = () => {
        workflow = explained
        act(() => {
          for (const listener of listeners) {
            listener([{ id: 'ev', type: 'WorkflowChanged', at: 1, projectId: 'p1', ticketId: 't1', payload: {} }])
          }
        })
      }
      return finishExplain
    }

    beforeEach(() => {
      workflow = { ...explained, substate: 'running', explain: null, allowedActions: ['cancel'] }
    })

    it('opens the Plan tab once and keeps draft answers over tab changes and a closed pane', async () => {
      const finishExplain = await openWorkspace()
      finishExplain()
      await waitFor(() => expect(screen.getByRole('tab', { name: 'Plan' })).toHaveAttribute('aria-selected', 'true'))
      fireEvent.change(screen.getByLabelText('Per IP or per user?'), { target: { value: 'Per user' } })

      fireEvent.click(screen.getByRole('tab', { name: 'Ticket' }))
      finishExplain()
      expect(screen.getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true')

      fireEvent.click(screen.getByRole('button', { name: 'Toggle main pane' }))
      expect(screen.queryByLabelText('Per IP or per user?')).not.toBeInTheDocument()
      fireEvent.click(screen.getByRole('button', { name: 'Toggle main pane' }))
      fireEvent.click(screen.getByRole('tab', { name: 'Plan' }))
      expect(await screen.findByLabelText('Per IP or per user?')).toHaveValue('Per user')
    })

    it('leaves a tab the user picked alone', async () => {
      const finishExplain = await openWorkspace()
      fireEvent.click(screen.getByRole('tab', { name: 'Changes' }))
      finishExplain()
      await screen.findByLabelText('Per IP or per user?')
      expect(screen.getByRole('tab', { name: 'Changes' })).toHaveAttribute('aria-selected', 'true')
    })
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
                branch: 'SHOP-1052-vibe-workspace',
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
              branch: 'SHOP-1052-vibe-workspace',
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

    // The Files section renders folder-first FileTree synced with diffStore.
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

  it('keeps WorkspaceLeftSidebar open on ticket switch at <= 1600px', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/git/changes')) {
          return Promise.resolve(Response.json(NO_CHANGES))
        }

        if (url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                ticketId: 't1',
                column: 'implement',
                substate: 'idle',
                reason: null,
                revision: 1,
                branch: 'SHOP-1052-one',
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
                branch: 'SHOP-1053-two',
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

    // Crossing from > 1600px down to <= 1600px on window resize DOES auto-collapse left sidebar.
    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1700 })
    fireEvent(window, new Event('resize'))
    expect(screen.getByTestId('workspace-left-sidebar')).toBeInTheDocument()

    Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1500 })
    fireEvent(window, new Event('resize'))
    expect(screen.queryByTestId('workspace-left-sidebar')).not.toBeInTheDocument()
  })
})
