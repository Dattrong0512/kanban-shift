import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { DeadLetters } from './DeadLetters'

afterEach(() => vi.unstubAllGlobals())

it('shows a delivery error and refreshes the list after retrying', async () => {
  const request = vi.fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json([{ id: 7, type: 'WorkflowChanged', attempts: 10, error: 'Unavailable', failedAt: 1 }]))
    .mockResolvedValueOnce(new Response(null, { status: 204 }))
    .mockResolvedValueOnce(Response.json([]))
  vi.stubGlobal('fetch', request)

  render(<DeadLetters />)
  expect(await screen.findByText('Unavailable')).toBeVisible()
  fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
  expect(await screen.findByText('No failed events on this page.')).toBeVisible()
  expect(request).toHaveBeenNthCalledWith(2, '/api/system/dead-letters/7/retry', expect.objectContaining({ method: 'POST' }))
})
