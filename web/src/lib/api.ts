// Same-origin JSON client. Mutations carry the per-session CSRF token (D12, defense in depth).
let csrfToken: string | null = null

export function setCsrfToken(token: string | null) {
  csrfToken = token
}

export class ApiError extends Error {
  readonly status: number
  /** Stable machine code from the server (e.g. "dirty", "push_rejected"), when provided. */
  readonly code: string | null
  /** Extra diagnostic text (e.g. pre-commit hook output), when provided. */
  readonly detail: string | null

  constructor(status: number, message: string, code: string | null = null, detail: string | null = null) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.code = code
    this.detail = detail
  }
}

export function apiErrorMessage(error: unknown, fallback: string): string {
  return error instanceof ApiError ? error.message : fallback
}

export function isReauthError(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'reauth_required'
}

export async function api<T>(path: string, init: { method?: string; body?: unknown; signal?: AbortSignal } = {}): Promise<T> {
  const method = (init.method ?? 'GET').toUpperCase()
  const headers: Record<string, string> = { Accept: 'application/json' }
  if (init.body !== undefined) headers['Content-Type'] = 'application/json'
  if (method !== 'GET' && method !== 'HEAD' && csrfToken) headers['X-CSRF-Token'] = csrfToken

  const res = await fetch(path, {
    method,
    headers,
    credentials: 'same-origin',
    body: init.body === undefined ? undefined : JSON.stringify(init.body),
    signal: init.signal,
  })
  if (!res.ok) {
    let message = res.statusText
    let code: string | null = null
    let detail: string | null = null

    try {
      const data = (await res.json()) as { error?: string; code?: string; detail?: string | null }

      if (data.error) {
        message = data.error
      }

      code = data.code ?? null
      detail = data.detail ?? null
    } catch {
      // Non-JSON error body: keep the status text.
    }

    throw new ApiError(res.status, message, code, detail)
  }
  if (res.status === 204) return undefined as T
  return (await res.json()) as T
}
