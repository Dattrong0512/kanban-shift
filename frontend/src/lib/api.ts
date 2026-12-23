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
  /** Parsed JSON error payload when returned by the server (e.g. activeTerminalId on 409). */
  readonly data: Record<string, unknown> | null

  constructor(
    status: number,
    message: string,
    code: string | null = null,
    detail: string | null = null,
    data: Record<string, unknown> | null = null,
  ) {
    super(message)
    this.name = 'ApiError'
    this.status = status
    this.code = code
    this.detail = detail
    this.data = data
  }
}

export function apiErrorMessage(error: unknown, fallback: string): string {
  return error instanceof ApiError ? error.message : fallback
}

export function isReauthError(error: unknown): boolean {
  return error instanceof ApiError && error.code === 'reauth_required'
}

interface ApiInit {
  method?: string
  body?: unknown
  signal?: AbortSignal
  /** For small saves the screen shows before they finish: a page reload does not cancel them. */
  keepalive?: boolean
}

export async function api<T>(path: string, init: ApiInit = {}): Promise<T> {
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
    keepalive: init.keepalive,
  })
  if (!res.ok) {
    let message = res.statusText
    let code: string | null = null
    let detail: string | null = null
    let payload: Record<string, unknown> | null = null

    try {
      const parsed = (await res.json()) as unknown

      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
        const data = parsed as Record<string, unknown>

        if (typeof data.error === 'string' && data.error.length > 0) {
          message = data.error
        }

        code = typeof data.code === 'string' ? data.code : null
        detail = typeof data.detail === 'string' ? data.detail : null

        const hasExtraFields = Object.keys(data).some((key) => key !== 'error' && key !== 'code' && key !== 'detail')

        if (hasExtraFields) {
          payload = data
        }
      }
    } catch {
      // Non-JSON error body: keep the status text.
    }

    throw new ApiError(res.status, message, code, detail, payload)
  }
  if (res.status === 204) return undefined as T
  return (await res.json()) as T
}
