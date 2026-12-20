import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { EmbeddingSettings } from './EmbeddingSettings'

afterEach(() => vi.unstubAllGlobals())

describe('EmbeddingSettings', () => {
  it('renders an icon alongside the saved status message', async () => {
    const profile = { provider: 'none', endpoint: null, model: '' }
    const refresh = vi.fn()
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: string, init?: RequestInit) => {
        if (init?.method === 'PUT') {
          return Response.json(profile)
        }

        return Response.json(profile)
      }),
    )

    render(<EmbeddingSettings path="/api/projects/p1/memory" refresh={refresh} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Save settings' }))

    const status = await screen.findByRole('status')
    expect(status).toHaveTextContent('Saved. Text search remains available if embeddings fail.')
    const icon = status.querySelector('svg[aria-hidden="true"]')
    expect(icon).not.toBeNull()
    expect(refresh).toHaveBeenCalledOnce()
  })

  it('renders an alert with an icon when saving fails', async () => {
    const profile = { provider: 'none', endpoint: null, model: '' }
    vi.stubGlobal(
      'fetch',
      vi.fn(async (_url: string, init?: RequestInit) => {
        if (init?.method === 'PUT') {
          return Response.json({ error: 'Invalid embedding endpoint.' }, { status: 400 })
        }

        return Response.json(profile)
      }),
    )

    render(<EmbeddingSettings path="/api/projects/p1/memory" refresh={vi.fn()} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Save settings' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Invalid embedding endpoint.')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()
  })
})
