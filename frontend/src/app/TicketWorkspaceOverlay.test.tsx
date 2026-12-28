import { useState } from 'react'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { refreshWorkflowCards } from '../features/board/useWorkflowCards'
import type { EventEnvelope, Realtime } from '../lib/realtime'
import { resetDiffStore, resetDiffViewPrefs, setTicketChangesSnapshot } from '../features/git/diffStore'
import { resetLeadChatStoreForTests } from '../features/chat/lead'
import { getWorkspaceLayoutState, resetWorkspaceLayoutForTests, setLeftSidebarOpen } from '../features/workspace'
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
    resetLeadChatStoreForTests()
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

  it('opens the workspace beside the sidebar with workflow, Terminal and Logs tabs, Escape close, and focus restoration', () => {
    const onOpenCustomTerminalDialog = vi.fn()
    const onOpenAgentCli = vi.fn()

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
    // It fills the page area. The rail, the sidebar and the status bar stay usable.
    expect(dialog).not.toHaveAttribute('aria-modal')
    expect(dialog.className).toContain('absolute inset-0')
    expect(dialog.className).not.toContain('rounded-dialog')

    const backBtn = within(dialog).getByRole('button', { name: 'Back to board' })
    expect(backBtn).toHaveFocus()
    expect(within(dialog).getByTestId('chat-pane')).toBeInTheDocument()

    // A ticket without a plan opens on its Ticket tab.
    const tabs = within(within(dialog).getByRole('tablist', { name: 'Ticket workspace' })).getAllByRole('tab')
    expect(tabs.map((tab) => tab.textContent)).toEqual(['Plan', 'Changes', 'Verification', 'Ticket', 'Terminal', 'Logs'])
    expect(within(dialog).getByRole('tab', { name: 'Ticket' })).toHaveAttribute('aria-selected', 'true')
    expect(within(dialog).getByTestId('info-pane')).toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('tab', { name: 'Changes' }))
    const changesRegion = within(dialog).getByRole('region', { name: 'Workspace changes' })
    expect(within(changesRegion).getByText('No changes yet')).toBeInTheDocument()

    // Logs belongs to the ticket workspace. The project-wide dock stays closed.
    expect(within(dialog).queryByRole('tab', { name: 'Activity' })).not.toBeInTheDocument()
    expect(within(dialog).getByRole('tab', { name: 'Logs' })).toHaveAttribute('aria-selected', 'false')
    expect(within(dialog).queryByRole('region', { name: 'Agent terminals' })).not.toBeInTheDocument()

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

  it('keeps the sidebar over a ticket switch and closes it when the window gets narrow', () => {
    vi.stubGlobal('fetch', vi.fn((input: string) => Promise.resolve(Response.json(String(input).includes('/git/changes') ? NO_CHANGES : []))))
    const overlay = (ticketId: string) => (
      <TicketWorkspaceOverlay open projectId="p-nav" ticketId={ticketId} onClose={vi.fn()} chatPane={<div>Chat</div>} changesPanel={<div>Changes</div>} />
    )
    const resizeTo = (width: number) => {
      Object.defineProperty(window, 'innerWidth', { configurable: true, value: width })
      fireEvent(window, new Event('resize'))
    }

    const { rerender } = render(overlay('t1'))
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(true)
    rerender(overlay('t2'))
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(true)

    resizeTo(1300)
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(true)
    resizeTo(1200)
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(false)

    // Opened by hand in a narrow window, it stays for the next ticket too.
    act(() => setLeftSidebarOpen(true))
    rerender(overlay('t1'))
    expect(getWorkspaceLayoutState().leftSidebarOpen).toBe(true)
  })

  it('wires the right-side LeadSideChat to the ToolRail Chat action with scoped ticket, close focus restoration, separate transcript, and proposal decisions', async () => {
    const t43Proposal = {
      id: 'prop-43',
      messageId: 'm-43',
      ticketId: 't-43',
      kind: 'code',
      summary: 'Add retry test.',
      impact: 'One extra test.',
      unchanged: 'API stays unchanged.',
      handling: 'Lead applies at safe point.',
      basis: { projectId: 'p-lead', ticketId: 't-43', revision: 2, planVersion: 1 },
      contentHash: 'hash-43',
      state: 'pending',
      problem: null,
      events: [{ type: 'proposed', actor: 'lead', at: 100 }],
      appliedRevision: null,
    }
    const snapshots: Record<string, unknown> = {
      't-43': {
        ticketId: 't-43',
        lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
        column: 'implement',
        substate: 'running',
        reason: null,
        revision: 2,
        workers: [
          { id: 'w-1', role: 'worker', label: 'Worker 1', status: 'running', task: 'Build endpoint' },
          { id: 'w-2', role: 'worker', label: 'Worker 2', status: 'running', task: 'Write tests' },
        ],
        messages: [
          {
            id: 'm-43',
            text: 'Add one retry test',
            state: 'answered',
            answer: 'Proposal ready.',
            problem: null,
            proposalId: 'prop-43',
            lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
            createdAt: 100,
            answeredAt: 101,
          },
        ],
        proposals: [t43Proposal],
      },
      't-44': {
        ticketId: 't-44',
        lead: { provider: 'codex', profileId: null, model: 'gpt-5.4', effort: 'high' },
        column: 'plan',
        substate: 'awaitingUser',
        reason: null,
        revision: 1,
        workers: [],
        messages: [],
        proposals: [],
      },
    }

    const fetchCalls: Array<{ method: string; url: string; body?: unknown }> = []
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? (JSON.parse(String(init.body)) as unknown) : undefined
        fetchCalls.push({ method, url, body })

        if (url === '/api/tickets/t-43/lead-chat' && method === 'GET') {
          return Promise.resolve(Response.json(snapshots['t-43']))
        }

        if (url === '/api/tickets/t-44/lead-chat' && method === 'GET') {
          return Promise.resolve(Response.json(snapshots['t-44']))
        }

        if (url === '/api/tickets/t-43/lead-chat/proposals/prop-43/approve' && method === 'POST') {
          const updated = {
            ...(snapshots['t-43'] as Record<string, unknown>),
            proposals: [{ ...t43Proposal, state: 'waitingSafePoint', decidedBy: 'user' }],
          }
          snapshots['t-43'] = updated
          return Promise.resolve(Response.json(updated))
        }

        return Promise.resolve(Response.json(url.includes('/git/changes') ? NO_CHANGES : []))
      }),
    )

    const renderOverlay = (ticketId: string) => (
      <TicketWorkspaceOverlay
        open
        projectId="p-lead"
        ticketId={ticketId}
        onClose={vi.fn()}
        chatPane={<div data-testid="earlier-transcript">Earlier transcript</div>}
        changesPanel={<div>Changes</div>}
      />
    )

    const { rerender } = render(renderOverlay('t-43'))

    // Lead side chat stays closed until the user clicks the Chat tool button.
    expect(screen.queryByTestId('lead-side-chat')).not.toBeInTheDocument()
    const chatTool = screen.getByRole('button', { name: 'Show or hide Chat' })
    expect(chatTool).toHaveAttribute('aria-pressed', 'false')

    fireEvent.click(chatTool)
    expect(chatTool).toHaveAttribute('aria-pressed', 'true')
    const sideChat = await screen.findByTestId('lead-side-chat')
    expect(await within(sideChat).findByText('Worker 1')).toBeVisible()
    expect(within(sideChat).getByText('Add retry test.')).toBeVisible()
    expect(within(sideChat).queryByRole('button', { name: /^send$/i })).not.toBeInTheDocument()

    // Draft in NS-43 is isolated from NS-44.
    const leadInput = within(sideChat).getByLabelText('Message the Lead') as HTMLTextAreaElement
    fireEvent.change(leadInput, { target: { value: 'NS-43 draft' } })

    rerender(renderOverlay('t-44'))
    await waitFor(() => expect(within(screen.getByTestId('lead-side-chat')).getByTestId('lead-chat-lead')).toHaveTextContent(/Codex/i))
    expect((within(screen.getByTestId('lead-side-chat')).getByLabelText('Message the Lead') as HTMLTextAreaElement).value).toBe('')
    expect(within(screen.getByTestId('lead-side-chat')).queryByText('Add retry test.')).not.toBeInTheDocument()

    rerender(renderOverlay('t-43'))
    expect(await within(screen.getByTestId('lead-side-chat')).findByText('Add retry test.')).toBeVisible()
    expect((within(screen.getByTestId('lead-side-chat')).getByLabelText('Message the Lead') as HTMLTextAreaElement).value).toBe('NS-43 draft')

    // Approving a proposal inside the overlay calls the exact scoped endpoint with contentHash.
    fireEvent.click(within(screen.getByTestId('lead-side-chat')).getByRole('button', { name: /Approve/i }))
    expect(await within(screen.getByTestId('lead-side-chat')).findByText('Approved · waiting for safe point')).toBeVisible()
    expect(fetchCalls).toContainEqual({
      method: 'POST',
      url: '/api/tickets/t-43/lead-chat/proposals/prop-43/approve',
      body: { contentHash: 'hash-43' },
    })

    // Previous transcript button opens the separate main chat pane without clearing LeadSideChat.
    fireEvent.click(screen.getByRole('button', { name: 'Toggle chat pane' }))
    expect(screen.queryByTestId('earlier-transcript')).not.toBeInTheDocument()
    fireEvent.click(within(screen.getByTestId('lead-side-chat')).getByRole('button', { name: /Previous transcript/i }))
    expect(screen.getByTestId('earlier-transcript')).toBeInTheDocument()

    // Accessible close button hides LeadSideChat and restores focus to the Chat tool button.
    fireEvent.click(within(screen.getByTestId('lead-side-chat')).getByRole('button', { name: 'Close Lead chat' }))
    expect(screen.queryByTestId('lead-side-chat')).not.toBeInTheDocument()
    expect(chatTool).toHaveAttribute('aria-pressed', 'false')
    expect(chatTool).toHaveFocus()
  })
})
