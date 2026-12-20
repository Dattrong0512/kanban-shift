import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Project } from '../../lib/types'
import { MemoryCard } from '../settings/ProjectMemoryCard'
import { MemoryView } from './MemoryView'
import type { ConversationDetail, ConversationSearchResponse, MemoryEntry, MemoryPage } from './memoryApi'

const sampleProject: Project = {
  id: 'p1',
  name: 'command-proxy',
  repoPath: 'C:\\src\\command-proxy',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('MemoryView — Knowledge tab', () => {
  it('pins pending queue at top, shows ticket link and recall counts, and supports V/E/A keyboard shortcuts', async () => {
    let items: MemoryEntry[] = [
      {
        id: 'm-cand',
        body: 'pscDetails.kind decides individual vs corporate officers',
        kind: 'decision',
        state: 'candidate',
        revision: 1,
        updatedAt: 1_765_700_000_000,
        sources: JSON.stringify([{ ticketId: 't-2437', version: 1, runId: 'r1', revision: 1, step: 'implement', evidence: 'Checked parser', files: ['a.cs', 'b.cs'] }]),
        ticketId: 't-2437',
        ticketKey: 'DSDR-2437',
        ticketTitle: 'Verify corporate officers',
        workflowStep: 'implement',
        fileCount: 2,
        recallCount: 0,
      },
      {
        id: 'm-ver',
        body: 'internalCode 6006 means UBO details are missing',
        kind: 'guide',
        state: 'verified',
        revision: 2,
        updatedAt: 1_765_600_000_000,
        sources: '[]',
        ticketId: 't-2437',
        ticketKey: 'DSDR-2437',
        ticketTitle: 'Verify corporate officers',
        workflowStep: 'plan',
        fileCount: 0,
        recallCount: 4,
        lastRecalledTicketId: 't-2468',
        lastRecalledTicketKey: 'DSDR-2468',
      },
    ]

    const mutations: Array<{ action: string; id?: string; revision?: number; body?: string }> = []
    const onOpenTicket = vi.fn()
    const onPendingCountChange = vi.fn()

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (method === 'GET' && url.includes('/api/projects/p1/memory')) {
          const parsedUrl = new URL(url, 'http://127.0.0.1')
          const statesParam = parsedUrl.searchParams.get('state')?.split(',').filter(Boolean) ?? []
          const visible = statesParam.length > 0 ? items.filter((item) => statesParam.includes(item.state)) : items
          const response: MemoryPage = {
            items: visible,
            totalCount: visible.length,
            pendingCount: items.filter((i) => i.state === 'candidate').length,
            verifiedCount: items.filter((i) => i.state === 'verified').length,
            archivedCount: items.filter((i) => i.state === 'archived').length,
            limit: 25,
            offset: 0,
          }
          return Promise.resolve(Response.json(response))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/memory')) {
          mutations.push(body)

          if (body.action === 'verify') {
            items = items.map((item) => (item.id === body.id ? { ...item, state: 'verified', revision: item.revision + 1 } : item))
          } else if (body.action === 'edit') {
            items = items.map((item) => (item.id === body.id ? { ...item, body: body.body, state: 'candidate', revision: item.revision + 1 } : item))
          } else if (body.action === 'archive') {
            items = items.map((item) => (item.id === body.id ? { ...item, state: 'archived', revision: item.revision + 1 } : item))
          }

          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <MemoryView
        project={sampleProject}
        onOpenTicket={onOpenTicket}
        onPendingCountChange={onPendingCountChange}
      />,
    )

    expect(screen.getByRole('heading', { name: 'Memory' })).toHaveClass('font-serif')
    expect(screen.getByPlaceholderText('Search memory and conversations…')).toBeInTheDocument()
    expect(screen.getByText('command-proxy')).toBeInTheDocument()

    const reviewQueue = await screen.findByRole('region', { name: 'To review queue' })
    expect(within(reviewQueue).getByText('pscDetails.kind decides individual vs corporate officers')).toBeInTheDocument()
    expect(within(reviewQueue).getByText('2 files')).toBeInTheDocument()
    expect(screen.getByText('Used by agents 4 times, last in DSDR-2468')).toBeInTheDocument()
    expect(onPendingCountChange).toHaveBeenCalledWith(1)

    // Clicking source ticket key triggers onOpenTicket.
    fireEvent.click(within(reviewQueue).getByRole('button', { name: 'DSDR-2437' }))
    expect(onOpenTicket).toHaveBeenCalledWith('t-2437')

    // Pressing E opens inline edit on the focused pending item.
    const pendingBody = within(reviewQueue).getByText('pscDetails.kind decides individual vs corporate officers')
    fireEvent.click(pendingBody)
    fireEvent.keyDown(pendingBody, { key: 'e' })
    const editor = await screen.findByRole('textbox', { name: 'Edit memory text' })
    fireEvent.change(editor, { target: { value: 'pscDetails.kind distinguishes individual vs corporate officers' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save as candidate' }))
    await waitFor(() =>
      expect(mutations).toContainEqual(
        expect.objectContaining({
          action: 'edit',
          id: 'm-cand',
          revision: 1,
          body: 'pscDetails.kind distinguishes individual vs corporate officers',
        }),
      ),
    )

    // Pressing V verifies the focused pending item.
    const editedBody = await screen.findByText('pscDetails.kind distinguishes individual vs corporate officers')
    fireEvent.click(editedBody)
    fireEvent.keyDown(editedBody, { key: 'v' })
    await waitFor(() =>
      expect(mutations).toContainEqual(
        expect.objectContaining({
          action: 'verify',
          id: 'm-cand',
          revision: 2,
        }),
      ),
    )

    // Pressing A archives the focused item.
    await waitFor(() => expect(screen.queryByRole('region', { name: 'To review queue' })).not.toBeInTheDocument())
    fireEvent.keyDown(window, { key: 'a' })
    await waitFor(() =>
      expect(mutations).toContainEqual(
        expect.objectContaining({
          action: 'archive',
          id: 'm-cand',
          revision: 3,
        }),
      ),
    )
  }, 15_000)

  it('shows a helpful empty state when a project has no memories yet', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(
          Response.json({
            items: [],
            totalCount: 0,
            pendingCount: 0,
            verifiedCount: 0,
            archivedCount: 0,
            limit: 25,
            offset: 0,
          } satisfies MemoryPage),
        ),
      ),
    )

    render(<MemoryView project={sampleProject} />)

    expect(await screen.findByText('Memories appear here after an agent finishes a step.')).toBeInTheDocument()
  })
})

describe('MemoryView — Conversations tab', () => {
  it('renders grouped highlighted results, opens reader with transcriptMissing notice, Copy Markdown, Resume, and Save to memory', async () => {
    const writeText = vi.fn(() => Promise.resolve())
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })

    const savedBodies: unknown[] = []
    const onResumeInTerminal = vi.fn(() => Promise.resolve())

    const searchPayload: ConversationSearchResponse = {
      groups: [
        {
          ticketId: 't-2437',
          ticketKey: 'DSDR-2437',
          ticketTitle: 'Officer mapping',
          latestUpdatedAt: 1_765_700_000_000,
          matchCount: 2,
          conversations: [
            {
              conversationId: 'conv-1',
              source: 'terminal',
              provider: 'claudeCode',
              cliSessionId: 'cli-1',
              ticketId: 't-2437',
              ticketKey: 'DSDR-2437',
              ticketTitle: 'Officer mapping',
              workflowStep: null,
              startedAt: 1_765_690_000_000,
              updatedAt: 1_765_700_000_000,
              transcriptMissing: false,
              turnCount: 2,
              matchedTurnSeq: 2,
              matchedRole: 'assistant',
              matchedAt: 1_765_700_000_000,
              snippet: 'Use officerCode to classify corporate officers.',
              highlights: [{ start: 4, length: 11 }],
            },
            {
              conversationId: 'conv-missing',
              source: 'terminal',
              provider: 'codex',
              cliSessionId: 'cli-old',
              ticketId: 't-2437',
              ticketKey: 'DSDR-2437',
              ticketTitle: 'Officer mapping',
              workflowStep: null,
              startedAt: 1_765_500_000_000,
              updatedAt: 1_765_510_000_000,
              transcriptMissing: true,
              turnCount: 1,
              matchedTurnSeq: 1,
              matchedRole: 'assistant',
              matchedAt: 1_765_510_000_000,
              snippet: 'Archived redacted turn after CLI cleanup.',
              highlights: [],
            },
          ],
        },
      ],
      totalConversations: 2,
      limit: 20,
      offset: 0,
      indexingEnabled: true,
    }

    const detailById: Record<string, ConversationDetail> = {
      'conv-1': {
        id: 'conv-1',
        projectId: 'p1',
        source: 'terminal',
        provider: 'claudeCode',
        cliSessionId: 'cli-1',
        ticketId: 't-2437',
        ticketKey: 'DSDR-2437',
        ticketTitle: 'Officer mapping',
        workflowStep: null,
        startedAt: 1_765_690_000_000,
        updatedAt: 1_765_700_000_000,
        transcriptMissing: false,
        canResume: true,
        turns: [
          { id: 'turn-1', seq: 1, role: 'user', at: 1_765_690_000_000, text: 'How should officers be mapped?' },
          { id: 'turn-2', seq: 2, role: 'assistant', at: 1_765_700_000_000, text: 'Use officerCode to classify corporate officers.' },
        ],
      },
      'conv-missing': {
        id: 'conv-missing',
        projectId: 'p1',
        source: 'terminal',
        provider: 'codex',
        cliSessionId: 'cli-old',
        ticketId: 't-2437',
        ticketKey: 'DSDR-2437',
        ticketTitle: 'Officer mapping',
        workflowStep: null,
        startedAt: 1_765_500_000_000,
        updatedAt: 1_765_510_000_000,
        transcriptMissing: true,
        canResume: false,
        turns: [
          { id: 'turn-m1', seq: 1, role: 'assistant', at: 1_765_510_000_000, text: 'Archived redacted turn after CLI cleanup.' },
        ],
      },
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (method === 'GET' && url.includes('/conversations/conv-1')) {
          return Promise.resolve(Response.json(detailById['conv-1']))
        }

        if (method === 'GET' && url.includes('/conversations/conv-missing')) {
          return Promise.resolve(Response.json(detailById['conv-missing']))
        }

        if (method === 'GET' && url.includes('/conversations')) {
          return Promise.resolve(Response.json(searchPayload))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/memory')) {
          savedBodies.push(body)
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json({ items: [], totalCount: 0, pendingCount: 0, verifiedCount: 0, archivedCount: 0, limit: 25, offset: 0 }))
      }),
    )

    render(<MemoryView project={sampleProject} initialTab="conversations" onResumeInTerminal={onResumeInTerminal} />)

    const highlighted = await screen.findByText('officerCode', { selector: 'mark' })
    expect(highlighted).toBeInTheDocument()

    // Open conv-1 in the reader drawer.
    fireEvent.click(highlighted.closest('button')!)
    const reader = await screen.findByRole('complementary', { name: 'Conversation reader' })
    expect(await within(reader).findByText('How should officers be mapped?')).toBeInTheDocument()

    // Copy Markdown writes formatted transcript to clipboard.
    fireEvent.click(within(reader).getByRole('button', { name: 'Copy Markdown' }))
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(expect.stringContaining('# DSDR-2437 — Officer mapping')))

    // Resume in terminal calls callback with cliSessionId.
    fireEvent.click(within(reader).getByRole('button', { name: 'Resume in terminal' }))
    await waitFor(() =>
      expect(onResumeInTerminal).toHaveBeenCalledWith({
        ticketId: 't-2437',
        provider: 'claudeCode',
        cliSessionId: 'cli-1',
        conversationId: 'conv-1',
      }),
    )

    // Selecting text inside a turn surfaces "Save to memory" and creates a pending Knowledge item.
    const turnText = within(reader).getByText('Use officerCode to classify corporate officers.')
    vi.spyOn(window, 'getSelection').mockReturnValue({
      isCollapsed: false,
      anchorNode: turnText,
      focusNode: turnText,
      toString: () => 'Use officerCode to classify corporate officers.',
      removeAllRanges: vi.fn(),
    } as unknown as Selection)
    fireEvent.mouseUp(turnText)

    const saveBtn = await within(reader).findByRole('button', { name: 'Save to memory' })
    fireEvent.click(saveBtn)
    await waitFor(() =>
      expect(savedBodies).toContainEqual(
        expect.objectContaining({
          action: 'add',
          body: 'Use officerCode to classify corporate officers.',
          ticketId: 't-2437',
        }),
      ),
    )

    // Opening conv-missing shows transcriptMissing notice and disables Resume in terminal.
    fireEvent.click(screen.getByText('Archived redacted turn after CLI cleanup.').closest('button')!)
    expect(await within(reader).findByText(/The CLI no longer has the original transcript file on disk/i)).toBeInTheDocument()
    expect(within(reader).getByRole('button', { name: 'Resume in terminal' })).toBeDisabled()
  })
})

