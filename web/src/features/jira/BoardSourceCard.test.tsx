import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { BoardSourcePreviewPage, JiraBoardSource, JiraVisibleProject } from '../../lib/jira'
import { BoardSourceCard } from './BoardSourceCard'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

const VISIBLE_PROJECTS: JiraVisibleProject[] = [
  { key: 'ABC', name: 'Core Platform' },
  { key: 'DEF', name: 'Mobile App' },
]

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('BoardSourceCard', () => {
  it('picks a project, pre-selects non-imported tickets, lets user untick one, and imports remaining tickets', async () => {
    const bodies: Record<string, unknown> = {}
    const onOpenTicket = vi.fn()
    const preview: BoardSourcePreviewPage = {
      issues: [
        { key: 'ABC-101', summary: 'Already imported ticket', status: 'To Do', issueType: 'Story', priority: 'Medium', updated: null, alreadyOnBoard: true },
        { key: 'ABC-102', summary: 'Add billing export', status: 'To Do', issueType: 'Story', priority: 'High', updated: null, alreadyOnBoard: false },
        { key: 'ABC-103', summary: 'Fix login redirect', status: 'In Progress', issueType: 'Bug', priority: 'High', updated: null, alreadyOnBoard: false },
      ],
      nextPageToken: null,
      isLast: true,
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = init?.method ?? 'GET'

        if (init?.body) {
          bodies[`${method} ${url}`] = JSON.parse(init.body as string)
        }

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json(VISIBLE_PROJECTS))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'GET') {
          return Promise.resolve(json(null))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'PUT') {
          const payload = JSON.parse(init!.body as string) as { projectKey: string; view: JiraBoardSource['view']; sourceUrl?: string | null }
          return Promise.resolve(
            json({
              projectKey: payload.projectKey,
              view: payload.view,
              sourceUrl: payload.sourceUrl ?? null,
              updatedAt: 1000,
            }),
          )
        }

        if (url === '/api/projects/p1/jira/board-source/preview') {
          return Promise.resolve(json(preview))
        }

        if (url === '/api/projects/p1/tickets/import') {
          return Promise.resolve(
            json([{ issueKey: 'ABC-102', outcome: 'imported', ticketId: 't-102', version: 1, error: null, errorCode: null }]),
          )
        }

        return Promise.resolve(json({ error: `Unexpected ${method} ${url}` }, 500))
      }),
    )

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onOpenTicket={onOpenTicket}
        onReauthRequired={vi.fn()}
      />,
    )

    expect(screen.getByText("Uses the project and sprint, not the board's saved filter.")).toBeInTheDocument()

    const projectSelect = await screen.findByLabelText('Jira project')
    fireEvent.change(projectSelect, { target: { value: 'ABC' } })
    fireEvent.click(screen.getByRole('button', { name: 'Load' }))

    expect(await screen.findByText('ABC · Active sprint')).toBeInTheDocument()
    expect(bodies['PUT /api/projects/p1/jira/board-source']).toEqual({
      projectKey: 'ABC',
      view: 'activeSprint',
      sourceUrl: null,
    })

    const list = await screen.findByRole('list', { name: 'Board source preview' })
    const cb101 = within(list).getByLabelText('Select ABC-101')
    const cb102 = within(list).getByLabelText('Select ABC-102')
    const cb103 = within(list).getByLabelText('Select ABC-103')

    expect(cb101).not.toBeChecked()
    expect(cb101).toBeDisabled()
    expect(cb102).toBeChecked()
    expect(cb103).toBeChecked()

    const onBoardChip = within(list).getByText('On board').closest('span')
    expect(onBoardChip).not.toBeNull()
    expect(onBoardChip!.parentElement?.querySelector('svg[aria-hidden="true"]')).not.toBeNull()
    expect(screen.getByRole('button', { name: 'Import 2 tickets' })).toBeInTheDocument()

    fireEvent.click(cb103)
    expect(cb103).not.toBeChecked()
    expect(screen.getByRole('button', { name: 'Import 1 ticket' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Import 1 ticket' }))
    expect(await screen.findByText('Imported')).toBeInTheDocument()
    expect(bodies['POST /api/projects/p1/tickets/import']).toEqual({ issueKeys: ['ABC-102'] })

    fireEvent.click(screen.getByRole('button', { name: 'Open' }))
    expect(onOpenTicket).toHaveBeenCalledWith('t-102')
    expect(within(list).getAllByText('On board')).toHaveLength(2)
  })

  it('resolves a valid generic Jira link and fills the project key', async () => {
    const resolveBodies: unknown[] = []
    const saveBodies: unknown[] = []
    const boardUrl = 'https://your-site.atlassian.net/jira/software/c/projects/ABC/boards/12'

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = init?.method ?? 'GET'

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json(VISIBLE_PROJECTS))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'GET') {
          return Promise.resolve(json(null))
        }

        if (url === '/api/projects/p1/jira/board-source/resolve') {
          resolveBodies.push(JSON.parse(init!.body as string))
          return Promise.resolve(json({ projectKey: 'ABC' }))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'PUT') {
          const payload = JSON.parse(init!.body as string) as { projectKey: string; view: JiraBoardSource['view']; sourceUrl: string | null }
          saveBodies.push(payload)
          return Promise.resolve(json({ ...payload, updatedAt: 1000 }))
        }

        if (url === '/api/projects/p1/jira/board-source/preview') {
          return Promise.resolve(json({ issues: [], nextPageToken: null, isLast: true }))
        }

        return Promise.resolve(json({ error: `Unexpected ${method} ${url}` }, 500))
      }),
    )

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onReauthRequired={vi.fn()}
      />,
    )

    const linkInput = await screen.findByLabelText('Paste a board or issue link')
    fireEvent.change(linkInput, { target: { value: boardUrl } })
    fireEvent.click(screen.getByRole('button', { name: 'Resolve link' }))

    expect(await screen.findByText('Resolved project ABC.')).toBeInTheDocument()
    expect(resolveBodies).toEqual([{ url: boardUrl }])
    expect(screen.getByLabelText('Jira project')).toHaveValue('ABC')

    fireEvent.click(screen.getByRole('button', { name: 'Load' }))
    expect(await screen.findByText('ABC · Active sprint')).toBeInTheDocument()
    expect(saveBodies).toEqual([{ projectKey: 'ABC', view: 'activeSprint', sourceUrl: boardUrl }])
  })

  it('rejects a pasted link from another host immediately with zero resolve network request', async () => {
    const fetchMock = vi.fn((url: string) => {
      if (url === '/api/projects/p1/jira/projects') {
        return Promise.resolve(json(VISIBLE_PROJECTS))
      }

      if (url === '/api/projects/p1/jira/board-source') {
        return Promise.resolve(json(null))
      }

      return Promise.resolve(json({ error: `Unexpected ${url}` }, 500))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onReauthRequired={vi.fn()}
      />,
    )

    const linkInput = await screen.findByLabelText('Paste a board or issue link')
    fireEvent.change(linkInput, { target: { value: 'https://other-site.atlassian.net/browse/ABC-123' } })
    fireEvent.click(screen.getByRole('button', { name: 'Resolve link' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent(/different Jira site/i)
    expect(alert).toHaveTextContent('other-site.atlassian.net')

    const resolveCalls = fetchMock.mock.calls.filter(([u]) => String(u).includes('/board-source/resolve'))
    expect(resolveCalls).toHaveLength(0)
  })

  it('switches views, reopens picker on Change, and re-runs preview on Refresh', async () => {
    let saved: JiraBoardSource = {
      projectKey: 'ABC',
      view: 'activeSprint',
      sourceUrl: null,
      updatedAt: 1000,
    }
    let refreshCount = 0

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = init?.method ?? 'GET'

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json(VISIBLE_PROJECTS))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'GET') {
          return Promise.resolve(json(saved))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'PUT') {
          const body = JSON.parse(init!.body as string) as { projectKey: string; view: JiraBoardSource['view']; sourceUrl: string | null }
          saved = { ...body, updatedAt: Date.now() }
          return Promise.resolve(json(saved))
        }

        if (url === '/api/projects/p1/jira/board-source/preview') {
          refreshCount += 1

          if (saved.view === 'backlog') {
            return Promise.resolve(
              json({
                issues: [
                  {
                    key: 'ABC-201',
                    summary: 'Backlog item',
                    status: 'To Do',
                    issueType: 'Task',
                    priority: 'Low',
                    updated: null,
                    alreadyOnBoard: refreshCount >= 3,
                  },
                ],
                nextPageToken: null,
                isLast: true,
              }),
            )
          }

          return Promise.resolve(
            json({
              issues: [
                {
                  key: 'ABC-101',
                  summary: 'Sprint item',
                  status: 'In Progress',
                  issueType: 'Story',
                  priority: 'High',
                  updated: null,
                  alreadyOnBoard: false,
                },
              ],
              nextPageToken: null,
              isLast: true,
            }),
          )
        }

        return Promise.resolve(json({ error: `Unexpected ${method} ${url}` }, 500))
      }),
    )

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onReauthRequired={vi.fn()}
      />,
    )

    expect(await screen.findByText('ABC · Active sprint')).toBeInTheDocument()
    expect(await screen.findByText('Sprint item')).toBeInTheDocument()

    // Switch view to Backlog
    fireEvent.click(screen.getByRole('button', { name: 'Backlog' }))
    expect(await screen.findByText('ABC · Backlog')).toBeInTheDocument()
    expect(await screen.findByText('Backlog item')).toBeInTheDocument()
    expect(screen.getByLabelText('Select ABC-201')).toBeChecked()

    // Refresh reflects updated alreadyOnBoard status
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }))
    await waitFor(() => expect(screen.getByText('On board')).toBeInTheDocument())
    expect(screen.getByLabelText('Select ABC-201')).toBeDisabled()
    expect(screen.getByLabelText('Select ABC-201')).not.toBeChecked()

    // Change reopens picker
    fireEvent.click(screen.getByRole('button', { name: 'Change' }))
    expect(screen.getByRole('form', { name: 'Board source picker' })).toBeInTheDocument()
    expect(screen.getByLabelText('Jira project')).toHaveValue('ABC')
  })

  it('pages through preview results with Load more using nextPageToken', async () => {
    const cursors: (string | null)[] = []
    const saved: JiraBoardSource = {
      projectKey: 'ABC',
      view: 'openIssues',
      sourceUrl: null,
      updatedAt: 1000,
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json(VISIBLE_PROJECTS))
        }

        if (url === '/api/projects/p1/jira/board-source') {
          return Promise.resolve(json(saved))
        }

        if (url === '/api/projects/p1/jira/board-source/preview') {
          const body = JSON.parse(init!.body as string) as { cursor: string | null }
          cursors.push(body.cursor)

          if (body.cursor === null) {
            return Promise.resolve(
              json({
                issues: [
                  { key: 'ABC-1', summary: 'First page issue', status: 'To Do', issueType: 'Story', priority: null, updated: null, alreadyOnBoard: false },
                ],
                nextPageToken: 'page-2-token',
                isLast: false,
              }),
            )
          }

          return Promise.resolve(
            json({
              issues: [
                { key: 'ABC-2', summary: 'Second page issue', status: 'To Do', issueType: 'Task', priority: null, updated: null, alreadyOnBoard: false },
                { key: 'ABC-3', summary: 'Already there', status: 'To Do', issueType: 'Task', priority: null, updated: null, alreadyOnBoard: true },
              ],
              nextPageToken: null,
              isLast: true,
            }),
          )
        }

        return Promise.resolve(json({ error: `Unexpected ${url}` }, 500))
      }),
    )

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onReauthRequired={vi.fn()}
      />,
    )

    expect(await screen.findByText('First page issue')).toBeInTheDocument()
    // Untick first-page ticket to verify its selection state survives Load more
    fireEvent.click(screen.getByLabelText('Select ABC-1'))
    expect(screen.getByLabelText('Select ABC-1')).not.toBeChecked()

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }))
    expect(await screen.findByText('Second page issue')).toBeInTheDocument()
    expect(cursors).toEqual([null, 'page-2-token'])
    expect(screen.getByLabelText('Select ABC-1')).not.toBeChecked()
    expect(screen.getByLabelText('Select ABC-2')).toBeChecked()
    expect(screen.getByLabelText('Select ABC-3')).toBeDisabled()
    expect(screen.queryByRole('button', { name: 'Load more' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Import 1 ticket' })).toBeInTheDocument()
  })

  it('falls back smoothly to manual project key and link paste when project listing returns 501', async () => {
    const savedBodies: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = init?.method ?? 'GET'

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json({ error: 'Not implemented' }, 501))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'GET') {
          return Promise.resolve(json(null))
        }

        if (url === '/api/projects/p1/jira/board-source' && method === 'PUT') {
          const payload = JSON.parse(init!.body as string) as { projectKey: string; view: JiraBoardSource['view']; sourceUrl: string | null }
          savedBodies.push(payload)
          return Promise.resolve(json({ ...payload, updatedAt: 2000 }))
        }

        if (url === '/api/projects/p1/jira/board-source/preview') {
          return Promise.resolve(
            json({
              issues: [
                { key: 'ABC-123', summary: 'Manual key ticket', status: 'To Do', issueType: 'Story', priority: null, updated: null, alreadyOnBoard: false },
              ],
              nextPageToken: null,
              isLast: true,
            }),
          )
        }

        return Promise.resolve(json({ error: `Unexpected ${method} ${url}` }, 500))
      }),
    )

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onReauthRequired={vi.fn()}
      />,
    )

    const keyInput = await screen.findByLabelText('Jira project key')
    expect(keyInput).toHaveAttribute('placeholder', 'ABC')
    expect(screen.getByLabelText('Paste a board or issue link')).toBeInTheDocument()

    fireEvent.change(keyInput, { target: { value: 'abc' } })
    fireEvent.click(screen.getByRole('button', { name: 'Open issues' }))
    fireEvent.click(screen.getByRole('button', { name: 'Load' }))

    expect(await screen.findByText('ABC · Open issues')).toBeInTheDocument()
    expect(await screen.findByText('Manual key ticket')).toBeInTheDocument()
    expect(savedBodies).toEqual([{ projectKey: 'ABC', view: 'openIssues', sourceUrl: null }])
  })

  it('filters visible Jira projects by key or name and accepts case-insensitive host matches on link paste', async () => {
    const resolveBodies: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json(VISIBLE_PROJECTS))
        }

        if (url === '/api/projects/p1/jira/board-source') {
          return Promise.resolve(json(null))
        }

        if (url === '/api/projects/p1/jira/board-source/resolve') {
          resolveBodies.push(JSON.parse(init!.body as string))
          return Promise.resolve(json({ projectKey: 'DEF' }))
        }

        return Promise.resolve(json({ error: `Unexpected ${url}` }, 500))
      }),
    )

    render(
      <BoardSourceCard
        projectId="p1"
        siteUrl="https://your-site.atlassian.net"
        importedKeys={new Set()}
        onReauthRequired={vi.fn()}
      />,
    )

    const select = await screen.findByLabelText('Jira project')
    const filterInput = screen.getByLabelText('Filter Jira projects')

    fireEvent.change(filterInput, { target: { value: 'Mobile' } })
    const options = within(select).getAllByRole('option').map((o) => o.textContent)
    expect(options).toEqual(['Choose a project…', 'DEF — Mobile App'])

    const upperHostUrl = 'https://YOUR-SITE.ATLASSIAN.NET/browse/DEF-42'
    fireEvent.change(screen.getByLabelText('Paste a board or issue link'), { target: { value: upperHostUrl } })
    fireEvent.click(screen.getByRole('button', { name: 'Resolve link' }))

    expect(await screen.findByText('Resolved project DEF.')).toBeInTheDocument()
    expect(resolveBodies).toEqual([{ url: upperHostUrl }])
    expect(select).toHaveValue('DEF')
  })
})
