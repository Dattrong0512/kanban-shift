import { diffLines } from '../../test/diffText'
import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { Realtime, RealtimeContext, type EventEnvelope } from '../../lib/realtime'
import { TicketChanges } from './ChangesPanel'

afterEach(() => {
  vi.unstubAllGlobals()
})

function createFakeRealtime() {
  let eventsHandler: ((batch: EventEnvelope[]) => void) | null = null
  const invokes: { method: string; args: unknown[] }[] = []
  const connection = {
    state: 'Connected',
    on: (name: string, fn: (batch: EventEnvelope[]) => void) => {
      if (name === 'events') {
        eventsHandler = fn
      }
    },
    onreconnecting: () => undefined,
    onreconnected: () => undefined,
    onclose: () => undefined,
    start: () => Promise.resolve(),
    stop: () => Promise.resolve(),
    invoke: (method: string, ...args: unknown[]) => {
      invokes.push({ method, args })
      return Promise.resolve()
    },
  }
  const rt = new Realtime('/hubs/app', connection as never)
  return {
    rt,
    invokes,
    emit: (batch: EventEnvelope[]) => {
      eventsHandler?.(batch)
    },
  }
}

it('loads status, stages files, switches diff modes, and commits staged ticket files without touching the project checkout', async () => {
  const calls: string[] = []
  const root = '/api/tickets/t1/workflow'
  let staged = false

  const ticketStatus = () => ({
    branch: 'PROJ-1',
    detached: false,
    headSha: '1111111',
    upstream: null,
    ahead: 0,
    behind: 0,
    hasCommits: true,
    hasRemote: true,
    lastFetchedAt: null,
    hasTrackedChanges: staged,
    isClean: false,
    files: [
      staged
        ? { path: 'ticket.txt', originalPath: null, indexStatus: 'A', worktreeStatus: '.', kind: 'staged' }
        : { path: 'ticket.txt', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
    ],
  })

  vi.stubGlobal(
    'fetch',
    vi.fn(async (url: string) => {
      calls.push(url)

      if (url.endsWith('/status')) {
        return Response.json(ticketStatus())
      }

      if (url.endsWith('/git/stage')) {
        staged = true
        return Response.json(ticketStatus())
      }

      if (url.includes('/git/diff?')) {
        return Response.json({ baseRef: 'main', files: [], untracked: ['ticket.txt'] })
      }

      if (url.endsWith('/commit')) {
        return Response.json({ sha: 'abc1234' })
      }

      return Response.json({ path: 'ticket.txt', patch: '@@ -0,0 +1 @@\n+hello', untracked: true })
    }),
  )

  render(<TicketChanges projectId="p1" ticketId="t1" branch="PROJ-1" running={false} />)
  fireEvent.click(await screen.findByRole('button', { name: /^ticket\.txt/ }))
  await waitFor(() => expect(calls).toContain(root + '/diff?mode=current&path=ticket.txt'))

  // Stage ticket.txt before committing.
  fireEvent.click(screen.getByLabelText('Stage ticket.txt'))
  await waitFor(() => expect(calls).toContain(root + '/git/stage'))

  // Switch to Branch vs base and verify both diff endpoints stay ticket-scoped.
  fireEvent.click(screen.getByRole('radio', { name: 'Branch vs base' }))
  await screen.findByText('main')
  await waitFor(() => {
    expect(calls).toContain(root + '/git/diff?mode=base')
    expect(calls).toContain(root + '/diff?mode=base&path=ticket.txt')
  })

  // Commit staged files.
  fireEvent.change(screen.getByLabelText('Commit message'), { target: { value: 'Only ticket files' } })
  fireEvent.click(screen.getByRole('button', { name: 'Commit 1 file' }))
  await waitFor(() => expect(calls).toContain(root + '/delivery/commit'))
  expect(calls.every((path) => path.startsWith(root + '/'))).toBe(true)
})

it('subscribes TicketChanges to realtime via context, reloads the open file on edits and filters out other files and workspaces', async () => {
  const fake = createFakeRealtime()
  let statusCalls = 0
  let diffCalls = 0
  let staged = false
  let revised = false

  const makeStatus = () => ({
    branch: 'PROJ-1',
    detached: false,
    headSha: '1111111',
    upstream: null,
    ahead: 0,
    behind: 0,
    hasCommits: true,
    hasRemote: true,
    lastFetchedAt: null,
    hasTrackedChanges: staged,
    isClean: false,
    files: [
      staged
        ? { path: 'ticket.txt', originalPath: null, indexStatus: 'A', worktreeStatus: '.', kind: 'staged' }
        : { path: 'ticket.txt', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
    ],
  })

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)

      if (url.endsWith('/status')) {
        statusCalls += 1
        return Response.json(makeStatus())
      }

      if (url.includes('/diff?')) {
        diffCalls += 1
        return Response.json({
          path: 'ticket.txt',
          oldPath: null,
          binary: false,
          tooLarge: false,
          untracked: !staged,
          lines: 2,
          patch: `@@ -0,0 +1 @@\n+${staged ? 'staged-version' : revised ? 'updated-content' : 'initial-version'}`,
        })
      }

      return Response.json({})
    }),
  )

  render(
    <RealtimeContext.Provider value={fake.rt}>
      <TicketChanges projectId="p1" ticketId="t1" branch="PROJ-1" running={false} />
    </RealtimeContext.Provider>,
  )

  // Wait for initial status + auto-selected file diff + SignalR project subscription.
  await waitFor(() => expect(diffLines().map((line) => line.text)).toEqual(['initial-version']))
  expect(fake.invokes).toContainEqual({ method: 'SubscribeProject', args: ['p1'] })
  expect(statusCalls).toBe(1)
  expect(diffCalls).toBe(1)

  // GitChanged for a different workspaceId must be ignored.
  await act(async () => {
    fake.emit([{ id: 'e1', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 't2' } }])
    await Promise.resolve()
  })
  expect(statusCalls).toBe(1)
  expect(diffCalls).toBe(1)

  // A different file with the same Git status leaves this diff alone.
  await act(async () => {
    fake.emit([{ id: 'e2', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 't1', paths: ['other.txt'] } }])
    await Promise.resolve()
  })
  await waitFor(() => expect(statusCalls).toBe(2))
  expect(diffCalls).toBe(1)

  // Editing the open file changes its diff even if its porcelain status stays the same.
  revised = true
  await act(async () => {
    fake.emit([{ id: 'update', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 't1', paths: ['TICKET.txt'] } }])
    await Promise.resolve()
  })
  await waitFor(() => expect(diffLines().map((line) => line.text)).toEqual(['updated-content']))
  expect(diffCalls).toBe(2)

  // GitChanged for matching workspaceId with changed status signature reloads the open file diff.
  staged = true
  await act(async () => {
    fake.emit([{ id: 'e3', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 't1', paths: ['other.txt'] } }])
    await Promise.resolve()
  })
  await waitFor(() => expect(diffLines().map((line) => line.text)).toEqual(['staged-version']))
  expect(statusCalls).toBe(4)
  expect(diffCalls).toBe(3)
})