describe('ProjectMemoryCard — slimmed configuration controls', () => {
  it('renders embedding settings, conversation-indexing switch, and Clear conversation index without memory list', async () => {
    let enabled = true
    let clearCalled = false

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (url.includes('/embeddings')) {
          return Promise.resolve(Response.json({ provider: 'none', endpoint: null, model: '' }))
        }

        if (method === 'GET' && url.includes('/conversation-indexing')) {
          return Promise.resolve(Response.json({ enabled, conversationCount: 3, turnCount: 25 }))
        }

        if (method === 'PUT' && url.includes('/conversation-indexing')) {
          enabled = Boolean(body?.enabled)
          return Promise.resolve(Response.json({ enabled, conversationCount: 3, turnCount: 25 }))
        }

        if (method === 'DELETE' && url.endsWith('/api/projects/p1/conversations')) {
          clearCalled = true
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<MemoryCard projectId="p1" />)

    expect(screen.getByRole('heading', { name: 'Memory' })).toBeInTheDocument()
    expect(screen.queryByPlaceholderText('Search project knowledge…')).not.toBeInTheDocument()
    expect(screen.queryByLabelText('Memory text')).not.toBeInTheDocument()
    expect(await screen.findByLabelText('Embedding provider')).toBeInTheDocument()

    const toggle = await screen.findByRole('switch', { name: 'Index agent conversations' })
    expect(toggle).toHaveAttribute('aria-checked', 'true')
    fireEvent.click(toggle)
    await waitFor(() => expect(toggle).toHaveAttribute('aria-checked', 'false'))

    fireEvent.click(screen.getByRole('button', { name: 'Clear conversation index' }))
    fireEvent.click(screen.getByRole('button', { name: 'Confirm clear' }))
    await waitFor(() => expect(clearCalled).toBe(true))
    expect(await screen.findByText(/Cleared the conversation index/i)).toBeInTheDocument()
  })
})
