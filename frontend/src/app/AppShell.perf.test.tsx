import { Profiler, type ProfilerOnRenderCallback } from 'react'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { HubConnectionState } from '@microsoft/signalr'
import type { AgentSummary } from '../features/agents/agentApi'
import type { TicketCard } from '../features/jira/jiraApi'
import { Realtime, type EventEnvelope } from '../lib/realtime'
import type { TerminalDescriptor } from '../features/agents/terminalApi'
import type { Project } from '../lib/types'
import { COLUMNS, type WorkflowCard } from '../features/workflow/workflowApi'

interface RenderRecord {
  id: string
  phase: 'mount' | 'update' | 'nested-update'
}

const profilerEvents: RenderRecord[] = []
const componentRenderCounts = new Map<string, number>()

const onProfilerRender: ProfilerOnRenderCallback = (id, phase) => {
  profilerEvents.push({ id, phase })
}

function bumpComponentRender(name: string): void {
  componentRenderCounts.set(name, (componentRenderCounts.get(name) ?? 0) + 1)
}

function resetPerfCounters(): void {
  profilerEvents.length = 0
  componentRenderCounts.clear()
}

vi.mock('../features/agents/TerminalView', () => ({
  TerminalView: ({ terminal, active }: { terminal: TerminalDescriptor; active: boolean }) => (
    <div data-testid={`mock-term-${terminal.terminalId}`} data-active={active ? 'true' : 'false'}>
      Mock terminal {terminal.ticketKey}
    </div>
  ),
}))

vi.mock('../features/board/BoardCard', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../features/board/BoardCard')>()
  const { memo } = await import('react')
  const ActualDraggable = actual.DraggableCard

  const ProfiledDraggableCard = memo(function ProfiledDraggableCard(props: Parameters<typeof ActualDraggable>[0]) {
    bumpComponentRender(`DraggableCard:${props.ticket.id}`)
    return (
      <Profiler id={`DraggableCard:${props.ticket.id}`} onRender={onProfilerRender}>
        <ActualDraggable {...props} />
      </Profiler>
    )
  })

  return {
    ...actual,
    DraggableCard: ProfiledDraggableCard,
  }
})

vi.mock('../features/board/Board', async (importOriginal) => {
  const actual = await importOriginal<typeof import('../features/board/Board')>()
  const { memo } = await import('react')
  const ActualBoard = actual.Board

  const ProfiledBoard = memo(function ProfiledBoard(props: Parameters<typeof ActualBoard>[0]) {
    bumpComponentRender('Board')
    return (
      <Profiler id="Board" onRender={onProfilerRender}>
        <ActualBoard {...props} />
      </Profiler>
    )
  })

  return {
    ...actual,
    Board: ProfiledBoard,
  }
})

vi.mock('./BoardWorkspace', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./BoardWorkspace')>()
  const { memo } = await import('react')
  const ActualWorkspace = actual.BoardWorkspace

  const ProfiledBoardWorkspace = memo(function ProfiledBoardWorkspace(props: Parameters<typeof ActualWorkspace>[0]) {
    bumpComponentRender('BoardWorkspace')
    return (
      <Profiler id="BoardWorkspace" onRender={onProfilerRender}>
        <ActualWorkspace {...props} />
      </Profiler>
    )
  })

  return {
    ...actual,
    BoardWorkspace: ProfiledBoardWorkspace,
  }
})

vi.mock('./TopBar', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./TopBar')>()
  const { memo } = await import('react')
  const ActualTopBar = actual.TopBar

  const ProfiledTopBar = memo(function ProfiledTopBar(props: Parameters<typeof ActualTopBar>[0]) {
    bumpComponentRender('TopBar')
    return (
      <Profiler id="TopBar" onRender={onProfilerRender}>
        <ActualTopBar {...props} />
      </Profiler>
    )
  })

  return {
    ...actual,
    TopBar: ProfiledTopBar,
  }
})

