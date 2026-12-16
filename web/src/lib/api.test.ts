import { afterEach, describe, expect, it, vi } from 'vitest'
import { api, ApiError, setCsrfToken } from './api'
import { bootstrapAuth } from './auth'

function mockFetch(...responses: Response[]) {
  const fn = vi.fn<typeof fetch>()
  for (const r of responses) fn.mockResolvedValueOnce(r)
  vi.stubGlobal('fetch', fn)
  return fn
}
const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })
const headersOf = (fn: ReturnType<typeof mockFetch>, call = 0) => (fn.mock.calls[call]?.[1]?.headers ?? {}) as Record<string, string>

afterEach(() => {
  vi.unstubAllGlobals()
  setCsrfToken(null)
  window.history.replaceState(null, '', '/')
})

describe('api', () => {
  it('sends the CSRF token on mutations only', async () => {
    setCsrfToken('csrf-1')
    const fn = mockFetch(json({ ok: 1 }), json({ ok: 2 }))
    await api('/api/x')
    await api('/api/x', { method: 'POST', body: {} })
    expect(headersOf(fn, 0)['X-CSRF-Token']).toBeUndefined()
    expect(headersOf(fn, 1)['X-CSRF-Token']).toBe('csrf-1')
    expect(fn.mock.calls[1]?.[1]?.credentials).toBe('same-origin')
  })

  it('surfaces the server error message', async () => {
    mockFetch(json({ error: 'nope' }, 403))
    await expect(api('/api/x')).rejects.toEqual(new ApiError(403, 'nope'))
  })
})

describe('bootstrapAuth', () => {
  it('removes the token from the address bar before exchanging it', async () => {
    window.history.replaceState(null, '', '/auth#t=secret-token')
    const fn = mockFetch(json({ csrfToken: 'c' }))
    fn.mockImplementationOnce(async () => {
      expect(window.location.hash).toBe('')
      expect(window.location.pathname).toBe('/')
      return json({ csrfToken: 'c' })
    })
    vi.stubGlobal('fetch', fn)
    const state = await bootstrapAuth(window.location)
    expect(state).toBe('authenticated')
    expect(fn.mock.calls[0]?.[0]).toBe('/api/auth/exchange')
    expect(JSON.parse(String(fn.mock.calls[0]?.[1]?.body))).toEqual({ token: 'secret-token' })
    expect(window.location.href).not.toContain('secret-token')
  })

  it('falls back to the existing session when the token is rejected', async () => {
    window.history.replaceState(null, '', '/auth#t=used')
    const fn = vi.fn<typeof fetch>()
    fn.mockResolvedValueOnce(json({ error: 'invalid or expired token' }, 401))
    fn.mockResolvedValueOnce(json({ authenticated: false }))
    vi.stubGlobal('fetch', fn)
    expect(await bootstrapAuth(window.location)).toBe('unauthenticated')
    expect(fn.mock.calls[1]?.[0]).toBe('/api/auth/session')
  })

  it('deduplicates concurrent bootstrapAuth calls during StrictMode double-mount (R2-21)', async () => {
    window.history.replaceState(null, '', '/auth#t=strict-token')
    let resolveExchange: ((res: Response) => void) | null = null
    const fn = vi.fn<typeof fetch>().mockImplementationOnce(
      () =>
        new Promise<Response>((resolve) => {
          resolveExchange = resolve
        }),
    )
    vi.stubGlobal('fetch', fn)

    const first = bootstrapAuth(window.location)
    const second = bootstrapAuth(window.location)

    expect(window.location.pathname).toBe('/')
    expect(window.location.hash).toBe('')
    expect(fn).toHaveBeenCalledTimes(1)
    expect(fn.mock.calls[0]?.[0]).toBe('/api/auth/exchange')

    resolveExchange!(json({ csrfToken: 'csrf-strict' }))
    expect(await Promise.all([first, second])).toEqual(['authenticated', 'authenticated'])
    expect(fn).toHaveBeenCalledTimes(1)
  })
})

