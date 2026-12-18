import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { TicketDetail } from '../../lib/jira'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../../lib/terminals'
import type { Delivery, Workflow } from '../../lib/workflow'
import { TicketPanel } from './TicketPanel'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const detail: TicketDetail = {
  id: 't1',
  projectId: 'p1',
  issueKey: 'PROJ-1',
  title: 'Sign in with email',
  type: 'Story',
  priority: 'High',
  labels: [],
  jiraStatus: 'In Progress',
  jiraUrl: 'https://acme.atlassian.net/browse/PROJ-1',
  column: 'backlog',
  substate: null,
  version: 2,
  description: 'As a user I want to sign in.',
  acFound: true,
  acceptanceCriteria: [{ key: 'AC-1', text: 'Email and password', state: 'active' }],
  versions: [
    { number: 2, changeSummary: 'AC-1 modified.', createdAt: 2 },
    { number: 1, changeSummary: 'Imported from Jira.', createdAt: 1 },
  ],
  lastRefreshedAt: 2,
  createdAt: 1,
  links: [],
  commentCount: 0,
}

const workflow = (over: Partial<Workflow> = {}): Workflow => ({
  ticketId: 't1',
  projectId: 'p1',
  column: 'backlog',
  substate: 'idle',
  reason: null,
  detail: null,
  revision: 3,
  budget: { planReviewUsed: 0, testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { planReview: 3, testing: 3, codeReview: 3, implementation: 5 } },
  workspacePath: null,
  workspaceMode: null,
  branch: null,
  codeProvider: null,
  reviewProvider: null,
  steps: [],
  acceptanceCriteria: null,
  plan: null,
  reviews: [],
  tests: [],
  allowedActions: ['start'],
  ...over,
})

const delivery = (over: Partial<Delivery> = {}): Delivery => ({
  status: 'committed',
  workspacePath: 'C:/wt/PROJ-1',
  branch: 'PROJ-1-sign-in',
  files: [],
  upstream: 'origin/PROJ-1-sign-in',
  commitsToPush: 1,
  pushCommand: 'git push',
  secretWarnings: [],
  pushProblem: null,
  stepRunning: false,
  commitMessage: 'PROJ-1: Sign in',
  prDescription: '## PROJ-1',
  ...over,
})

interface Routes {
  workflow?: () => Workflow
  delivery?: () => Delivery
  watch?: () => unknown
  refresh?: () => Response
  sessions?: () => unknown[]
}

function stub(routes: Routes = {}) {
  const calls: string[] = []
  vi.stubGlobal(
    'fetch',
    vi.fn((url: string, init?: RequestInit) => {
      calls.push(`${init?.method ?? 'GET'} ${url}`)

      if (url.endsWith('/workflow/watch')) {
        return Promise.resolve(json(routes.watch?.() ?? { mode: 'disabled', minutes: 5, dailyLimit: 3, outcome: null, lastCheck: null, nextCheck: null }))
      }

      if (url.endsWith('/workflow/delivery/push')) {
        return Promise.resolve(json({ delivery: delivery({ commitsToPush: 0, status: 'pushed' }), sha: null, output: '' }))
      }

      if (url.endsWith('/workflow/delivery')) {
        return Promise.resolve(json(routes.delivery?.() ?? delivery()))
      }

      if (url.endsWith('/refresh')) {
        return Promise.resolve(routes.refresh?.() ?? json({ issueKey: 'PROJ-1', outcome: 'unchanged', ticketId: 't1', version: 2, error: null, errorCode: null }))
      }

      if (url.endsWith('/workflow')) {
        return Promise.resolve(json(routes.workflow?.() ?? workflow()))
      }

      if (url === '/api/providers') {
        return Promise.resolve(json([]))
      }

      if (url.endsWith('/branches')) {
        return Promise.resolve(json({ local: [], remote: [] }))
      }

      if (url.includes('/permission-rules')) {
        return Promise.resolve(json({ rules: [], builtIn: { alwaysDenied: ['git push'], alwaysAllowed: [] } }))
      }

      if (url.endsWith('/sessions')) {
        return Promise.resolve(json(routes.sessions?.() ?? []))
      }

      if (url.includes('/verification')) {
        return Promise.resolve(json({ configHash: 'h', commands: [] }))
      }

      return Promise.resolve(json(detail))
    }),
  )
  return calls
}

