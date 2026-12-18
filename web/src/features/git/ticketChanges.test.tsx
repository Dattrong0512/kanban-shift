import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { TicketChanges } from './ChangesPanel'

afterEach(() => {
  vi.unstubAllGlobals()
})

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
  fireEvent.click(await screen.findByRole('button', { name: /ticket\.txt/ }))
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