vi.mock('./IconRail', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./IconRail')>()
  const { memo } = await import('react')
  const ActualIconRail = actual.IconRail

  const ProfiledIconRail = memo(function ProfiledIconRail(props: Parameters<typeof ActualIconRail>[0]) {
    bumpComponentRender('IconRail')
    return (
      <Profiler id="IconRail" onRender={onProfilerRender}>
        <ActualIconRail {...props} />
      </Profiler>
    )
  })

  return {
    ...actual,
    IconRail: ProfiledIconRail,
  }
})

vi.mock('./DockContainer', async (importOriginal) => {
  const actual = await importOriginal<typeof import('./DockContainer')>()
  const { memo } = await import('react')
  const ActualDockContainer = actual.DockContainer

  const ProfiledDockContainer = memo(function ProfiledDockContainer(props: Parameters<typeof ActualDockContainer>[0]) {
    bumpComponentRender('DockContainer')
    return (
      <Profiler id="DockContainer" onRender={onProfilerRender}>
        <ActualDockContainer {...props} />
      </Profiler>
    )
  })

  return {
    ...actual,
    DockContainer: ProfiledDockContainer,
  }
})

import { AppShell } from './AppShell'

const sampleProject: Project = {
  id: 'p-perf',
  name: 'perf-repo',
  repoPath: 'C:\\src\\perf-repo',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

function buildTickets(count: number): {
  tickets: TicketCard[]
  workflows: WorkflowCard[]
  summaries: AgentSummary[]
} {
  const tickets: TicketCard[] = []
  const workflows: WorkflowCard[] = []
  const summaries: AgentSummary[] = []

  for (let i = 0; i < count; i++) {
    const id = `t-${i}`
    const col = COLUMNS[i % COLUMNS.length]!.id
    tickets.push({
      id,
      issueKey: `PERF-${i + 1}`,
      title: `Performance ticket ${i + 1}`,
      type: 'Story',
      priority: 'Medium',
      labels: [],
      jiraStatus: 'In Progress',
      column: col,
      substate: col === 'backlog' ? null : 'running',
      version: 1,
      acCount: 1,
      acFound: true,
      lastActivityAt: 1000 + i,
    })

    workflows.push({
      ticketId: id,
      column: col,
      substate: col === 'backlog' ? 'idle' : 'running',
      reason: null,
      revision: 1,
      branch: col === 'backlog' ? null : `PERF-${i + 1}-branch`,
      codeProvider: 'claudeCode',
      lastTest: null,
      lastCodeReview: null,
      updatedAt: 1000 + i,
    })

    summaries.push({
      ticketId: id,
      projectId: sampleProject.id,
      status: col === 'backlog' ? 'completed' : 'running',
      provider: 'claudeCode',
      model: 'claude-sonnet-4-6',
      effort: 'medium',
      lastLine: `Initial line ${i}`,
      contextPercent: 25,
      needsUser: false,
      needsUserReason: null,
      updatedAt: 1000 + i,
      activeRole: 'code',
      isTerminalPaused: false,
    })
  }

  return { tickets, workflows, summaries }
}

function createFakeRealtime() {
  let eventsHandler: ((batch: EventEnvelope[]) => void) | null = null
  const fakeConnection = {
    state: HubConnectionState.Connected,
    on: vi.fn((event: string, cb: (batch: EventEnvelope[]) => void) => {
      if (event === 'events') {
        eventsHandler = cb
      }
    }),
    onreconnecting: vi.fn(),
    onreconnected: vi.fn(),
    onclose: vi.fn(),
    start: vi.fn(async () => undefined),
    stop: vi.fn(async () => undefined),
    invoke: vi.fn(() => Promise.resolve()),
  }

  const realtime = new Realtime('http://127.0.0.1/hubs/app', fakeConnection as never)

  const emit = (batch: EventEnvelope[]) => {
    act(() => {
      eventsHandler?.(batch)
    })
  }

  return { realtime, emit }
}

function stubApi(data: { tickets: TicketCard[]; workflows: WorkflowCard[]; summaries: AgentSummary[] }) {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if (url.includes('/jira/connection')) {
        return Promise.resolve(
          Response.json({
            status: 'disconnected',
            authKind: null,
            accountEmail: null,
            cloudId: null,
            siteUrl: null,
            sites: [],
            authorizeUrl: null,
            error: null,
            lastTestedAt: null,
          }),
        )
      }

      if (url.includes('/git/status')) {
        return Promise.resolve(
          Response.json({
            branch: 'main',
            detached: false,
            headSha: 'abc1234',
            upstream: 'origin/main',
            ahead: 0,
            behind: 0,
            hasCommits: true,
            lastFetchedAt: null,
            hasTrackedChanges: false,
            isClean: true,
            files: [],
          }),
        )
      }

      if (url.endsWith('/tickets')) {
        return Promise.resolve(Response.json(data.tickets))
      }

      if (url.endsWith('/workflows')) {
        return Promise.resolve(Response.json(data.workflows))
      }

      if (url.endsWith('/agents')) {
        return Promise.resolve(Response.json(data.summaries))
      }

      return Promise.resolve(Response.json([]))
    }),
  )
}

