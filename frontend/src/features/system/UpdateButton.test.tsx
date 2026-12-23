import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { HubConnectionState } from '@microsoft/signalr'
import { SignInRequired } from '../../app/SignInRequired'
import { Realtime, RealtimeContext, type EventEnvelope } from '../../lib/realtime'
import type { AppUpdateStatus } from './updateApi'
import { UpdateButton } from './UpdateButton'
import { resetAppUpdateStoreForTests, useRestartingUpdateVersion } from './useAppUpdate'

function makeStatus(over: Partial<AppUpdateStatus> = {}): AppUpdateStatus {
  return {
    state: 'idle',
    currentVersion: '0.8.1',
    latestVersion: null,
    updateAvailable: false,
    canApply: true,
    releaseUrl: null,
    downloadedBytes: 0,
    totalBytes: null,
    progressPercent: null,
    checkedAt: null,
    error: null,
    ...over,
  }
}

function createFakeRealtime() {
  let eventsHandler: ((batch: EventEnvelope[]) => void) | null = null
  const fakeConnection = {
    state: HubConnectionState.Connected,
    on: vi.fn((event: string, cb: (batch: EventEnvelope[]) => void) => {
      if (event === 'events') {
        eventsHandler = cb
      }
    }),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: vi.fn(async () => undefined),
    stop: vi.fn(async () => undefined),
    invoke: vi.fn(() => Promise.resolve()),
  }

  const realtime = new Realtime('http://127.0.0.1/hubs/app', fakeConnection as never)
  const subscribeSpy = vi.spyOn(realtime, 'subscribe')

  const emit = (batch: EventEnvelope[]) => {
    act(() => {
      eventsHandler?.(batch)
    })
  }

  return { realtime, emit, subscribeSpy }
}

async function flushPromises(): Promise<void> {
  await act(async () => {
    await Promise.resolve()
    await Promise.resolve()
    await Promise.resolve()
    await Promise.resolve()
  })
}

function RestartVersionProbe() {
  const version = useRestartingUpdateVersion()
  return version ? <SignInRequired updatedToVersion={version} /> : <div data-testid="no-restart">running</div>
}

