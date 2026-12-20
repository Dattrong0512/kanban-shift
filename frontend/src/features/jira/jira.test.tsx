import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { Board } from '../board/Board'
import { TicketPanel } from '../tickets/TicketPanel'
import { TicketWatch } from '../tickets/TicketWatch'
import { JiraView } from './JiraView'
import type { JiraConnection, TicketCard, TicketDetail } from '../../lib/jira'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

function createFakeRealtime() {
  const listeners = new Set<(events: EventEnvelope[]) => void>()
  const realtime = {
    subscribe(listener: (events: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    subscribeProject() {
      return () => undefined
    },
  } as unknown as Realtime

  const emit = (...events: EventEnvelope[]) => {
    act(() => {
      for (const listener of listeners) {
        listener(events)
      }
    })
  }

  return { realtime, emit }
}

const ticketDetail: TicketDetail = {
  id: 't1',
  projectId: 'p1',
  issueKey: 'PROJ-1',
  title: 'Sign in',
  type: 'Story',
  priority: 'High',
  labels: ['web'],
  jiraStatus: 'In Progress',
  jiraUrl: 'https://acme.atlassian.net/browse/PROJ-1',
  column: 'backlog',
  substate: null,
  version: 2,
  description: 'As a user…',
  acFound: true,
  acceptanceCriteria: [
    { key: 'AC-2', text: 'Show an error', state: 'active' },
    { key: 'AC-1', text: 'Sign in with SSO', state: 'modified' },
    { key: 'AC-4', text: 'Export', state: 'added' },
    { key: 'AC-3', text: 'Remember me', state: 'removed' },
  ],
  versions: [
    { number: 2, changeSummary: 'AC-1 modified, 1 AC added, AC-3 removed.', createdAt: 2 },
    { number: 1, changeSummary: 'Imported from Jira.', createdAt: 1 },
  ],
  lastRefreshedAt: 2,
  createdAt: 1,
  links: [{ key: 'PROJ-7', summary: 'Database', status: 'Done', relation: 'is blocked by' }],
  commentCount: 1,
}

const jiraEvent = (status: string): EventEnvelope => ({
  id: 'e1',
  type: 'JiraConnectionChanged',
  at: 1,
  payload: { status },
})

afterEach(() => vi.unstubAllGlobals())

const project: Project = {
  id: 'p1',
  name: 'shop',
  repoPath: 'C:\\src\\shop',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 0,
  lastOpenedAt: null,
}

const disconnected: JiraConnection = {
  status: 'disconnected',
  authKind: null,
  accountEmail: null,
  cloudId: null,
  siteUrl: null,
  sites: [],
  authorizeUrl: null,
  error: null,
  lastTestedAt: null,
}

const connected: JiraConnection = {
  ...disconnected,
  status: 'connected',
  authKind: 'apiToken',
  accountEmail: 'dev@example.com',
  cloudId: 'c1',
  siteUrl: 'https://acme.atlassian.net',
  sites: [{ cloudId: 'c1', name: 'acme', url: 'https://acme.atlassian.net' }],
}

const card = (over: Partial<TicketCard> = {}): TicketCard => ({
  id: 't1',
  issueKey: 'PROJ-1',
  title: 'Sign in',
  type: 'Story',
  priority: 'Medium',
  labels: [],
  jiraStatus: 'To Do',
  column: 'backlog',
  substate: null,
  version: 1,
  acCount: 3,
  acFound: true,
  lastActivityAt: 0,
  ...over,
})

describe('Board', () => {
  it('places cards in their column and preserves AC and version metadata in accessible context', () => {
    const onSelect = vi.fn()
    render(<Board tickets={[card(), card({ id: 't2', issueKey: 'PROJ-2', title: 'Spike', acFound: false, acCount: 0, version: 2 })]} onSelect={onSelect} />)
    expect(screen.getByLabelText('2 tickets')).toBeInTheDocument()
    const first = screen.getByRole('button', { name: /^PROJ-1 Sign in/ })
    const second = screen.getByRole('button', { name: /^PROJ-2 Spike/ })
    expect(first).toHaveAccessibleName(/3 AC/)
    expect(second).toHaveAccessibleName(/No AC/)
    expect(second).toHaveAccessibleName(/version 2/)
    expect(second.getAttribute('title')).toContain('v2')
    expect(second.getAttribute('title')).toContain('No AC')
    fireEvent.click(first)
    expect(onSelect).toHaveBeenCalledWith('t1')
  })
})

describe('JiraView', () => {
  it('shows the connection state and sends the user to Settings -> Jira to connect', async () => {
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url === '/api/jira/connection/oauth') {
          return Promise.resolve(json({ ...disconnected, status: 'connecting', authorizeUrl: 'https://auth.atlassian.com/authorize?x=1' }))
        }

        if (url === '/api/jira/connection') {
          return Promise.resolve(json(disconnected))
        }

        return Promise.resolve(json({ jiraProjectKey: null, acSource: { kind: 'heading', headings: ['AC'] } }))
      }),
    )
    const onOpenJiraSettings = vi.fn()
    render(<JiraView project={project} realtime={null} importedKeys={new Set()} onOpenJiraSettings={onOpenJiraSettings} />)
    const region = await screen.findByRole('region', { name: 'Atlassian connection' })
    expect(await within(region).findByText('Jira is not connected.')).toBeInTheDocument()
    // The connection is managed in one place only: no sign-in forms here.
    expect(screen.queryByRole('button', { name: /Use an API token/ })).not.toBeInTheDocument()
    fireEvent.click(within(region).getByRole('button', { name: /Connect in Settings/ }))
    expect(onOpenJiraSettings).toHaveBeenCalledTimes(1)
    expect(calls).not.toContain('POST /api/jira/connection/oauth')
  })

  it('collapses JQL search by default, expands it to search with project JQL, and imports selected issues', async () => {
    const bodies: Record<string, unknown> = {}
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(init.body as string)
        }

        if (url === '/api/jira/connection') {
          return Promise.resolve(json(connected))
        }

        if (url === '/api/projects/p1/jira') {
          return Promise.resolve(json({ jiraProjectKey: 'PROJ', acSource: { kind: 'heading', headings: ['AC'] } }))
        }

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json([{ key: 'PROJ', name: 'Core Project' }]))
        }

        if (url === '/api/projects/p1/jira/board-source') {
          return Promise.resolve(json(null))
        }

        if (url === '/api/jira/search') {
          return Promise.resolve(
            json({
              issues: [
                { key: 'PROJ-1', summary: 'Sign in', status: 'To Do', issueType: 'Story', priority: null, updated: null },
                { key: 'PROJ-2', summary: 'Export', status: 'Done', issueType: 'Task', priority: null, updated: null },
              ],
              nextPageToken: 'n1',
              isLast: false,
            }),
          )
        }

        return Promise.resolve(json([{ issueKey: 'PROJ-2', outcome: 'imported', ticketId: 't2', version: 1, error: null, errorCode: null }]))
      }),
    )
    render(<JiraView project={project} realtime={null} importedKeys={new Set(['PROJ-1'])} />)
    const disclosure = await screen.findByRole('button', { name: 'Advanced: search with JQL' })
    expect(disclosure).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByLabelText('JQL')).not.toBeInTheDocument()

    fireEvent.click(disclosure)
    expect(disclosure).toHaveAttribute('aria-expanded', 'true')

    const jql = await screen.findByLabelText('JQL')
    expect(jql).toHaveValue('project = PROJ AND statusCategory != Done ORDER BY updated DESC')
    fireEvent.click(screen.getByRole('button', { name: 'Search' }))
    expect(await screen.findByText('Export')).toBeInTheDocument()
    expect(screen.getByText('on board')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Load more' })).toBeInTheDocument()
    fireEvent.click(screen.getByLabelText('Select PROJ-2'))
    fireEvent.click(screen.getByRole('button', { name: /Import 1 to Backlog/ }))
    expect(await screen.findByText('Imported')).toBeInTheDocument()
    expect(bodies['/api/projects/p1/tickets/import']).toEqual({ issueKeys: ['PROJ-2'] })
  })

  it('shows Reconnect required with icon and text when OAuth sign-in expires', async () => {
    const calls: string[] = []
    const reconnectOauth: JiraConnection = {
      ...connected,
      status: 'reconnectRequired',
      authKind: 'oauth',
      error: 'Your Atlassian sign-in expired. Reconnect Jira to continue.',
    }
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url === '/api/jira/connection/oauth') {
          return Promise.resolve(json({ ...reconnectOauth, status: 'connecting', authorizeUrl: 'https://auth.atlassian.com/authorize?x=2' }))
        }

        if (url === '/api/jira/connection') {
          return Promise.resolve(json(reconnectOauth))
        }

        return Promise.resolve(json({ jiraProjectKey: 'PROJ', acSource: { kind: 'heading', headings: ['AC'] } }))
      }),
    )

    const onOpenJiraSettings = vi.fn()
    render(<JiraView project={project} realtime={null} importedKeys={new Set()} onOpenJiraSettings={onOpenJiraSettings} />)
    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required')
    expect(alert).toHaveTextContent('Your Atlassian sign-in expired. Reconnect Jira to continue.')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()
    expect(screen.queryByLabelText('JQL')).not.toBeInTheDocument()

    const reconnectButton = screen.getByRole('button', { name: /Reconnect in Settings/ })
    expect(reconnectButton).toHaveAttribute('type', 'button')
    fireEvent.click(reconnectButton)
    expect(onOpenJiraSettings).toHaveBeenCalledTimes(1)
    expect(calls).not.toContain('POST /api/jira/connection/oauth')
  })

  it('shows Reconnect required and reloads the connection on search reauth failure', async () => {
    let currentConnection: JiraConnection = connected
    const reconnectToken: JiraConnection = {
      ...connected,
      status: 'reconnectRequired',
      authKind: 'apiToken',
      error: 'Atlassian rejected the API token. Reconnect Jira with a valid API token.',
    }
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/jira/connection') {
          return Promise.resolve(json(currentConnection))
        }

        if (url === '/api/projects/p1/jira') {
          return Promise.resolve(json({ jiraProjectKey: 'PROJ', acSource: { kind: 'heading', headings: ['AC'] } }))
        }

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json([{ key: 'PROJ', name: 'Core Project' }]))
        }

        if (url === '/api/projects/p1/jira/board-source') {
          return Promise.resolve(json(null))
        }

        if (url === '/api/jira/search') {
          currentConnection = reconnectToken
          return Promise.resolve(json({ error: reconnectToken.error, code: 'reauth_required' }, 424))
        }

        return Promise.resolve(json(connected))
      }),
    )

    render(<JiraView project={project} realtime={null} importedKeys={new Set()} onOpenJiraSettings={vi.fn()} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Advanced: search with JQL' }))
    await screen.findByLabelText('JQL')
    fireEvent.click(screen.getByRole('button', { name: 'Search' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required')
    expect(alert).toHaveTextContent('Atlassian rejected the API token.')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()
    expect(screen.getByRole('button', { name: /Reconnect in Settings/ })).toBeInTheDocument()
  })

  it('keeps the requirement rules in the Jira view and reloads the connection when Load fields needs a new sign-in', async () => {
    let currentConnection: JiraConnection = connected
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/jira/connection') {
          return Promise.resolve(json(currentConnection))
        }

        if (url === '/api/projects/p1/jira') {
          return Promise.resolve(json({ jiraProjectKey: 'PROJ', acSource: { kind: 'field', fieldId: null, fieldName: null } }))
        }

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json([{ key: 'PROJ', name: 'Core Project' }]))
        }

        if (url === '/api/projects/p1/jira/board-source') {
          return Promise.resolve(json(null))
        }

        if (url.includes('/jira/issues/PROJ-1/fields')) {
          currentConnection = {
            ...connected,
            status: 'reconnectRequired',
            error: 'Your Atlassian sign-in expired. Reconnect Jira to continue.',
          }
          return Promise.resolve(json({ error: currentConnection.error, code: 'reauth_required' }, 424))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(<JiraView project={project} realtime={null} importedKeys={new Set()} />)
    const rules = await screen.findByRole('region', { name: 'Project Jira settings' })
    expect(within(rules).queryByLabelText('Jira project key')).not.toBeInTheDocument()
    fireEvent.change(within(rules).getByLabelText('Sample issue'), { target: { value: 'PROJ-1' } })
    fireEvent.click(within(rules).getByRole('button', { name: 'Load fields' }))

    const alert = await within(screen.getByRole('region', { name: 'Atlassian connection' })).findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required')
    expect(alert).toHaveTextContent('Your Atlassian sign-in expired. Reconnect Jira to continue.')
  })

  it('moves focus to the Board source heading when focusBoardSourceToken increments', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/jira/connection') {
          return Promise.resolve(json(connected))
        }

        if (url === '/api/projects/p1/jira') {
          return Promise.resolve(json({ jiraProjectKey: 'ABC', acSource: { kind: 'heading', headings: ['AC'] } }))
        }

        if (url === '/api/projects/p1/jira/projects') {
          return Promise.resolve(json([{ key: 'ABC', name: 'Core Platform' }]))
        }

        if (url === '/api/projects/p1/jira/board-source') {
          return Promise.resolve(json(null))
        }

        return Promise.resolve(json(null))
      }),
    )

    const { rerender } = render(<JiraView project={project} realtime={null} importedKeys={new Set()} focusBoardSourceToken={0} />)
    const heading = await screen.findByRole('heading', { name: 'Board source' })
    expect(document.activeElement).not.toBe(heading)

    rerender(<JiraView project={project} realtime={null} importedKeys={new Set()} focusBoardSourceToken={1} />)
    await waitFor(() => expect(document.activeElement).toBe(heading))
  })
})

