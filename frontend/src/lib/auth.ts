import { api, setCsrfToken } from './api'

export type AuthState = 'authenticated' | 'unauthenticated'

let inFlight: Promise<AuthState> | null = null

async function runBootstrapAuth(loc: Pick<Location, 'pathname' | 'hash'>): Promise<AuthState> {
  if (loc.pathname === '/auth') {
    const token = new URLSearchParams(loc.hash.replace(/^#/, '')).get('t')
    window.history.replaceState(null, '', '/')

    if (token) {
      try {
        const { csrfToken } = await api<{ csrfToken: string }>('/api/auth/exchange', { method: 'POST', body: { token } })
        setCsrfToken(csrfToken)
        return 'authenticated'
      } catch {
        // Expired/used token: fall through — an existing session cookie may still be valid.
      }
    }
  }

  const session = await api<{ authenticated: boolean; csrfToken?: string }>('/api/auth/session')
  setCsrfToken(session.csrfToken ?? null)
  return session.authenticated ? 'authenticated' : 'unauthenticated'
}

/**
 * D12 sign-in: kanban-shift.exe opens `/auth#t=<bootstrap token>`. The token lives only in the fragment
 * (never sent to the server in a URL), is removed from the address bar before anything else,
 * then exchanged once for an HttpOnly session cookie + CSRF token.
 * Concurrent calls (e.g. React StrictMode double-mount) share the in-flight promise.
 */
export function bootstrapAuth(loc: Pick<Location, 'pathname' | 'hash'> = window.location): Promise<AuthState> {
  if (inFlight !== null) {
    return inFlight
  }

  let current: Promise<AuthState> | null = null
  current = (async () => {
    try {
      return await runBootstrapAuth(loc)
    } finally {
      if (inFlight === current) {
        inFlight = null
      }
    }
  })()

  inFlight = current
  return current
}

export async function logout() {
  await api('/api/auth/logout', { method: 'POST' })
  setCsrfToken(null)
}
