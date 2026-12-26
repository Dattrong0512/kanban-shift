import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { AgentFeed } from './AgentFeed'
import { NeedsYou, useNeedsYouCount } from './NeedsYou'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

function Count() {
  return <output aria-label="Count">{useNeedsYouCount('p1')}</output>
}

describe('NeedsYou', () => {
  it('counts the items and opens ticket from list', async () => {
    const onOpenTicket = vi.fn()
    vi.spyOn(globalThis, 'fetch').mockImplementation(async () =>
      jsonResponse({
        items: [
          {
            id: 'n1',
            since: Date.now() - 120000,
            ticketId: 't-10',
            ticketKey: 'KS-10',
            kind: 'approval',
            text: 'Plan is waiting for approval.',
          },
        ],
      }),
    )

    render(
      <>
        <Count />
        <NeedsYou projectId="p1" onOpenTicket={onOpenTicket} />
      </>,
    )

    const itemBtn = await screen.findByRole('button', { name: /KS-10/ })
    expect(screen.getByLabelText('Count')).toHaveTextContent('1')
    fireEvent.click(itemBtn)
    expect(onOpenTicket).toHaveBeenCalledWith('t-10')
  })

  it('shows empty and error states', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(jsonResponse({ items: [] }))
    const { unmount } = render(<NeedsYou projectId="p1" onOpenTicket={vi.fn()} />)
    expect(await screen.findByText('Nothing is waiting for you right now.')).toBeVisible()
    unmount()

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(jsonResponse({ error: 'Offline' }, 500))
    render(<NeedsYou projectId="p2" onOpenTicket={vi.fn()} />)
    expect(await screen.findByText('Offline')).toBeVisible()
  })
})

describe('AgentFeed', () => {
  it('loads more pages with cursor and opens the ticket', async () => {
    const onOpenTicket = vi.fn()
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({
          items: [
            {
              id: 'f1',
              at: 1700000000000,
              ticketId: 't-1',
              ticketKey: 'KS-1',
              agent: { kind: 'claude', name: 'Claude' },
              kind: 'started',
              text: 'Started implementing.',
            },
          ],
          next: 'cursor-1',
        }),
      )
      .mockResolvedValueOnce(
        jsonResponse({
          items: [
            {
              id: 'f2',
              at: 1699999990000,
              ticketId: 't-2',
              ticketKey: 'KS-2',
              agent: null,
              kind: 'failed',
              text: 'Tests failed.',
            },
          ],
          next: null,
        }),
      )

    render(<AgentFeed projectId="p1" onOpenTicket={onOpenTicket} />)
    expect(await screen.findByText('Started implementing.')).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Load more' }))
    expect(await screen.findByText('Tests failed.')).toBeVisible()
    expect(fetchMock.mock.calls[1]?.[0]).toContain('before=cursor-1')
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Load more' })).toBeNull())

    fireEvent.click(screen.getByRole('button', { name: /KS-2.*Tests failed/ }))
    expect(onOpenTicket).toHaveBeenCalledWith('t-2')
  })
})