describe('TicketPanel', () => {
  it('shows AC keys with change state as icon + text and refreshes', async () => {
    const detail: TicketDetail = {
      id: 't1',
      projectId: 'p1',
      issueKey: 'PROJ-1',
      title: 'Sign in',
      type: 'Story',
      priority: 'High',
      labels: ['web'],
      jiraStatus: 'In Progress',
      jiraUrl: 'https://acme.atlassian.net/browse/PROJ-1',
      column: 'backlog',
      substate: null,
      version: 2,
      description: 'As a user…',
      acFound: true,
      acceptanceCriteria: [
        { key: 'AC-2', text: 'Show an error', state: 'active' },
        { key: 'AC-1', text: 'Sign in with SSO', state: 'modified' },
        { key: 'AC-4', text: 'Export', state: 'added' },
        { key: 'AC-3', text: 'Remember me', state: 'removed' },
      ],
      versions: [
        { number: 2, changeSummary: 'AC-1 modified, 1 AC added, AC-3 removed.', createdAt: 2 },
        { number: 1, changeSummary: 'Imported from Jira.', createdAt: 1 },
      ],
      lastRefreshedAt: 2,
      createdAt: 1,
      links: [{ key: 'PROJ-7', summary: 'Database', status: 'Done', relation: 'is blocked by' }],
      commentCount: 1,
    }
    const fetchMock = vi.fn((url: string) =>
      Promise.resolve(
        url.endsWith('/refresh')
          ? json({ issueKey: 'PROJ-1', outcome: 'unchanged', ticketId: 't1', version: 2, error: null, errorCode: null })
          : url.includes('/comments')
            ? json({ comments: [{ id: '1', author: 'An', body: 'Ship it', created: null }], startAt: 0, total: 1, isLast: true })
            : json(detail),
      ),
    )
    vi.stubGlobal('fetch', fetchMock)
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Show more' }))
    expect(await screen.findByText('Sign in with SSO')).toBeInTheDocument()
    expect(screen.getByText('Changed')).toBeInTheDocument()
    expect(screen.getByText('New')).toBeInTheDocument()
    expect(screen.getByText('Removed')).toBeInTheDocument()
    expect(screen.getByText('Acceptance criteria (3)')).toBeInTheDocument()
    expect(screen.getByRole('link', { name: 'PROJ-7' })).toHaveAttribute('href', 'https://acme.atlassian.net/browse/PROJ-7')
    fireEvent.click(screen.getByRole('button', { name: 'Load comments' }))
    expect(await screen.findByText('Ship it')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'More actions' }))
    expect(screen.getByRole('menuitem', { name: /Open in Jira/ })).toHaveAttribute('href', 'https://acme.atlassian.net/browse/PROJ-1')
    fireEvent.click(screen.getByRole('menuitem', { name: /Refresh from Jira/ }))
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Already up to date with Jira.'))
  })

  it('shows Reconnect required icon and warning styling on comment reauth failure and clears when Jira reconnects', async () => {
    const { realtime, emit } = createFakeRealtime()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url.endsWith('/workflow/watch')) {
          return Promise.resolve(json({ mode: 'disabled', minutes: 5, dailyLimit: 3, outcome: null, lastCheck: null, nextCheck: null }))
        }

        if (url.includes('/comments')) {
          return Promise.resolve(json({ error: 'Your Atlassian sign-in expired. Reconnect Jira to continue.', code: 'reauth_required' }, 424))
        }

        return Promise.resolve(json(ticketDetail))
      }),
    )

    render(<TicketPanel ticketId="t1" projectId="p1" realtime={realtime} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Show more' }))
    fireEvent.click(screen.getByRole('button', { name: 'Load comments' }))

    const comments = screen.getByRole('region', { name: 'Comments' })
    const alert = await within(comments).findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required — Your Atlassian sign-in expired. Reconnect Jira to continue.')
    expect(alert.className).toContain('text-warning')
    expect(alert.className).not.toContain('text-danger')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()

    emit(jiraEvent('reconnectRequired'))
    await waitFor(() => expect(within(comments).getByRole('alert')).toBeInTheDocument())

    emit(jiraEvent('connected'))
    await waitFor(() => expect(within(comments).queryByRole('alert')).not.toBeInTheDocument())
  })

  it('shows an error icon on non-reauth comment failures and keeps the alert on Jira connection updates', async () => {
    const { realtime, emit } = createFakeRealtime()
    const fetchMock = vi.fn((url: string) => {
      if (url.endsWith('/workflow/watch')) {
        return Promise.resolve(json({ mode: 'disabled', minutes: 5, dailyLimit: 3, outcome: null, lastCheck: null, nextCheck: null }))
      }

      if (url.includes('/comments')) {
        return Promise.resolve(json({ error: 'Jira is temporarily unavailable.', code: 'unreachable' }, 502))
      }

      return Promise.resolve(json(ticketDetail))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<TicketPanel ticketId="t1" projectId="p1" realtime={realtime} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Show more' }))
    fireEvent.click(screen.getByRole('button', { name: 'Load comments' }))

    const comments = screen.getByRole('region', { name: 'Comments' })
    const alert = await within(comments).findByRole('alert')
    expect(alert).toHaveTextContent('Jira is temporarily unavailable.')
    expect(alert).not.toHaveTextContent('Reconnect required')
    expect(alert.className).toContain('text-danger')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()

    const callsBefore = fetchMock.mock.calls.length
    emit(jiraEvent('connected'))
    await waitFor(() => expect(fetchMock.mock.calls.length).toBeGreaterThan(callsBefore))
    expect(within(comments).getByRole('alert')).toHaveTextContent('Jira is temporarily unavailable.')
  })

  it('clears stale Refresh from Jira Reconnect required banner when JiraConnectionChanged reports connected', async () => {
    const { realtime, emit } = createFakeRealtime()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url.endsWith('/workflow/watch')) {
          return Promise.resolve(json({ mode: 'disabled', minutes: 5, dailyLimit: 3, outcome: null, lastCheck: null, nextCheck: null }))
        }

        if (url.endsWith('/refresh')) {
          return Promise.resolve(json({ error: 'Atlassian rejected the API token. Reconnect Jira with a valid API token.', code: 'reauth_required' }, 424))
        }

        return Promise.resolve(json(ticketDetail))
      }),
    )

    render(<TicketPanel ticketId="t1" projectId="p1" realtime={realtime} />)
    fireEvent.click(await screen.findByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: /Refresh from Jira/ }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required — Atlassian rejected the API token. Reconnect Jira with a valid API token.')
    expect(alert.className).toContain('text-warning')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()

    emit(jiraEvent('reconnectRequired'))
    await waitFor(() => expect(screen.getByRole('alert')).toBeInTheDocument())

    emit(jiraEvent('connected'))
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  })
})

