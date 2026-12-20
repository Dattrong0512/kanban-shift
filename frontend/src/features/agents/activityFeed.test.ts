import { describe, expect, it } from 'vitest'
import type { EventEnvelope } from '../../lib/realtime'
import type { TerminalDescriptor } from '../../lib/terminals'
import { eventToActivity, mergeActivityEntries, type ActivityEntry } from './activityFeed'

function makeTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-1',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'DSDR-2471',
    provider: 'claudeCode',
    profileId: null,
    model: 'sonnet',
    effort: 'medium',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: null,
    resumedFromSessionId: null,
    workspacePath: null,
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: true,
    exitCode: null,
    errorDetail: null,
    cols: 80,
    rows: 24,
    createdAt: 1000,
    startedAt: 1001,
    endedAt: null,
    ...over,
  }
}

describe('activityFeed', () => {
  const keys = new Map<string, string>([['t1', 'DSDR-2471']])

  it('formats TerminalChanged events using server summary or clean fallback text', () => {
    const withSummary: EventEnvelope = {
      id: 'e1',
      type: 'TerminalChanged',
      at: 1000,
      projectId: 'p1',
      ticketId: 't1',
      payload: {
        terminal: makeTerminal(),
        action: 'started',
        summary: 'Claude Code terminal opened',
      },
    }
    expect(eventToActivity(withSummary, keys)).toEqual({
      id: 'e1',
      at: 1000,
      ticketId: 't1',
      ticketKey: 'DSDR-2471',
      message: 'Claude Code terminal opened',
    })

    const readOnlyFallback: EventEnvelope = {
      id: 'e2',
      type: 'TerminalChanged',
      at: 2000,
      projectId: 'p1',
      ticketId: 't1',
      payload: {
        terminal: makeTerminal({ provider: 'codex', role: 'review', isReadOnly: true, permissionMode: 'readOnly' }),
        action: 'started',
        summary: '',
      },
    }
    expect(eventToActivity(readOnlyFallback, keys)?.message).toBe('Codex review terminal opened (read-only)')
  })

  it('formats workflow and waiting events concisely', () => {
    const wf: EventEnvelope = {
      id: 'e3',
      type: 'WorkflowChanged',
      at: 3000,
      projectId: 'p1',
      ticketId: 't1',
      payload: { column: 'plan', substate: 'awaitingUser' },
    }
    expect(eventToActivity(wf, keys)).toEqual({
      id: 'e3',
      at: 3000,
      ticketId: 't1',
      ticketKey: 'DSDR-2471',
      message: 'Plan · waiting for your input',
    })

    const waiting: EventEnvelope = {
      id: 'e4',
      type: 'WorkflowWaitingChanged',
      at: 4000,
      projectId: 'p1',
      ticketId: 't1',
      payload: { waitingDetail: 'Terminal open · workflow paused' },
    }
    expect(eventToActivity(waiting, keys)?.message).toBe('Terminal open · workflow paused')
  })

  it('merges incoming entries newest-first without duplicates', () => {
    const existing: ActivityEntry[] = [{ id: 'a1', at: 100, ticketId: 't1', ticketKey: 'DSDR-2471', message: 'First' }]
    const incoming: ActivityEntry[] = [
      { id: 'a1', at: 100, ticketId: 't1', ticketKey: 'DSDR-2471', message: 'First' },
      { id: 'a2', at: 200, ticketId: 't1', ticketKey: 'DSDR-2471', message: 'Second' },
      { id: 'a3', at: 300, ticketId: 't1', ticketKey: 'DSDR-2471', message: 'Third' },
    ]
    expect(mergeActivityEntries(existing, incoming).map((e) => e.id)).toEqual(['a3', 'a2', 'a1'])
  })
})
