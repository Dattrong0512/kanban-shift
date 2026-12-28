import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { JiraConnection } from './jiraApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { JiraConnectPanel } from './JiraConnectPanel'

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

const jiraEvent = (status: string): EventEnvelope => ({
  id: 'e1',
  type: 'JiraConnectionChanged',
  at: 1,
  payload: { status },
})

const disconnected: JiraConnection = {
  status: 'disconnected',
  authKind: null,
  accountEmail: null,
  cloudId: null,
  siteUrl: null,
  sites: [],
  authorizeUrl: null,
  error: null,
  lastTestedAt: null,
}

const connected: JiraConnection = {
  ...disconnected,
  status: 'connected',
  authKind: 'oauth',
  accountEmail: 'dev@example.com',
  cloudId: 'c1',
  siteUrl: 'https://acme.atlassian.net',
  sites: [
    { cloudId: 'c1', name: 'acme', url: 'https://acme.atlassian.net' },
    { cloudId: 'c2', name: 'beta', url: 'https://beta.atlassian.net' },
  ],
}

afterEach(() => vi.unstubAllGlobals())

describe('JiraConnectPanel', () => {
  it.each([
    ['browser', '/api/jira/connection/oauth'],
    ['desktop', '/api/jira/connection/oauth?returnToBrowser=false'],
  ])('starts and cancels OAuth in compact mode on %s', async (surface, oauthUrl) => {
    if (surface === 'desktop') {
      vi.stubGlobal('kanbanshiftDesktop', {})
    }
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url === oauthUrl) {
          return Promise.resolve(json({ ...disconnected, status: 'connecting', authorizeUrl: 'https://auth.atlassian.com/authorize?state=1' }))
        }

        if (url === '/api/jira/connection/cancel') {
          return Promise.resolve(json(disconnected))
        }

        return Promise.resolve(json(disconnected))
      }),
    )

    render(<JiraConnectPanel compact />)

    const region = screen.getByRole('region', { name: 'Atlassian connection' })
    expect(screen.queryByRole('heading', { name: 'Atlassian connection' })).not.toBeInTheDocument()

    const connectBtn = await within(region).findByRole('button', { name: /Connect with Atlassian/ })
    fireEvent.click(connectBtn)

    const openLink = await within(region).findByRole('link', { name: /Open sign-in page/ })
    expect(openLink).toHaveAttribute('href', 'https://auth.atlassian.com/authorize?state=1')
    expect(openLink).toHaveAttribute('rel', 'noreferrer noopener')
    expect(calls).toContain(`POST ${oauthUrl}`)

    fireEvent.click(within(region).getByRole('button', { name: 'Cancel' }))
    expect(await within(region).findByRole('button', { name: /Connect with Atlassian/ })).toBeInTheDocument()
    expect(calls).toContain('POST /api/jira/connection/cancel')
  })

  it('connects with an API token and calls onConnected and onConnectionChange once', async () => {
    const bodies: Record<string, unknown> = {}
    const onConnected = vi.fn()
    const onConnectionChange = vi.fn()
    const apiConnected: JiraConnection = {
      ...connected,
      authKind: 'apiToken',
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(init.body as string)
        }

        if (url === '/api/jira/connection/api-token') {
          return Promise.resolve(json(apiConnected))
        }

        return Promise.resolve(json(disconnected))
      }),
    )

    render(<JiraConnectPanel compact onConnected={onConnected} onConnectionChange={onConnectionChange} />)

    fireEvent.click(await screen.findByRole('button', { name: /Use an API token/ }))
    const form = screen.getByRole('form', { name: 'API token sign-in' })
    fireEvent.change(within(form).getByLabelText(/Atlassian email/), { target: { value: 'dev@example.com' } })
    fireEvent.change(within(form).getByLabelText(/API token/), { target: { value: 'secret-token' } })
    fireEvent.change(within(form).getByLabelText(/Site \(optional\)/), { target: { value: 'acme.atlassian.net' } })
    fireEvent.click(within(form).getByRole('button', { name: 'Connect' }))

    expect(await screen.findByText(/dev@example\.com/)).toBeInTheDocument()
    expect(bodies['/api/jira/connection/api-token']).toEqual({
      email: 'dev@example.com',
      token: 'secret-token',
      siteUrl: 'acme.atlassian.net',
    })
    await waitFor(() => {
      expect(onConnected).toHaveBeenCalledTimes(1)
      expect(onConnected).toHaveBeenCalledWith(apiConnected)
      expect(onConnectionChange).toHaveBeenLastCalledWith(apiConnected)
    })
  })

  it('renders reconnect-required state with pre-filled API token details and supports test/forget', async () => {
    const calls: string[] = []
    const reconnectApiToken: JiraConnection = {
      ...connected,
      status: 'reconnectRequired',
      authKind: 'apiToken',
      error: 'Atlassian rejected the API token. Reconnect Jira with a valid API token.',
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url === '/api/jira/connection' && init?.method === 'DELETE') {
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (calls.includes('DELETE /api/jira/connection')) {
          return Promise.resolve(json(disconnected))
        }

        return Promise.resolve(json(reconnectApiToken))
      }),
    )

    render(<JiraConnectPanel />)

    expect(screen.getByRole('heading', { name: 'Atlassian connection' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required')
    expect(alert).toHaveTextContent('Atlassian rejected the API token.')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()

    fireEvent.click(screen.getByRole('button', { name: /Reconnect with API token/ }))
    expect(screen.getByLabelText(/Atlassian email/)).toHaveValue('dev@example.com')
    expect(screen.getByLabelText(/Site \(optional\)/)).toHaveValue('https://acme.atlassian.net')

    fireEvent.click(screen.getByRole('button', { name: /Forget connection/ }))
    await waitFor(() => expect(screen.getByRole('button', { name: /Connect with Atlassian/ })).toBeInTheDocument())
    expect(calls).toContain('DELETE /api/jira/connection')
  })

  it('supports connected state with site picker without re-firing onConnected', async () => {
    const bodies: Record<string, unknown> = {}
    const onConnected = vi.fn()
    const onConnectionChange = vi.fn()
    const switchedSite: JiraConnection = {
      ...connected,
      cloudId: 'c2',
      siteUrl: 'https://beta.atlassian.net',
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(init.body as string)
        }

        if (url === '/api/jira/connection/site' && init?.method === 'PUT') {
          return Promise.resolve(json(switchedSite))
        }

        return Promise.resolve(json(connected))
      }),
    )

    render(<JiraConnectPanel onConnected={onConnected} onConnectionChange={onConnectionChange} />)

    const siteSelect = await screen.findByLabelText('Site')
    expect(siteSelect).toHaveValue('c1')
    await waitFor(() => {
      expect(onConnectionChange).toHaveBeenLastCalledWith(connected)
    })
    expect(onConnected).not.toHaveBeenCalled()

    fireEvent.change(siteSelect, { target: { value: 'c2' } })
    await waitFor(() => {
      expect(siteSelect).toHaveValue('c2')
      expect(onConnectionChange).toHaveBeenLastCalledWith(switchedSite)
    })
    expect(bodies['/api/jira/connection/site']).toEqual({ cloudId: 'c2' })
    expect(onConnected).not.toHaveBeenCalled()
  })

  it('updates live on realtime JiraConnectionChanged and calls onConnected once per transition', async () => {
    const { realtime, emit } = createFakeRealtime()
    const onConnected = vi.fn()
    let current: JiraConnection = {
      ...disconnected,
      status: 'connecting',
      authorizeUrl: 'https://auth.atlassian.com/authorize?state=2',
    }

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json(current))),
    )

    render(<JiraConnectPanel compact realtime={realtime} onConnected={onConnected} />)

    expect(await screen.findByText(/Waiting for you to sign in to Atlassian/)).toBeInTheDocument()
    expect(onConnected).not.toHaveBeenCalled()

    current = connected
    emit(jiraEvent('connected'))

    await waitFor(() => expect(onConnected).toHaveBeenCalledTimes(1))
    expect(onConnected).toHaveBeenCalledWith(connected)
    expect(screen.getByLabelText('Site')).toHaveValue('c1')

    // A duplicate connected realtime event must not re-fire onConnected.
    emit(jiraEvent('connected'))
    await waitFor(() => expect(onConnected).toHaveBeenCalledTimes(1))
  })

  it('reloads connection when refreshToken increments', async () => {
    let current: JiraConnection = connected
    const reconnectOauth: JiraConnection = {
      ...connected,
      status: 'reconnectRequired',
      error: 'Session expired.',
    }

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(json(current))),
    )

    const { rerender } = render(<JiraConnectPanel refreshToken={0} />)

    expect(await screen.findByLabelText('Site')).toHaveValue('c1')

    current = reconnectOauth
    rerender(<JiraConnectPanel refreshToken={1} />)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required')
    expect(alert).toHaveTextContent('Session expired.')
  })

  it('auto-refreshes Jira status when the user returns to the browser tab after OAuth', async () => {
    let current: JiraConnection = {
      ...disconnected,
      status: 'connecting',
      authorizeUrl: 'https://auth.atlassian.com/authorize?state=9',
    }
    const connectionUrls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/jira/connection') {
          connectionUrls.push(url)
        }

        return Promise.resolve(json(current))
      }),
    )

    render(<JiraConnectPanel />)
    expect(await screen.findByText(/Waiting for you to sign in to Atlassian/)).toBeInTheDocument()

    current = connected
    fireEvent(window, new Event('focus'))

    expect(await screen.findByLabelText('Site')).toHaveValue('c1')
    expect(connectionUrls).toHaveLength(2)
  })
})