describe('TicketWatch', () => {
  it('surfaces Reconnect required inside collapsed summary and updates live on JiraConnectionChanged', async () => {
    const { realtime, emit } = createFakeRealtime()
    let currentWatch: {
      mode: 'disabled' | 'notify' | 'auto'
      minutes: number
      dailyLimit: number
      outcome: string | null
      lastCheck: number | null
      nextCheck: number | null
    } = {
      mode: 'notify',
      minutes: 5,
      dailyLimit: 3,
      outcome: 'Checked',
      lastCheck: 1000,
      nextCheck: 2000,
    }

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json(currentWatch))),
    )

    const { container } = render(<TicketWatch ticketId="t1" realtime={realtime} />)
    await screen.findByText('Jira watcher · notify')

    const details = container.querySelector('details')
    const summary = container.querySelector('summary')
    expect(details).not.toBeNull()
    expect(summary).not.toBeNull()
    expect(details).not.toHaveAttribute('open')
    expect(summary).not.toHaveTextContent('Reconnect required')

    currentWatch = { ...currentWatch, outcome: 'Reconnect required', lastCheck: null }
    emit(jiraEvent('reconnectRequired'))

    await waitFor(() => expect(summary).toHaveTextContent('Reconnect required'))
    expect(details).not.toHaveAttribute('open')
    const badge = within(summary!).getByRole('alert')
    expect(badge).toHaveTextContent('Reconnect required')
    expect(badge.className).toContain('text-warning')
    expect(badge.querySelector('svg[aria-hidden="true"]')).not.toBeNull()

    currentWatch = { ...currentWatch, outcome: null, lastCheck: null }
    emit(jiraEvent('connected'))

    await waitFor(() => expect(summary).not.toHaveTextContent('Reconnect required'))
    expect(within(summary!).queryByRole('alert')).not.toBeInTheDocument()
  })
})