it('lazily loads and copies the PR description from ChangesPanel without fetching delivery on mount', async () => {
  const calls: string[] = []
  const writeText = vi.fn(async () => undefined)
  vi.stubGlobal('navigator', { clipboard: { writeText } })

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input)
      calls.push(url)

      if (url.endsWith('/status')) {
        return Response.json({
          branch: 'PROJ-1',
          detached: false,
          headSha: '1111111',
          upstream: null,
          ahead: 1,
          behind: 0,
          hasCommits: true,
          hasRemote: true,
          lastFetchedAt: null,
          hasTrackedChanges: false,
          isClean: true,
          files: [],
        })
      }

      if (url.endsWith('/workflow/delivery')) {
        return Response.json({
          status: 'committed',
          workspacePath: 'C:/wt/PROJ-1',
          branch: 'PROJ-1',
          files: [],
          upstream: null,
          commitsToPush: 1,
          pushCommand: 'git push',
          secretWarnings: [],
          pushProblem: null,
          stepRunning: false,
          commitMessage: 'PROJ-1: Ship change',
          prDescription: '## PROJ-1\n\nSummary of changes.',
        })
      }

      return Response.json({})
    }),
  )

  render(<TicketChanges projectId="p1" ticketId="t1" branch="PROJ-1" running={false} />)
  await waitFor(() => expect(calls).toContain('/api/tickets/t1/workflow/git/status'))
  expect(calls.some((u) => u.endsWith('/workflow/delivery'))).toBe(false)

  fireEvent.click(screen.getByRole('button', { name: 'Copy PR description' }))
  await waitFor(() => expect(writeText).toHaveBeenCalledWith('## PROJ-1\n\nSummary of changes.'))
  expect(await screen.findByText('PR description copied')).toBeInTheDocument()

  fireEvent.click(screen.getByRole('button', { name: 'Preview PR description' }))
  expect(screen.getByText(/Summary of changes\./)).toBeInTheDocument()
})