describe('UpdateButton', () => {
  beforeEach(() => {
    resetAppUpdateStoreForTests()
  })

  afterEach(() => {
    cleanup()
    resetAppUpdateStoreForTests()
    vi.useRealTimers()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders compact check button in both topbar and navbar variants without double-fetching or double-subscribing', async () => {
    const fetchMock = vi.fn(() => Promise.resolve(Response.json(makeStatus({ state: 'upToDate' }))))
    vi.stubGlobal('fetch', fetchMock)
    const { realtime, subscribeSpy } = createFakeRealtime()

    render(
      <RealtimeContext.Provider value={realtime}>
        <div>
          <div data-testid="slot-topbar">
            <UpdateButton variant="topbar" />
          </div>
          <div data-testid="slot-navbar">
            <UpdateButton variant="navbar" />
          </div>
        </div>
      </RealtimeContext.Provider>,
    )

    const buttons = screen.getAllByTestId('app-update-button')
    expect(buttons).toHaveLength(2)
    expect(buttons[0]).toHaveAttribute('aria-label', 'Check for updates')
    expect(buttons[0]).toHaveClass('h-9', 'w-9', 'md:w-auto')
    expect(buttons[0]).toHaveTextContent('Check for updates')
    expect(buttons[1]).toHaveAttribute('aria-label', 'Check for updates')
    expect(buttons[1]).toHaveClass('size-7', 'rounded-md')

    await waitFor(() => {
      expect(buttons[0]).toHaveAttribute('title', 'Up to date (v0.8.1)')
      expect(buttons[1]).toHaveAttribute('title', 'Up to date (v0.8.1)')
    })

    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(fetchMock).toHaveBeenCalledWith('/api/system/update', expect.objectContaining({ method: 'GET' }))
    expect(subscribeSpy).toHaveBeenCalledTimes(1)
  })

  it('shows Soft Indigo Update pill when initial status reports updateAvailable and immediately calls apply on click', async () => {
    const availableStatus = makeStatus({
      state: 'available',
      latestVersion: '0.8.2',
      updateAvailable: true,
      canApply: true,
      releaseUrl: 'https://github.com/example/kanbanshift/releases/tag/v0.8.2',
    })
    const downloadingStatus = makeStatus({
      state: 'downloading',
      latestVersion: '0.8.2',
      updateAvailable: true,
      canApply: true,
      progressPercent: 15,
    })

    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push(`${method} ${url}`)

        if (method === 'GET' && url === '/api/system/update') {
          return Promise.resolve(Response.json(availableStatus))
        }

        if (method === 'POST' && url === '/api/system/update/apply') {
          return Promise.resolve(Response.json(downloadingStatus))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<UpdateButton variant="topbar" />)

    const button = await screen.findByRole('button', { name: 'Update to v0.8.2 and restart' })
    expect(button).toHaveTextContent('Update')
    expect(button).toHaveAttribute('title', 'Update to v0.8.2 and restart')
    expect(button.className).toContain('bg-primary/10')
    expect(button.className).toContain('text-primary')

    fireEvent.click(button)

    await waitFor(() => {
      expect(screen.getByTestId('app-update-button')).toHaveTextContent('15%')
    })

    expect(calls).toEqual(['GET /api/system/update', 'POST /api/system/update/apply'])
  })

  it('chains one-click refresh into POST /api/system/update/apply when a new release is found on click', async () => {
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push(`${method} ${url}`)

        if (method === 'GET' && url === '/api/system/update') {
          return Promise.resolve(Response.json(makeStatus({ state: 'idle' })))
        }

        if (method === 'GET' && url === '/api/system/update?refresh=1') {
          return Promise.resolve(
            Response.json(
              makeStatus({
                state: 'available',
                latestVersion: '0.8.2',
                updateAvailable: true,
                canApply: true,
              }),
            ),
          )
        }

        if (method === 'POST' && url === '/api/system/update/apply') {
          return Promise.resolve(
            Response.json(
              makeStatus({
                state: 'downloading',
                latestVersion: '0.8.2',
                updateAvailable: true,
                canApply: true,
                progressPercent: 0,
              }),
            ),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<UpdateButton variant="navbar" />)

    const button = screen.getByTestId('app-update-button')
    await waitFor(() => expect(calls).toEqual(['GET /api/system/update']))

    fireEvent.click(button)

    await waitFor(() => {
      expect(screen.getByTestId('app-update-button')).toHaveTextContent('0%')
    })

    expect(calls).toEqual([
      'GET /api/system/update',
      'GET /api/system/update?refresh=1',
      'POST /api/system/update/apply',
    ])
  })

  it('shows calm Up to date popover on refresh when already current, dismisses on Esc and auto-clears after 3.5s', async () => {
    vi.useFakeTimers()
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url === '/api/system/update' || url === '/api/system/update?refresh=1') {
          return Promise.resolve(Response.json(makeStatus({ state: 'upToDate', currentVersion: '0.8.1' })))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<UpdateButton variant="topbar" />)
    await flushPromises()

    const button = screen.getByTestId('app-update-button')
    fireEvent.click(button)
    await flushPromises()

    const popover = screen.getByTestId('app-update-popover')
    expect(popover).toHaveAttribute('role', 'status')
    expect(popover).toHaveTextContent('Up to date (v0.8.1)')

    // Auto-clears after 3.5s.
    await act(async () => {
      vi.advanceTimersByTime(3500)
    })
    expect(screen.queryByTestId('app-update-popover')).not.toBeInTheDocument()

    // Re-open and dismiss with Escape.
    fireEvent.click(button)
    await flushPromises()
    expect(screen.getByTestId('app-update-popover')).toBeInTheDocument()

    fireEvent.keyDown(window, { key: 'Escape' })
    expect(screen.queryByTestId('app-update-popover')).not.toBeInTheDocument()
    expect(button).toHaveFocus()
  })

  it('shows manual update guidance popover when an update is available but canApply is false', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url === '/api/system/update') {
          return Promise.resolve(Response.json(makeStatus({ state: 'idle' })))
        }

        if (url === '/api/system/update?refresh=1') {
          return Promise.resolve(
            Response.json(
              makeStatus({
                state: 'available',
                latestVersion: '0.8.2',
                updateAvailable: true,
                canApply: false,
                releaseUrl: 'https://github.com/example/kanbanshift/releases/tag/v0.8.2',
              }),
            ),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<UpdateButton variant="topbar" />)
    await flushPromises()
    fireEvent.click(screen.getByTestId('app-update-button'))

    const popover = await screen.findByTestId('app-update-popover')
    expect(popover).toHaveTextContent('v0.8.2 available — run packaged kanban-shift.exe to auto-update')

    // Closes on X dismiss button, and re-opening closes on outside mousedown.
    fireEvent.click(screen.getByRole('button', { name: 'Dismiss update notice' }))
    expect(screen.queryByTestId('app-update-popover')).not.toBeInTheDocument()

    fireEvent.click(screen.getByTestId('app-update-button'))
    expect(await screen.findByTestId('app-update-popover')).toBeInTheDocument()
    fireEvent.mouseDown(document.body)
    expect(screen.queryByTestId('app-update-popover')).not.toBeInTheDocument()
  })

  it('streams live AppUpdateChanged SignalR events and sets restartingToVersion for SignInRequired handoff', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(Response.json(makeStatus({ state: 'idle' })))))
    const { realtime, emit } = createFakeRealtime()

    render(
      <RealtimeContext.Provider value={realtime}>
        <UpdateButton variant="topbar" />
        <RestartVersionProbe />
      </RealtimeContext.Provider>,
    )
    await flushPromises()

    const button = screen.getByTestId('app-update-button')
    expect(screen.getByTestId('no-restart')).toBeInTheDocument()

    emit([
      {
        id: 'evt-upd-1',
        type: 'AppUpdateChanged',
        at: Date.now(),
        payload: makeStatus({
          state: 'downloading',
          latestVersion: '0.8.2',
          updateAvailable: true,
          canApply: true,
          downloadedBytes: 4200,
          totalBytes: 10000,
          progressPercent: 42,
        }),
      },
    ])
    expect(button).toHaveTextContent('42%')
    expect(button).toBeDisabled()

    emit([
      {
        id: 'evt-upd-2',
        type: 'AppUpdateChanged',
        at: Date.now(),
        payload: makeStatus({
          state: 'verifying',
          latestVersion: '0.8.2',
          updateAvailable: true,
          canApply: true,
          progressPercent: 100,
        }),
      },
    ])
    expect(button).toHaveTextContent('Verifying…')

    emit([
      {
        id: 'evt-upd-3',
        type: 'AppUpdateChanged',
        at: Date.now(),
        payload: makeStatus({
          state: 'restarting',
          latestVersion: '0.8.2',
          updateAvailable: true,
          canApply: true,
          progressPercent: 100,
        }),
      },
    ])
    expect(button).toHaveTextContent('Restarting…')

    expect(
      screen.getByText(
        'Updated to v0.8.2 — KanbanShift restarted and opened a fresh signed-in tab. You can close this tab.',
      ),
    ).toBeInTheDocument()
  })

  it('shows error popover with working Retry button on download/apply failure', async () => {
    let applyAttempts = 0
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'GET' && url === '/api/system/update') {
          return Promise.resolve(
            Response.json(
              makeStatus({
                state: 'available',
                latestVersion: '0.8.2',
                updateAvailable: true,
                canApply: true,
              }),
            ),
          )
        }

        if (method === 'POST' && url === '/api/system/update/apply') {
          applyAttempts += 1

          if (applyAttempts === 1) {
            return Promise.resolve(Response.json({ error: 'SHA-256 verification failed.' }, { status: 500 }))
          }

          return Promise.resolve(
            Response.json(
              makeStatus({
                state: 'downloading',
                latestVersion: '0.8.2',
                updateAvailable: true,
                canApply: true,
                progressPercent: 25,
              }),
            ),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<UpdateButton variant="topbar" />)

    const button = await screen.findByRole('button', { name: 'Update to v0.8.2 and restart' })
    fireEvent.click(button)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('SHA-256 verification failed.')

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))

    await waitFor(() => {
      expect(screen.getByTestId('app-update-button')).toHaveTextContent('25%')
    })
    expect(screen.queryByRole('alert')).not.toBeInTheDocument()
    expect(applyAttempts).toBe(2)
  })

  it('polls every 600ms only during active states and never polls while idle', async () => {
    vi.useFakeTimers()
    let fetchCount = 0
    let currentResponse = makeStatus({ state: 'idle' })

    vi.stubGlobal(
      'fetch',
      vi.fn(() => {
        fetchCount += 1
        return Promise.resolve(Response.json(currentResponse))
      }),
    )

    const { realtime, emit } = createFakeRealtime()
    render(<UpdateButton variant="topbar" realtime={realtime} />)

    await flushPromises()
    expect(fetchCount).toBe(1)

    // Advance 3 seconds while idle -> zero polling!
    await act(async () => {
      vi.advanceTimersByTime(3000)
    })
    await flushPromises()
    expect(fetchCount).toBe(1)

    // Enter downloading -> polling starts at 600ms.
    currentResponse = makeStatus({
      state: 'downloading',
      latestVersion: '0.8.2',
      updateAvailable: true,
      canApply: true,
      progressPercent: 60,
    })
    emit([
      {
        id: 'evt-poll-1',
        type: 'AppUpdateChanged',
        at: Date.now(),
        payload: makeStatus({
          state: 'downloading',
          latestVersion: '0.8.2',
          updateAvailable: true,
          canApply: true,
          progressPercent: 30,
        }),
      },
    ])

    await act(async () => {
      vi.advanceTimersByTime(600)
    })
    await flushPromises()
    expect(fetchCount).toBe(2)
    expect(screen.getByTestId('app-update-button')).toHaveTextContent('60%')

    // Transition to error -> polling stops immediately.
    emit([
      {
        id: 'evt-poll-2',
        type: 'AppUpdateChanged',
        at: Date.now(),
        payload: makeStatus({
          state: 'error',
          latestVersion: '0.8.2',
          updateAvailable: true,
          canApply: true,
          error: 'Download interrupted.',
        }),
      },
    ])

    const countAfterError = fetchCount
    await act(async () => {
      vi.advanceTimersByTime(3000)
    })
    await flushPromises()
    expect(fetchCount).toBe(countAfterError)
    expect(screen.getByRole('alert')).toHaveTextContent('Download interrupted.')
  })

  it('renders SignInRequired default card when updatedToVersion is null and calm updated card when provided', () => {
    const { rerender } = render(<SignInRequired />)
    expect(screen.getByText('Sign-in required')).toBeInTheDocument()

    rerender(<SignInRequired updatedToVersion="0.8.2" />)
    expect(screen.queryByText('Sign-in required')).not.toBeInTheDocument()
    expect(
      screen.getByText(
        'Updated to v0.8.2 — KanbanShift restarted and opened a fresh signed-in tab. You can close this tab.',
      ),
    ).toBeInTheDocument()
  })
})