function fakeRealtime() {
  const listeners = new Set<(batch: EventEnvelope[]) => void>()
  const realtime = {
    subscribeProject: () => () => undefined,
    subscribeTicket: () => () => undefined,
    subscribe(listener: (batch: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
  } as unknown as Realtime
  const emit = (batch: EventEnvelope[]) =>
    act(() => {
      for (const l of listeners) {
        l(batch)
      }
    })
  return { realtime, emit }
}

describe('TicketPanel', () => {
  it('has a sticky header with key, serif title, one status chip and Overview · Logs tabs only', async () => {
    stub()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    const title = await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(title).toHaveClass('font-serif', 'text-[18px]')
    expect(screen.getByText('PROJ-1')).toHaveClass('font-mono')
    expect(screen.getAllByRole('tab').map((t) => t.textContent)).toEqual(['Overview', 'Logs'])
    expect(screen.getByRole('tab', { name: 'Overview' })).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByRole('navigation', { name: 'Workflow progress' })).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'Start' })).toHaveLength(1)
  })

  it('opens the Start form from the header Start button, which then hides itself', async () => {
    stub()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(screen.queryByRole('form', { name: 'Start ticket' })).not.toBeInTheDocument()
    fireEvent.click(await screen.findByRole('button', { name: 'Start' }))
    const form = await screen.findByRole('form', { name: 'Start ticket' })
    expect(within(form).getByRole('button', { name: 'Start' })).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'Start' })).toHaveLength(1)
    expect(screen.queryByRole('region', { name: 'Needs your input' })).toBeInTheDocument()
  })

  it('opens the Start form when the board asks to start a Backlog ticket', async () => {
    stub()
    const { rerender } = render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} startRequestKey={0} />)
    await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(screen.queryByRole('form', { name: 'Start ticket' })).not.toBeInTheDocument()
    rerender(<TicketPanel ticketId="t1" projectId="p1" realtime={null} startRequestKey={1} />)
    expect(await screen.findByRole('form', { name: 'Start ticket' })).toBeInTheDocument()
  })

  it('renders "Needs your input" only when the user must act', async () => {
    stub({ workflow: () => workflow({ column: 'implement', substate: 'running', allowedActions: ['cancel', 'changeCode', 'changeScope'] }) })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    await screen.findAllByText('Running')
    expect(screen.queryByRole('region', { name: 'Needs your input' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Start' })).not.toBeInTheDocument()
  })

  it('shows the manual-changes guidance with Run tests and Open terminal actions', async () => {
    const onOpenTerminal = vi.fn()
    stub({
      workflow: () =>
        workflow({ column: 'testing', substate: 'awaitingUser', reason: 'manualChanges', allowedActions: ['runTests', 'changeCode', 'changeScope'] }),
    })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} onOpenTerminal={onOpenTerminal} />)

    const block = await screen.findByRole('region', { name: 'Needs your input' })
    expect(block).toHaveTextContent('Files changed outside an agent step')
    expect(screen.getByRole('button', { name: 'Run tests' })).toBeInTheDocument()
    fireEvent.click(within(block).getByRole('button', { name: 'Open terminal' }))
    expect(onOpenTerminal).toHaveBeenCalledTimes(1)
  })

  it('collapses requirements to four lines with Show more / Show less', async () => {
    stub()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    const section = await screen.findByRole('region', { name: 'Requirements' })
    expect(section.querySelector('.line-clamp-4')).not.toBeNull()
    expect(within(section).queryByText('Email and password')).not.toBeInTheDocument()
    fireEvent.click(within(section).getByRole('button', { name: 'Show more' }))
    expect(within(section).getByText('Email and password')).toBeInTheDocument()
    expect(within(section).getByRole('button', { name: 'Show less' })).toHaveAttribute('aria-expanded', 'true')
    fireEvent.click(within(section).getByRole('button', { name: 'Show less' }))
    expect(within(section).queryByText('Email and password')).not.toBeInTheDocument()
  })

  it('keeps watcher, permissions, versions and technical ids behind Advanced', async () => {
    stub({ workflow: () => workflow({ column: 'implement', substate: 'running', workspacePath: 'C:/wt/PROJ-1', allowedActions: ['cancel'] }) })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    await screen.findAllByText('Running')
    expect(screen.queryByText(/Jira watcher/)).not.toBeInTheDocument()
    expect(screen.queryByText('C:/wt/PROJ-1')).not.toBeInTheDocument()
    expect(screen.queryByText('rev 3')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Advanced' }))
    expect(await screen.findByText('Jira watcher · disabled')).toBeInTheDocument()
    expect(screen.getByText('Agent permissions')).toBeInTheDocument()
    expect(screen.queryByText('Verification commands')).not.toBeInTheDocument()
    expect(screen.getByText('C:/wt/PROJ-1')).toBeInTheDocument()
    expect(screen.getByText('rev 3')).toBeInTheDocument()
    expect(screen.getByRole('region', { name: 'Versions' })).toHaveTextContent('Imported from Jira.')
    expect(screen.getByRole('combobox', { name: 'From version' })).toBeInTheDocument()
  })

  it('offers Push (not "Commit 0 files") at Done when committed work is ahead, and pushes', async () => {
    const calls = stub({
      workflow: () =>
        workflow({ column: 'done', substate: 'idle', workspacePath: 'C:/wt/PROJ-1', workspaceMode: 'worktree', allowedActions: ['runTests', 'changeCode', 'changeScope'] }),
    })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(await screen.findByRole('region', { name: 'Git delivery' })).toBeInTheDocument()
    await waitFor(() => expect(screen.getAllByRole('button', { name: 'Push' }).length).toBeGreaterThan(0))
    expect(screen.queryByRole('button', { name: /^Commit/ })).not.toBeInTheDocument()
    expect(screen.getByText('Done', { selector: 'span span' })).toBeInTheDocument()

    fireEvent.click(screen.getAllByRole('button', { name: 'Push' })[0]!)
    await waitFor(() => expect(calls).toContain('POST /api/tickets/t1/workflow/delivery/push'))
  })

  it('shows Commit in the header at Done only when there are files, and hides Git delivery before Done', async () => {
    let current = workflow({ column: 'codeReview', substate: 'running', workspacePath: 'C:/wt/PROJ-1', allowedActions: ['cancel'] })
    stub({ workflow: () => current, delivery: () => delivery({ status: 'uncommitted', files: [{ path: 'login.ts', kind: 'unstaged' }], commitsToPush: 0 }) })
    const { realtime, emit } = fakeRealtime()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={realtime} />)

    await screen.findAllByText('Running')
    expect(screen.queryByRole('region', { name: 'Git delivery' })).not.toBeInTheDocument()

    current = workflow({ column: 'done', substate: 'idle', workspacePath: 'C:/wt/PROJ-1', workspaceMode: 'worktree', allowedActions: ['runTests'] })
    emit([{ id: 'e1', type: 'WorkflowChanged', at: 1, projectId: 'p1', ticketId: 't1', payload: {} }])
    expect(await screen.findByRole('region', { name: 'Git delivery' })).toBeInTheDocument()
    expect(await screen.findByRole('button', { name: 'Commit' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Commit 1 file' })).toBeInTheDocument()
  })

  it('surfaces Reconnect required in Needs your input after a reauth refresh failure and clears it on reconnect', async () => {
    stub({ refresh: () => json({ error: 'Your Atlassian sign-in expired. Reconnect Jira to continue.', code: 'reauth_required' }, 424) })
    const { realtime, emit } = fakeRealtime()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={realtime} />)

    await screen.findByRole('heading', { name: 'Sign in with email' })
    fireEvent.click(screen.getByRole('button', { name: 'More actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Refresh from Jira' }))
    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Reconnect required — Your Atlassian sign-in expired. Reconnect Jira to continue.')
    expect(alert.className).toContain('text-warning')
    expect(alert.querySelector('svg[aria-hidden="true"]')).not.toBeNull()

    emit([{ id: 'j1', type: 'JiraConnectionChanged', at: 1, payload: { status: 'connected' } }])
    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
  })

  it('shows Reconnect required when the Jira watcher reports it', async () => {
    stub({ watch: () => ({ mode: 'notify', minutes: 5, dailyLimit: 3, outcome: 'Reconnect required', lastCheck: null, nextCheck: null }) })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    const block = await screen.findByRole('region', { name: 'Needs your input' })
    expect(await within(block).findByRole('alert')).toHaveTextContent('Reconnect required')
  })

  it('moves the rare actions into a keyboard-accessible overflow menu', async () => {
    stub({ workflow: () => workflow({ column: 'testing', substate: 'running', allowedActions: ['cancel'] }) })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    await screen.findAllByText('Running')
    const trigger = screen.getByRole('button', { name: 'More actions' })
    expect(trigger).toHaveAttribute('aria-haspopup', 'menu')
    fireEvent.click(trigger)
    const menu = screen.getByRole('menu', { name: 'Ticket actions' })
    const items = within(menu).getAllByRole('menuitem')
    expect(items[0]).toHaveFocus()
    expect(within(menu).getByRole('menuitem', { name: 'Refresh from Jira' })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Cancel step' })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Move back to Implement' })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Remove from board' })).toBeInTheDocument()
    fireEvent.keyDown(menu, { key: 'ArrowDown' })
    expect(items[1]).toHaveFocus()
    fireEvent.keyDown(menu, { key: 'Escape' })
    expect(screen.queryByRole('menu')).not.toBeInTheDocument()
    expect(trigger).toHaveFocus()
  })

  it('shows Open terminal, Hand back to workflow for editing terminal leases, and read-only Open in terminal on review logs', async () => {
    const onOpenTerminal = vi.fn()
    const onResume = vi.fn(async () => undefined)
    const onHandBack = vi.fn(async () => undefined)
    const activeTerminal: TerminalDescriptor = {
      terminalId: 'term-edit',
      projectId: 'p1',
      ticketId: 't1',
      ticketKey: 'PROJ-1',
      provider: 'claudeCode',
      profileId: null,
      model: 'sonnet',
      effort: 'medium',
      role: 'code',
      isReadOnly: false,
      permissionMode: 'acceptEdits',
      cliSessionId: 'cli-1',
      resumedFromSessionId: null,
      workspacePath: 'C:/wt/PROJ-1',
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
    }

    stub({
      workflow: () =>
        workflow({
          column: 'codeReview',
          substate: 'running',
          codeProvider: 'claudeCode',
          reviewProvider: 'codex',
          allowedActions: ['cancel'],
        }),
      sessions: () => [
        {
          id: 'sess-review',
          projectId: 'p1',
          ticketId: 't1',
          provider: 'codex',
          profileId: null,
          model: 'gpt-6.2-sol',
          mode: 'review',
          status: 'completed',
          statusCode: null,
          statusDetail: null,
          lastSeq: 1,
          steering: 'none',
          usage: null,
          createdAt: 2000,
          startedAt: 2000,
          endedAt: 2500,
          queuePosition: null,
          cliSessionId: 'codex-cli-9',
          workflowStep: 'codeReview',
        },
        {
          id: 'sess-code',
          projectId: 'p1',
          ticketId: 't1',
          provider: 'claudeCode',
          profileId: null,
          model: 'sonnet',
          mode: 'write',
          status: 'completed',
          statusCode: null,
          statusDetail: null,
          lastSeq: 1,
          steering: 'none',
          usage: null,
          createdAt: 1000,
          startedAt: 1000,
          endedAt: 1500,
          queuePosition: null,
          cliSessionId: 'claude-cli-4',
          workflowStep: 'implement',
        },
      ],
    })

    render(
      <TicketPanel
        ticketId="t1"
        projectId="p1"
        realtime={null}
        activeTerminal={activeTerminal}
        onOpenTerminal={onOpenTerminal}
        onResumeSessionInTerminal={onResume}
        onHandBackTerminal={onHandBack}
      />,
    )

    const pausedCard = await screen.findByRole('region', { name: 'Workspace paused by terminal' })
    expect(pausedCard).toHaveTextContent('Terminal open · workflow paused')
    fireEvent.click(within(pausedCard).getByRole('button', { name: 'Hand back to workflow' }))
    await waitFor(() => expect(onHandBack).toHaveBeenCalledWith('term-edit'))

    // Switch to Logs tab: both Review agent and Code agent sessions appear with Open in terminal.
    fireEvent.click(screen.getByRole('tab', { name: 'Logs' }))
    const reviewToggle = await screen.findByRole('button', { name: /Codex · Review agent/ })
    expect(screen.getByRole('button', { name: /Claude Code · Code agent/ })).toBeInTheDocument()

    fireEvent.click(reviewToggle)
    expect(screen.getByText('Read-only · does not change the verdict')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Open in terminal' }))
    await waitFor(() =>
      expect(onResume).toHaveBeenCalledWith({
        provider: 'codex',
        role: 'review',
        permissionMode: 'readOnly',
        resumeSessionId: 'sess-review',
        cliSessionId: 'codex-cli-9',
      }),
    )
  })
})
