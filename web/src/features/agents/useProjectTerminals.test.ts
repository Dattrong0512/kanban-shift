import { act, renderHook, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { TicketCard } from '../../lib/jira'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../../lib/terminals'
import { ACTIVITY_TAB_ID } from './AgentDock'
import { useProjectTerminals } from './useProjectTerminals'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

function makeTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-1',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'SHOP-1054',
    provider: 'claudeCode',
    profileId: null,
    model: 'sonnet',
    effort: 'medium',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: 'cli-1',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo.worktrees\\SHOP-1054',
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

const sampleTickets: TicketCard[] = [
  {
    id: 't1',
    issueKey: 'SHOP-1054',
    title: 'Add discount codes',
    type: 'Story',
    priority: 'High',
    labels: [],
    jiraStatus: 'In Progress',
    column: 'implement',
    substate: 'running',
    version: 1,
    acCount: 2,
    acFound: true,
    lastActivityAt: 1000,
  },
]

function fakeRealtime() {
  const listeners = new Set<(batch: EventEnvelope[]) => void>()
  const reconnectListeners = new Set<() => void>()
  const sendTerminalInput = vi.fn(async () => false)
  const resizeTerminal = vi.fn(async () => true)

  const realtime = {
    subscribeProject: () => () => undefined,
    subscribe(listener: (batch: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    onReconnected(listener: () => void) {
      reconnectListeners.add(listener)
      return () => {
        reconnectListeners.delete(listener)
      }
    },
    sendTerminalInput,
    resizeTerminal,
  } as unknown as Realtime

  const emit = (batch: EventEnvelope[]) => {
    act(() => {
      listeners.forEach((l) => l(batch))
    })
  }

  return { realtime, emit, sendTerminalInput, resizeTerminal }
}

describe('useProjectTerminals', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('loads project terminals, updates live on TerminalChanged, falls back to REST on input, and clears on project switch', async () => {
    const calls: Array<{ url: string; method: string }> = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push({ url, method: init?.method ?? 'GET' })

        if (url === '/api/projects/p1/terminals?includeEnded=true') {
          return Promise.resolve(json([makeTerminal()]))
        }

        if (url === '/api/projects/p2/terminals?includeEnded=true') {
          return Promise.resolve(json([]))
        }

        if (url.endsWith('/input') || url.endsWith('/resize') || (init?.method === 'DELETE' && url.includes('/api/terminals/'))) {
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime, emit, sendTerminalInput, resizeTerminal } = fakeRealtime()
    const { result, rerender } = renderHook(
      ({ projectId }: { projectId: string | null }) => useProjectTerminals(projectId, sampleTickets, realtime),
      { initialProps: { projectId: 'p1' as string | null } },
    )

    await waitFor(() => expect(result.current.terminals).toHaveLength(1))
    expect(result.current.activeTab).toBe(ACTIVITY_TAB_ID)
    expect(result.current.findTicketTerminal('t1')?.terminalId).toBe('term-1')

    // Live TerminalChanged updates list and records an Activity feed entry.
    emit([
      {
        id: 'ev-1',
        type: 'TerminalChanged',
        at: 2000,
        projectId: 'p1',
        ticketId: 't1',
        payload: {
          terminal: makeTerminal({ status: 'exited', exitCode: 0, holdsWorkspaceLease: false }),
          action: 'exited',
          summary: 'Claude Code terminal exited',
        },
      },
    ])

    expect(result.current.terminals[0]?.status).toBe('exited')
    expect(result.current.activities[0]?.message).toBe('Claude Code terminal exited')

    // SignalR input returns false -> falls back to REST POST /api/terminals/term-1/input.
    act(() => {
      result.current.sendInput('term-1', 'ls\r')
      result.current.resize('term-1', 120, 40)
    })

    await waitFor(() => expect(calls).toContainEqual({ url: '/api/terminals/term-1/input', method: 'POST' }))
    expect(sendTerminalInput).toHaveBeenCalledWith('term-1', 'ls\r')
    expect(resizeTerminal).toHaveBeenCalledWith('term-1', 120, 40)

    // Dismissing a tab immediately removes it and calls DELETE /api/terminals/term-1.
    act(() => {
      result.current.dismiss('term-1')
    })
    expect(result.current.terminals).toHaveLength(0)
    await waitFor(() => expect(calls).toContainEqual({ url: '/api/terminals/term-1', method: 'DELETE' }))

    // Switching projects immediately clears state.
    rerender({ projectId: 'p2' })
    expect(result.current.terminals).toEqual([])
    expect(result.current.activities).toEqual([])
    await waitFor(() =>
      expect(calls).toContainEqual({ url: '/api/projects/p2/terminals?includeEnded=true', method: 'GET' }),
    )
  })

  it('normalizes legacy numeric provider/status enums defensively and dismisses running terminals cleanly to next tab', async () => {
    const calls: Array<{ url: string; method: string }> = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push({ url, method: init?.method ?? 'GET' })

        if (url === '/api/projects/p1/terminals?includeEnded=true') {
          return Promise.resolve(
            json([
              makeTerminal({
                terminalId: 'term-num',
                ticketKey: 'SHOP-1051',
                provider: 0 as unknown as TerminalDescriptor['provider'],
                status: 2 as unknown as TerminalDescriptor['status'],
                role: 0 as unknown as TerminalDescriptor['role'],
                permissionMode: 1 as unknown as TerminalDescriptor['permissionMode'],
                createdAt: 1000,
              }),
              makeTerminal({
                terminalId: 'term-codex',
                ticketId: 't2',
                ticketKey: 'SHOP-1052',
                provider: 1 as unknown as TerminalDescriptor['provider'],
                status: 2 as unknown as TerminalDescriptor['status'],
                createdAt: 2000,
              }),
            ]),
          )
        }

        if (init?.method === 'DELETE' && url.includes('/api/terminals/')) {
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime, emit } = fakeRealtime()
    const { result } = renderHook(() => useProjectTerminals('p1', sampleTickets, realtime))

    await waitFor(() => expect(result.current.terminals).toHaveLength(2))
    expect(result.current.terminals[0]?.provider).toBe('claudeCode')
    expect(result.current.terminals[0]?.status).toBe('running')
    expect(result.current.terminals[0]?.role).toBe('code')
    expect(result.current.terminals[0]?.permissionMode).toBe('acceptEdits')
    expect(result.current.terminals[1]?.provider).toBe('codex')

    // Focus first active tab, then dismiss it -> immediately removed and active tab switches cleanly to second terminal.
    act(() => {
      result.current.focusTab('term-num')
    })
    expect(result.current.activeTab).toBe('term-num')

    act(() => {
      result.current.dismiss('term-num')
    })
    expect(result.current.terminals.map((t) => t.terminalId)).toEqual(['term-codex'])
    expect(result.current.activeTab).toBe('term-codex')
    await waitFor(() => expect(calls).toContainEqual({ url: '/api/terminals/term-num', method: 'DELETE' }))

    // Server TerminalDismissed event also removes remaining tab and switches cleanly to Activity.
    emit([
      {
        id: 'ev-dismiss',
        type: 'TerminalDismissed',
        at: 3000,
        projectId: 'p1',
        ticketId: 't2',
        payload: { terminalId: 'term-codex' },
      },
    ])
    expect(result.current.terminals).toHaveLength(0)
    expect(result.current.activeTab).toBe(ACTIVITY_TAB_ID)
  })
})
