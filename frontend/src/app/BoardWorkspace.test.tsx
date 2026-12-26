import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { useSyncTickets } from '../features/tickets/useTickets'
import { BoardWorkspace } from './BoardWorkspace'

const TICKET = {
  id: 't1',
  issueKey: 'PROJ-1',
  title: 'Sign in with email',
  type: 'Bug',
  priority: 'High',
  labels: [],
  jiraStatus: 'To Do',
  column: 'backlog',
  substate: null,
  version: 1,
  acCount: 2,
  acFound: true,
  lastActivityAt: 1,
}

function BoardHost() {
  useSyncTickets('p-load', null)
  return (
    <BoardWorkspace
      projectId="p-load"
      currentProject={null}
      mainTab="board"
      onMainTabChange={vi.fn()}
      selectedTicketId={null}
      boardError={null}
      onDismissBoardError={vi.fn()}
      panelOpen={false}
      onTogglePanel={vi.fn()}
      jiraConnected
      jiraDisconnected={false}
      onSelectTicket={vi.fn()}
      onOpenTerminal={vi.fn()}
      onMoveTicket={vi.fn()}
      onLoadFromJira={vi.fn()}
      onConnectJira={vi.fn()}
    />
  )
}

afterEach(() => {
  vi.unstubAllGlobals()
})

it('says when tickets could not be loaded and loads them again on request', async () => {
  let failing = true
  const ticketRequests = vi.fn()
  vi.stubGlobal(
    'fetch',
    vi.fn((input: RequestInfo | URL) => {
      if (String(input).endsWith('/projects/p-load/tickets')) {
        ticketRequests()
        return Promise.resolve(failing ? Response.json({ error: 'The database is busy.' }, { status: 500 }) : Response.json([TICKET]))
      }

      return Promise.resolve(Response.json([]))
    }),
  )

  render(<BoardHost />)
  expect(await screen.findByRole('alert')).toHaveTextContent('The database is busy.')

  failing = false
  fireEvent.click(screen.getByRole('button', { name: 'Try again' }))
  await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  expect(ticketRequests).toHaveBeenCalledTimes(2)
  expect(screen.getByText('Sign in with email')).toBeInTheDocument()
})
