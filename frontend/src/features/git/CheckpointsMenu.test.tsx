import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { CheckpointsMenu } from './CheckpointsMenu'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('CheckpointsMenu', () => {
  it('lists checkpoints, saves a new one, and restores with confirmation', async () => {
    const onRestored = vi.fn()
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init) => {
      const url = String(input)
      if (url.endsWith('/restore')) {
        return jsonResponse({ savedAs: 'cp-backup' })
      }
      if (init?.method === 'POST') {
        return jsonResponse({
          id: 'cp-2',
          createdAt: 2,
          reason: 'manual',
          label: 'Manual snapshot',
          files: 1,
          additions: 5,
          deletions: 0,
        })
      }
      return jsonResponse({
        checkpoints: [
          {
            id: 'cp-1',
            createdAt: 1,
            reason: 'takeover',
            label: 'Before takeover',
            files: 2,
            additions: 10,
            deletions: 3,
          },
        ],
      })
    })

    render(<CheckpointsMenu ticketId="t1" onRestored={onRestored} />)
    fireEvent.click(screen.getByRole('button', { name: 'Checkpoints' }))

    expect(await screen.findByText('Before takeover')).toBeVisible()
    expect(screen.getByText('Takeover')).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Save' }))
    expect(await screen.findByText('Checkpoint saved.')).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Restore' }))
    expect(await screen.findByText('Restore checkpoint?')).toBeVisible()

    const confirmButtons = screen.getAllByRole('button', { name: 'Restore' })
    fireEvent.click(confirmButtons[confirmButtons.length - 1]!)
    await waitFor(() => expect(onRestored).toHaveBeenCalledWith('cp-backup'))
    expect(await screen.findByText(/cp-backup/)).toBeVisible()
  })
})
