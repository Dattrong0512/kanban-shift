import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { ConcurrencyLimitsCard } from './ConcurrencyLimitsCard'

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

afterEach(() => vi.unstubAllGlobals())

describe('ConcurrencyLimitsCard', () => {
  it('loads defaults, validates per-subscription 1..5 and agents-at-once 1..16, saves, and reloads', async () => {
    let stored = { maxConcurrentAgents: 3, maxPerSubscription: 3, updatedAt: null as number | null }
    const puts: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/settings/concurrency' && (!init?.method || init.method === 'GET')) {
          return Promise.resolve(json(stored))
        }

        if (url === '/api/settings/concurrency' && init?.method === 'PUT') {
          const parsed = JSON.parse(init.body as string) as { maxConcurrentAgents: number; maxPerSubscription: number }
          puts.push(parsed)
          stored = { ...parsed, updatedAt: 1_765_800_000_000 }
          return Promise.resolve(json(stored))
        }

        return Promise.resolve(json({}))
      }),
    )

    const { unmount } = render(<ConcurrencyLimitsCard />)

    const agentsInput = (await screen.findByLabelText('Agents at once')) as HTMLInputElement
    const subInput = screen.getByLabelText('Per subscription') as HTMLInputElement

    await waitFor(() => {
      expect(agentsInput.disabled).toBe(false)
    })

    expect(agentsInput.value).toBe('3')
    expect(subInput.value).toBe('3')

    // Invalid per subscription (> 5) shows inline error and does not PUT.
    fireEvent.change(subInput, { target: { value: '6' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save limits' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Per subscription must be between 1 and 5.')
    expect(subInput).toHaveAttribute('aria-invalid', 'true')
    expect(puts).toHaveLength(0)

    // Invalid per subscription (< 1) shows inline error.
    fireEvent.change(subInput, { target: { value: '0' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save limits' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Per subscription must be between 1 and 5.')
    expect(puts).toHaveLength(0)

    // Invalid agents at once (> 16) shows inline error.
    fireEvent.change(subInput, { target: { value: '4' } })
    fireEvent.change(agentsInput, { target: { value: '20' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save limits' }))

    expect(await screen.findByRole('alert')).toHaveTextContent('Agents at once must be between 1 and 16.')
    expect(puts).toHaveLength(0)

    // Valid values save and show status feedback.
    fireEvent.change(agentsInput, { target: { value: '6' } })
    fireEvent.click(screen.getByRole('button', { name: 'Save limits' }))

    expect(await screen.findByRole('status')).toHaveTextContent('Limits saved and applied immediately.')
    expect(puts).toEqual([{ maxConcurrentAgents: 6, maxPerSubscription: 4 }])

    // Unmounting and re-mounting reloads the saved values from the API.
    unmount()
    render(<ConcurrencyLimitsCard />)

    await waitFor(() => {
      expect((screen.getByLabelText('Agents at once') as HTMLInputElement).value).toBe('6')
      expect((screen.getByLabelText('Per subscription') as HTMLInputElement).value).toBe('4')
    })
  })

  it('reloads when a ConcurrencyLimitsChanged realtime event arrives and surfaces API errors', async () => {
    const { realtime, emit } = createFakeRealtime()
    let stored = { maxConcurrentAgents: 3, maxPerSubscription: 2, updatedAt: 100 }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/settings/concurrency' && init?.method === 'PUT') {
          return Promise.resolve(json({ error: 'Per subscription must be between 1 and 5.', code: 'invalid_limits' }, 400))
        }

        return Promise.resolve(json(stored))
      }),
    )

    render(<ConcurrencyLimitsCard realtime={realtime} />)

    await waitFor(() => {
      expect((screen.getByLabelText('Per subscription') as HTMLInputElement).value).toBe('2')
    })

    // Realtime change from another tab refreshes inputs.
    stored = { maxConcurrentAgents: 5, maxPerSubscription: 4, updatedAt: 200 }
    emit({ id: 'evt-1', type: 'ConcurrencyLimitsChanged', at: 200, payload: stored })

    await waitFor(() => {
      expect((screen.getByLabelText('Agents at once') as HTMLInputElement).value).toBe('5')
      expect((screen.getByLabelText('Per subscription') as HTMLInputElement).value).toBe('4')
    })

    // Server error renders inline alert.
    fireEvent.click(screen.getByRole('button', { name: 'Save limits' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Per subscription must be between 1 and 5.')
  })
})
