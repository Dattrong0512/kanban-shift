import { act, renderHook, waitFor } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { TicketCard } from '../jira/jiraApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from './terminalApi'
import { ACTIVITY_TAB_ID } from './AgentDock'
import { loadPersistedDockState, savePersistedDockState } from './dockPersistence'
import {
  dismissProjectTerminal,
  findProjectTicketTerminal,
  focusProjectTab,
  openWorkspaceShellTerminal,
  resizeProjectTerminal,
  restartProjectTerminal,
  sendProjectTerminalInput,
  useActiveTerminalTab,
  useProjectActivities,
  useSyncProjectTerminals,
  useTicketTerminals,
  useVisibleTerminals,
} from './useProjectTerminals'

function useTerminals(projectId: string | null, tickets: readonly TicketCard[], realtime: Realtime | null) {
  useSyncProjectTerminals(projectId, realtime, tickets)
  return {
    terminals: useVisibleTerminals(projectId),
    activities: useProjectActivities(projectId),
    activeTab: useActiveTerminalTab(projectId),
  }
}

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

describe('project terminals', () => {
  beforeEach(() => {
    localStorage.clear()
  })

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
      ({ projectId }: { projectId: string | null }) => useTerminals(projectId, sampleTickets, realtime),
      { initialProps: { projectId: 'p1' as string | null } },
    )

    await waitFor(() => expect(result.current.terminals).toHaveLength(1))
    expect(result.current.activeTab).toBe(ACTIVITY_TAB_ID)
    expect(findProjectTicketTerminal('p1', 't1')?.terminalId).toBe('term-1')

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
      sendProjectTerminalInput(realtime, 'term-1', 'ls\r')
      resizeProjectTerminal(realtime, 'term-1', 120, 40)
    })

    await waitFor(() => expect(calls).toContainEqual({ url: '/api/terminals/term-1/input', method: 'POST' }))
    expect(sendTerminalInput).toHaveBeenCalledWith('term-1', 'ls\r')
    expect(resizeTerminal).toHaveBeenCalledWith('term-1', 120, 40)

    // Dismissing a tab immediately removes it and calls DELETE /api/terminals/term-1.
    act(() => {
      dismissProjectTerminal('p1', 'term-1')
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
    const { result } = renderHook(() => useTerminals('p1', sampleTickets, realtime))

    await waitFor(() => expect(result.current.terminals).toHaveLength(2))
    expect(result.current.terminals[0]?.provider).toBe('claudeCode')
    expect(result.current.terminals[0]?.status).toBe('running')
    expect(result.current.terminals[0]?.role).toBe('code')
    expect(result.current.terminals[0]?.permissionMode).toBe('acceptEdits')
    expect(result.current.terminals[1]?.provider).toBe('codex')

    // Focus first active tab, then dismiss it -> immediately removed and active tab switches cleanly to second terminal.
    act(() => {
      focusProjectTab('p1', 'term-num')
    })
    expect(result.current.activeTab).toBe('term-num')

    act(() => {
      dismissProjectTerminal('p1', 'term-num')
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

  it('preserves cliSessionId on restart and keeps the old tab intact when replacement launch fails (B04)', async () => {
    const calls: Array<{ url: string; method: string; body?: Record<string, unknown> }> = []
    let failLaunch = true

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const body = typeof init?.body === 'string' ? (JSON.parse(init.body) as Record<string, unknown>) : undefined
        calls.push({ url, method: init?.method ?? 'GET', body })

        if (url === '/api/projects/p1/terminals?includeEnded=true') {
          return Promise.resolve(json([makeTerminal({ terminalId: 'term-old', cliSessionId: 'cli-keep-123', status: 'running' }), makeTerminal({ terminalId: 'neighbor', ticketId: 't2', createdAt: 2000 })]))
        }

        if (url === '/api/terminals/term-old/stop') {
          return Promise.resolve(json(makeTerminal({ terminalId: 'term-old', cliSessionId: 'cli-keep-123', status: 'stopped', endedAt: 2000 })))
        }

        if (url === '/api/tickets/t1/terminals' && init?.method === 'POST') {
          if (failLaunch) {
            return Promise.resolve(json({ error: 'Provider offline', code: 'start_failed' }, 500))
          }

          return Promise.resolve(json(makeTerminal({ terminalId: 'term-new', cliSessionId: 'cli-keep-123', status: 'running', createdAt: 3000 })))
        }

        if (init?.method === 'DELETE' && url === '/api/terminals/term-old') {
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime } = fakeRealtime()
    const { result } = renderHook(() => useTerminals('p1', sampleTickets, realtime))
    await waitFor(() => expect(result.current.terminals).toHaveLength(2))

    // Failed restart must NOT delete or drop the old tab.
    await expect(restartProjectTerminal('p1', result.current.terminals[0]!)).rejects.toThrow('Provider offline')
    expect(result.current.terminals.map((t) => t.terminalId)).toEqual(['term-old', 'neighbor'])
    expect(calls.some((c) => c.method === 'DELETE' && c.url === '/api/terminals/term-old')).toBe(false)

    // Succeeding restart passes cliSessionId and deletes the old tab ONLY AFTER launch succeeds.
    failLaunch = false
    const restarted = await act(async () => restartProjectTerminal('p1', result.current.terminals[0]!))
    expect(restarted.terminalId).toBe('term-new')
    expect(result.current.terminals.map((t) => t.terminalId)).toEqual(['term-new', 'neighbor'])
    expect(result.current.activeTab).toBe('term-new')

    const startCall = calls.filter((c) => c.url === '/api/tickets/t1/terminals' && c.method === 'POST').at(-1)
    expect(startCall?.body?.cliSessionId).toBe('cli-keep-123')
    expect(startCall?.body?.replaceTerminalId).toBe('term-old')
    const startIdx = calls.lastIndexOf(startCall!)
    const deleteIdx = calls.findIndex((c) => c.method === 'DELETE' && c.url === '/api/terminals/term-old')
    expect(deleteIdx).toBeGreaterThan(startIdx)
  })

  it('does not regress a running terminal to an older pre-start status or Stopped on malformed/out-of-order events', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/projects/p1/terminals?includeEnded=true') {
          return Promise.resolve(
            json([
              makeTerminal({
                terminalId: 'term-codex',
                provider: 'codex',
                status: undefined as unknown as TerminalDescriptor['status'],
                startedAt: 1500,
                endedAt: null,
              }),
            ]),
          )
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime, emit } = fakeRealtime()
    const { result } = renderHook(() => useTerminals('p1', sampleTickets, realtime))
    await waitFor(() => expect(result.current.terminals).toHaveLength(1))
    expect(result.current.terminals[0]?.status).toBe('running')

    emit([
      {
        id: 'ev-stale',
        type: 'TerminalChanged',
        at: 1200,
        projectId: 'p1',
        ticketId: 't1',
        payload: {
          terminal: makeTerminal({ terminalId: 'term-codex', provider: 'codex', status: 'queued', startedAt: null, endedAt: null }),
          action: 'queued',
          summary: 'Queued',
        },
      },
    ])
    expect(result.current.terminals[0]?.status).toBe('running')
  })

  it('persists and restores activeTab per project in localStorage, applies model/effort overrides on atomic restart, and refreshes terminals on ProviderChanged (B26)', async () => {
    savePersistedDockState('p-persist', { height: 420, collapsed: true, activeTab: 'term-saved' })
    const bodies: Array<Record<string, unknown>> = []
    let terminalFetches = 0

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects/p-persist/terminals?includeEnded=true') {
          terminalFetches += 1
          return Promise.resolve(
            json([
              makeTerminal({
                terminalId: 'term-saved',
                projectId: 'p-persist',
                cliSessionId: 'cli-persist-1',
                model: 'claude-opus-5-6',
                effort: 'high',
                status: 'running',
              }),
            ]),
          )
        }

        if (url === '/api/tickets/t1/terminals' && init?.method === 'POST') {
          const body = JSON.parse(String(init.body)) as Record<string, unknown>
          bodies.push(body)
          return Promise.resolve(
            json(
              makeTerminal({
                terminalId: 'term-replaced',
                projectId: 'p-persist',
                cliSessionId: 'cli-persist-1',
                model: String(body.model ?? ''),
                effort: String(body.effort ?? ''),
                status: 'running',
              }),
            ),
          )
        }

        if (init?.method === 'DELETE') {
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime, emit } = fakeRealtime()
    const { result } = renderHook(() => useTerminals('p-persist', sampleTickets, realtime))

    await waitFor(() => expect(result.current.terminals).toHaveLength(1))
    expect(result.current.activeTab).toBe('term-saved')

    // ProviderChanged triggers a reload of project terminals so server-assessed resume state updates live.
    emit([{ id: 'evt-prov', type: 'ProviderChanged', at: Date.now(), payload: { provider: 'claudeCode' } }])
    await waitFor(() => expect(terminalFetches).toBe(2))

    // Switching model/effort uses PR4 atomic replaceTerminalId + cliSessionId resume and persists the new active tab.
    await act(async () => {
      await restartProjectTerminal('p-persist', result.current.terminals[0]!, {
        model: 'claude-sonnet-5-6',
        effort: 'medium',
      })
    })

    expect(bodies[0]).toMatchObject({
      model: 'claude-sonnet-5-6',
      effort: 'medium',
      cliSessionId: 'cli-persist-1',
      replaceTerminalId: 'term-saved',
    })
    expect(loadPersistedDockState('p-persist')).toMatchObject({
      height: 420,
      collapsed: true,
      activeTab: 'term-replaced',
    })
  })

  it('scopes useTicketTerminals strictly to ticketId and launches workspace shells with kind: shell', async () => {
    const postBodies: unknown[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects/p-scope/terminals?includeEnded=true') {
          return Promise.resolve(
            json([
              makeTerminal({ terminalId: 'term-a', projectId: 'p-scope', ticketId: 't-a', ticketKey: 'SHOP-1052' }),
              makeTerminal({ terminalId: 'term-b', projectId: 'p-scope', ticketId: 't-b', ticketKey: 'SHOP-1051' }),
            ]),
          )
        }

        if (url === '/api/tickets/t-a/terminals' && init?.method === 'POST') {
          postBodies.push(JSON.parse(String(init.body)))
          return Promise.resolve(
            json(
              makeTerminal({
                terminalId: 'term-shell-a',
                projectId: 'p-scope',
                ticketId: 't-a',
                ticketKey: 'SHOP-1052',
                kind: 'shell',
                role: 'shell',
                holdsWorkspaceLease: false,
              }),
            ),
          )
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime } = fakeRealtime()
    const { result } = renderHook(() => {
      useTerminals('p-scope', sampleTickets, realtime)
      return useTicketTerminals('p-scope', 't-a')
    })

    await waitFor(() => expect(result.current).toHaveLength(1))
    expect(result.current.map((t) => t.terminalId)).toEqual(['term-a'])

    await act(async () => {
      await openWorkspaceShellTerminal('p-scope', 't-a')
    })

    expect(postBodies).toEqual([{ kind: 'shell' }])
    expect(result.current.map((t) => t.terminalId)).toEqual(['term-a', 'term-shell-a'])
    expect(result.current.find((t) => t.terminalId === 'term-shell-a')?.kind).toBe('shell')
    // Agent terminal lookup ignores workspace shells so Open in CLI always launches an agent CLI alongside a shell.
    expect(findProjectTicketTerminal('p-scope', 't-a')?.terminalId).toBe('term-a')
  })

  it('prefers the running chat CLI for an explicit Open in CLI action', async () => {
    const terminals = [
      makeTerminal({ terminalId: 'agent' }),
      makeTerminal({ terminalId: 'chat', kind: 'chat', chatSessionId: 'session-1' }),
      makeTerminal({ terminalId: 'other-chat', kind: 'chat', ticketId: 't2', chatSessionId: 'session-2' }),
      makeTerminal({ terminalId: 'ended-chat', kind: 'chat', status: 'exited', chatSessionId: 'session-3' }),
    ]
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json(terminals))))
    const { realtime } = fakeRealtime()
    renderHook(() => useTerminals('p1', sampleTickets, realtime))

    await waitFor(() => expect(findProjectTicketTerminal('p1', 't1', true)?.terminalId).toBe('chat'))
    expect(findProjectTicketTerminal('p1', 't1')?.terminalId).toBe('agent')
  })

  it('ignores workspace shells in findProjectTicketTerminal when no agent CLI terminal is open', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/projects/p-shell-only/terminals?includeEnded=true') {
          return Promise.resolve(json([]))
        }

        if (url === '/api/tickets/t-shell/terminals' && init?.method === 'POST') {
          return Promise.resolve(
            json(
              makeTerminal({
                terminalId: 'term-shell-only',
                projectId: 'p-shell-only',
                ticketId: 't-shell',
                ticketKey: 'SHOP-1053',
                kind: 'shell',
                role: 'shell',
                holdsWorkspaceLease: false,
              }),
            ),
          )
        }

        return Promise.resolve(json([]))
      }),
    )

    const { realtime } = fakeRealtime()
    renderHook(() => useTerminals('p-shell-only', sampleTickets, realtime))

    await act(async () => {
      await openWorkspaceShellTerminal('p-shell-only', 't-shell')
    })

    expect(findProjectTicketTerminal('p-shell-only', 't-shell')).toBeUndefined()
  })
})
