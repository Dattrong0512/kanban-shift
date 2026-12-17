import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { TicketChanges } from './ChangesPanel'

afterEach(() => vi.unstubAllGlobals())

it('loads status and both kinds of diff from the ticket, and never commits to the project checkout', async () => {
  const calls: string[] = []
  const root = '/api/tickets/t1/workflow'
  vi.stubGlobal('fetch', vi.fn(async (url: string) => {
    calls.push(url)
    if (url.endsWith('/status')) {
      return Response.json({ branch: 'PROJ-1', files: [{ path: 'ticket.txt', kind: 'untracked' }] })
    }
    if (url.includes('/git/diff?')) {
      return Response.json({ baseRef: 'main', files: [], untracked: ['ticket.txt'] })
    }
    if (url.endsWith('/commit')) {
      return Response.json({ sha: 'abc1234' })
    }
    return Response.json({ path: 'ticket.txt', patch: '@@ -0,0 +1 @@\n+hello', untracked: true })
  }))
  render(<TicketChanges projectId="p1" ticketId="t1" branch="PROJ-1" running={false} />)
  fireEvent.click(await screen.findByRole('button', { name: /ticket.txt/ }))
  await waitFor(() => expect(calls).toContain(root + '/diff?mode=current&path=ticket.txt'))
  fireEvent.click(screen.getByRole('radio', { name: 'Branch vs base' }))
  await screen.findByText('main')
  await waitFor(() => {
    expect(calls).toContain(root + '/git/diff?mode=base')
    expect(calls).toContain(root + '/diff?mode=base&path=ticket.txt')
  })
  fireEvent.change(screen.getByLabelText('Commit message'), { target: { value: 'Only ticket files' } })
  fireEvent.click(screen.getByRole('button', { name: /^Commit/ }))
  await waitFor(() => expect(calls).toContain(root + '/delivery/commit'))
  expect(calls.every((path) => path.startsWith(root + '/'))).toBe(true)
})
