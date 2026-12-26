import type { DesktopNote } from './contract'

const MAX_TITLE = 200
const MAX_BODY = 1000
const TICKET_ID = /^[A-Za-z0-9_-]{1,64}$/

// The page is checked again here. Null when it sent something else than a note.
export function readNote(value: unknown): DesktopNote | null {
  if (typeof value !== 'object' || value === null) {
    return null
  }

  const { title, body, ticketId } = value as Record<string, unknown>
  if (typeof title !== 'string' || title.trim() === '' || typeof body !== 'string') {
    return null
  }

  if (ticketId !== undefined && (typeof ticketId !== 'string' || !TICKET_ID.test(ticketId))) {
    return null
  }

  return { title: title.slice(0, MAX_TITLE), body: body.slice(0, MAX_BODY), ticketId }
}
