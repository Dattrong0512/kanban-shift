import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, expect, it, vi } from 'vitest'
import { UsageTurnsTable } from './UsageTurnsTable'
import type { UsageTurnRow } from './usageApi'

afterEach(() => vi.unstubAllGlobals())

it('loads the next page of matching errors and returns to the first page', async () => {
  const errorTurn: UsageTurnRow = {
    id: 'first', atMs: 10, provider: 'codex', model: 'first-model', status: 'error',
    inputTokens: 1, outputTokens: 2, totalTokens: 3,
    projectId: null, ticketId: null, errorCode: null, cacheHitPercent: null, costUsd: null, durationMs: null, ttftMs: null,
  }
  const request = vi.fn<typeof fetch>()
    .mockResolvedValueOnce(Response.json([{ ...errorTurn, id: 'next', model: 'next-model' }]))
  vi.stubGlobal('fetch', request)
  render(<UsageTurnsTable mode="errors" rows={[errorTurn]} paging={{ start: 10, end: 20, total: 51, provider: 'codex', projectId: 'project' }} />)

  expect(screen.getByText('Page 1 of 2')).toBeVisible()
  fireEvent.click(screen.getByRole('button', { name: 'Next' }))
  expect(await screen.findByText(/next-model/)).toBeVisible()
  expect(request).toHaveBeenCalledWith('/api/usage/turns?projectId=project&provider=codex&start=10&end=20&offset=50&errors=true',
    expect.objectContaining({ method: 'GET' }))
  fireEvent.click(screen.getByRole('button', { name: 'Previous' }))
  expect(screen.getByText(/first-model/)).toBeVisible()
})
