import type { EventEnvelope } from '../../lib/realtime'
import { normalizeTerminalDescriptor, terminalProviderLabel, type TerminalChangedPayload } from '../../lib/terminals'
import { columnLabel, type Column } from '../../lib/workflow'

export interface ActivityEntry {
  id: string
  at: number
  ticketId: string | null
  ticketKey: string
  message: string
}

export const MAX_ACTIVITY_ENTRIES = 200

export function formatActivityTime(at: number): string {
  return new Date(at).toLocaleTimeString([], {
    hour: '2-digit',
    minute: '2-digit',
    second: '2-digit',
    hour12: false,
  })
}

function stringField(record: Record<string, unknown>, key: string): string | null {
  const value = record[key]

  if (typeof value === 'string' && value.trim().length > 0) {
    return value.trim()
  }

  return null
}

function isTerminalChangedPayload(payload: unknown): payload is TerminalChangedPayload {
  if (!payload || typeof payload !== 'object') {
    return false
  }

  const candidate = payload as Partial<TerminalChangedPayload>
  return typeof candidate.action === 'string' && !!candidate.terminal && typeof candidate.terminal.terminalId === 'string'
}

/** Converts a realtime event envelope into a concise Activity feed entry, or null for noisy/unrelated events. */
export function eventToActivity(
  envelope: EventEnvelope,
  ticketKeyById: ReadonlyMap<string, string>,
): ActivityEntry | null {
  if (envelope.type === 'TerminalChanged' && isTerminalChangedPayload(envelope.payload)) {
    const { action, summary } = envelope.payload
    const terminal = normalizeTerminalDescriptor(envelope.payload.terminal)
    const fallbackMessage = (() => {
      const provider = terminalProviderLabel(terminal.provider)

      if (action === 'started') {
        return terminal.isReadOnly ? `${provider} review terminal opened (read-only)` : `${provider} terminal started`
      }

      if (action === 'queued') {
        return terminal.waitingDetail ?? `${provider} terminal queued`
      }

      if (action === 'handed_back') {
        return `${provider} terminal handed back to workflow`
      }

      if (action === 'stopped') {
        return `${provider} terminal stopped`
      }

      if (action === 'dismissed') {
        return `${provider} terminal closed`
      }

      if (action === 'failed') {
        return terminal.errorDetail ? `${provider} terminal failed · ${terminal.errorDetail}` : `${provider} terminal failed`
      }

      return terminal.exitCode === 0
        ? `${provider} terminal exited`
        : `${provider} terminal exited (code ${terminal.exitCode ?? 'unknown'})`
    })()

    return {
      id: envelope.id,
      at: envelope.at,
      ticketId: terminal.ticketId,
      ticketKey: terminal.ticketKey || ticketKeyById.get(terminal.ticketId) || 'Project',
      message: summary && summary.trim().length > 0 ? summary.trim() : fallbackMessage,
    }
  }

  const ticketId = envelope.ticketId ?? null
  const ticketKey = (ticketId ? ticketKeyById.get(ticketId) : null) ?? 'Project'
  const payload = envelope.payload && typeof envelope.payload === 'object' ? (envelope.payload as Record<string, unknown>) : null

  if (envelope.type === 'WorkflowChanged' && payload) {
    const col = stringField(payload, 'column') as Column | null
    const substate = stringField(payload, 'substate')
    const reason = stringField(payload, 'reason')
    const detail = stringField(payload, 'detail')
    const parts: string[] = []

    if (col) {
      parts.push(columnLabel(col))
    }

    if (substate === 'awaitingUser') {
      parts.push('waiting for your input')
    } else if (substate === 'running') {
      parts.push('running')
    } else if (substate === 'blocked') {
      parts.push(reason ? `blocked (${reason})` : 'blocked')
    } else if (substate === 'interrupted') {
      parts.push('interrupted')
    }

    if (detail) {
      parts.push(detail)
    }

    if (parts.length === 0) {
      return null
    }

    return {
      id: envelope.id,
      at: envelope.at,
      ticketId,
      ticketKey,
      message: parts.join(' · '),
    }
  }

  if (envelope.type === 'WorkflowWaitingChanged' && payload) {
    const waitingDetail = stringField(payload, 'waitingDetail')

    if (!waitingDetail) {
      return null
    }

    return {
      id: envelope.id,
      at: envelope.at,
      ticketId,
      ticketKey,
      message: waitingDetail,
    }
  }

  if (envelope.type === 'SessionChanged' && payload) {
    const provider = stringField(payload, 'provider')
    const status = stringField(payload, 'status')
    const statusDetail = stringField(payload, 'statusDetail')

    if (!status) {
      return null
    }

    const parts = [provider ? terminalProviderLabel(provider) : 'Agent', status]

    if (statusDetail) {
      parts.push(statusDetail)
    }

    return {
      id: envelope.id,
      at: envelope.at,
      ticketId,
      ticketKey,
      message: parts.join(' · '),
    }
  }

  if (envelope.type === 'WorkflowDeliveryChanged' && payload) {
    const status = stringField(payload, 'status')

    if (!status) {
      return null
    }

    return {
      id: envelope.id,
      at: envelope.at,
      ticketId,
      ticketKey,
      message: `Git delivery · ${status}`,
    }
  }

  return null
}

/** Prepends new entries while deduplicating by event id and bounding length. */
export function mergeActivityEntries(existing: readonly ActivityEntry[], incoming: readonly ActivityEntry[]): ActivityEntry[] {
  if (incoming.length === 0) {
    return [...existing]
  }

  const seen = new Set<string>()
  const merged: ActivityEntry[] = []

  for (let i = incoming.length - 1; i >= 0; i -= 1) {
    const item = incoming[i]!

    if (!seen.has(item.id)) {
      seen.add(item.id)
      merged.push(item)
    }
  }

  for (const item of existing) {
    if (!seen.has(item.id)) {
      seen.add(item.id)
      merged.push(item)
    }

    if (merged.length >= MAX_ACTIVITY_ENTRIES) {
      break
    }
  }

  return merged.slice(0, MAX_ACTIVITY_ENTRIES)
}
