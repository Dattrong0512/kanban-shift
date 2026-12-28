import { ApiError } from '../../lib/api'

/** The terminal that is already open for the ticket, when that is why another one could not start. */
export function extractConflictTerminalId(error: unknown): string | null {
  if (!(error instanceof ApiError) || error.code !== 'terminal_already_open') {
    return null
  }

  const id = error.data?.activeTerminalId
  return typeof id === 'string' && id.trim().length > 0 ? id.trim() : null
}