describe('AppShell performance invariants', () => {
  beforeAll(async () => {
    await import('../features/settings/SettingsView')
  }, 15000)

  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
    resetPerfCounters()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it(
    're-renders only the single affected card (<= 15 profiled commits) when AgentSummaryChanged arrives in a 100-ticket board',
    async () => {
    const dataset = buildTickets(100)
    stubApi(dataset)
    const { realtime, emit } = createFakeRealtime()

    render(
      <Profiler id="AppShellRoot" onRender={onProfilerRender}>
        <AppShell
          connection="connected"
          projects={[sampleProject]}
          currentProject={sampleProject}
          realtime={realtime}
        />
      </Profiler>,
    )

    // Wait for all 100 tickets and initial summaries to settle.
    await screen.findByRole('button', { name: /^PERF-100 Performance ticket 100/ })
    await waitFor(() => expect(screen.getByText('Initial line 42')).toBeInTheDocument())

    resetPerfCounters()

    // Emit a single AgentSummaryChanged event for ticket t-42.
    emit([
      {
        id: 'evt-summary-42',
        type: 'AgentSummaryChanged',
        at: Date.now(),
        projectId: sampleProject.id,
        ticketId: 't-42',
        payload: {
          ...dataset.summaries[42]!,
          lastLine: 'Updated live line for ticket 42',
          contextPercent: 68,
          updatedAt: Date.now(),
        },
      },
    ])

    expect(screen.getByText('Updated live line for ticket 42')).toBeInTheDocument()

    // Only the single affected card's Profiler fired among all 100 cards.
    const cardProfilerIds = profilerEvents.filter((e) => e.id.startsWith('DraggableCard:')).map((e) => e.id)
    expect(cardProfilerIds).toEqual(['DraggableCard:t-42'])

    // Board, BoardWorkspace, TopBar, IconRail, and DockContainer did NOT re-render.
    expect(componentRenderCounts.get('Board') ?? 0).toBe(0)
    expect(componentRenderCounts.get('BoardWorkspace') ?? 0).toBe(0)
    expect(componentRenderCounts.get('TopBar') ?? 0).toBe(0)
    expect(componentRenderCounts.get('IconRail') ?? 0).toBe(0)
    expect(componentRenderCounts.get('DockContainer') ?? 0).toBe(0)

    // Total Profiler callbacks across the entire 100-ticket tree stay well under <= 15 (only 1 card + 3 ancestor propagations = 4).
    expect(profilerEvents.length).toBeLessThanOrEqual(4)
    expect(profilerEvents.length).toBeLessThanOrEqual(15)
    },
    15000,
  )

  it('triggers 0 re-renders of Board and BoardWorkspace while dragging or changing dock height', async () => {
    const dataset = buildTickets(24)
    stubApi(dataset)
    const { realtime } = createFakeRealtime()

    render(
      <AppShell
        connection="connected"
        projects={[sampleProject]}
        currentProject={sampleProject}
        realtime={realtime}
      />,
    )

    await screen.findByRole('button', { name: /^PERF-24 Performance ticket 24/ })
    resetPerfCounters()

    const dock = screen.getByRole('region', { name: 'Agent terminals' })
    const sep = screen.getByRole('separator', { name: 'Resize terminal dock' })
    expect(dock.style.height).toBe('448px')

    // Pointer drag updates DOM height directly without re-rendering Board or even DockContainer mid-drag.
    fireEvent.pointerDown(sep, { pointerId: 1, clientY: 500 })
    fireEvent.pointerMove(sep, { pointerId: 1, clientY: 480 })
    fireEvent.pointerMove(sep, { pointerId: 1, clientY: 450 })
    fireEvent.pointerMove(sep, { pointerId: 1, clientY: 410 })
    expect(dock.style.height).toBe('538px')
    expect(componentRenderCounts.get('DockContainer') ?? 0).toBe(0)

    // Pointer-up commits state locally in DockContainer only.
    fireEvent.pointerUp(sep, { pointerId: 1, clientY: 410 })
    expect(sep).toHaveAttribute('aria-valuenow', '538')

    // Keyboard resize also stays completely local to DockContainer.
    fireEvent.keyDown(sep, { key: 'ArrowUp' })
    expect(sep).toHaveAttribute('aria-valuenow', '554')
    expect(dock.style.height).toBe('554px')

    // Neither Board, BoardWorkspace, nor any ticket card re-rendered.
    expect(profilerEvents.filter((e) => e.id === 'Board')).toHaveLength(0)
    expect(profilerEvents.filter((e) => e.id === 'BoardWorkspace')).toHaveLength(0)
    expect(profilerEvents.filter((e) => e.id.startsWith('DraggableCard:'))).toHaveLength(0)
    expect(componentRenderCounts.get('Board') ?? 0).toBe(0)
    expect(componentRenderCounts.get('BoardWorkspace') ?? 0).toBe(0)
  })

  it('triggers 0 Board/AppShell renders on 5s SystemStatus heartbeats until Settings -> Diagnostics is opened', async () => {
    const dataset = buildTickets(8)
    stubApi(dataset)
    const { realtime, emit } = createFakeRealtime()

    render(
      <Profiler id="AppShellRoot" onRender={onProfilerRender}>
        <AppShell
          connection="connected"
          projects={[sampleProject]}
          currentProject={sampleProject}
          realtime={realtime}
        />
      </Profiler>,
    )

    await screen.findByRole('button', { name: /^PERF-8 Performance ticket 8/ })
    resetPerfCounters()

    emit([
      {
        id: 'evt-sys-1',
        type: 'SystemStatus',
        at: Date.now(),
        payload: {
          version: '0.4.2',
          startedAt: 1_765_700_000_000,
          workingSetMb: 92.4,
          activeAgents: 3,
          queueLength: 1,
        },
      },
    ])

    expect(profilerEvents).toHaveLength(0)
    expect(componentRenderCounts.size).toBe(0)

    // Opening Settings -> Diagnostics displays the cached telemetry immediately.
    fireEvent.click(screen.getByRole('button', { name: 'Settings' }))
    const settingsNav = await screen.findByRole('navigation', { name: 'Settings sections' }, { timeout: 5000 })
    fireEvent.click(within(settingsNav).getByRole('button', { name: 'Diagnostics' }))
    expect(await screen.findByText('RAM 92 MB', undefined, { timeout: 5000 })).toBeInTheDocument()
  }, 15000)
})