describe('Realtime', () => {
  it('reports unauthorized (no retry loop) when the hub rejects the session', async () => {
    const { Realtime } = await import('./realtime')
    vi.stubGlobal('fetch', vi.fn<typeof fetch>().mockResolvedValue(json({ error: 'not authenticated' }, 401)))
    const rt = new Realtime('http://127.0.0.1/hubs/app')
    const seen: string[] = []
    rt.onStatus((s) => seen.push(s))
    await rt.start()
    expect(rt.status).toBe('unauthorized')
    expect(seen).toEqual(['connecting', 'unauthorized'])
  })

  it('reference-counts subscribeProject so unmounting one listener keeps the project subscribed', async () => {
    const { Realtime } = await import('./realtime')
    const rt = new Realtime('http://127.0.0.1/hubs/app')
    const invoke = vi.fn(() => Promise.resolve())
    Object.defineProperty(rt, 'connection', {
      value: { state: 'Connected', invoke },
      configurable: true,
    })

    const leaveA = rt.subscribeProject('p1')
    const leaveB = rt.subscribeProject('p1')
    expect(invoke).toHaveBeenCalledTimes(1)
    expect(invoke).toHaveBeenLastCalledWith('SubscribeProject', 'p1')

    leaveA()
    expect(invoke).toHaveBeenCalledTimes(1)

    leaveB()
    expect(invoke).toHaveBeenCalledTimes(2)
    expect(invoke).toHaveBeenLastCalledWith('UnsubscribeProject', 'p1')
  })

  it('notifies onReconnected listeners only after resubscribing active groups (F-21)', async () => {
    const { HubConnectionState } = await import('@microsoft/signalr')
    const { Realtime } = await import('./realtime')

    const callOrder: string[] = []
    let resolveSub: (() => void) | null = null
    let reconnectedHandler: (() => void) | null = null
    let closeHandler: (() => void) | null = null
    const fakeConnection = {
      state: HubConnectionState.Disconnected,
      on: vi.fn(),
      onreconnecting: vi.fn(),
      onreconnected: vi.fn((cb: () => void) => {
        reconnectedHandler = cb
      }),
      onclose: vi.fn((cb: () => void) => {
        closeHandler = cb
      }),
      start: vi.fn(async () => {
        fakeConnection.state = HubConnectionState.Connected
      }),
      stop: vi.fn(async () => {
        fakeConnection.state = HubConnectionState.Disconnected
      }),
      invoke: vi.fn((method: string, id: string) => {
        callOrder.push(`invoke:${method}:${id}`)
        if (resolveSub === null && callOrder.length >= 2) {
          return new Promise<void>((resolve) => {
            resolveSub = resolve
          })
        }

        return Promise.resolve()
      }),
    }

    const rt = new Realtime('http://127.0.0.1/hubs/app', fakeConnection as never)
    const reconnected = vi.fn(() => {
      callOrder.push('reconnected')
    })
    rt.onReconnected(reconnected)

    // Initial connect subscribes without firing onReconnected.
    rt.subscribeProject('p1')
    await rt.start()
    expect(reconnected).not.toHaveBeenCalled()

    // Automatic SignalR reconnect must finish resubscribing before firing onReconnected.
    reconnectedHandler!()
    await Promise.resolve()
    expect(reconnected).not.toHaveBeenCalled()

    resolveSub!()
    await new Promise((resolve) => setTimeout(resolve, 0))
    expect(reconnected).toHaveBeenCalledTimes(1)
    expect(callOrder).toEqual(['invoke:SubscribeProject:p1', 'invoke:SubscribeProject:p1', 'reconnected'])

    // Full disconnect + retry start also notifies onReconnected after resubscribing.
    fakeConnection.state = HubConnectionState.Disconnected
    closeHandler!()
    await rt.stop()
    await rt.start()
    expect(reconnected).toHaveBeenCalledTimes(2)
  })
})
