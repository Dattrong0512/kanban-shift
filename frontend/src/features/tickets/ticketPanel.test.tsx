import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { TicketDetail } from '../jira/jiraApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../agents/terminalApi'
import type { Delivery, StepRun, Workflow } from '../workflow/workflowApi'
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
  budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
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
  detail?: TicketDetail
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

      if (url.endsWith('/workflow/runStep')) {
        return Promise.resolve(json(workflow({ column: 'explain', substate: 'running', allowedActions: ['cancel'] })))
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

      return Promise.resolve(json(routes.detail ?? detail))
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
  it('offers the review CLI login for expired auth and promotes the retry message when restored', async () => {
    let restored = false
    const retry = "You're signed in again. Retry to continue this step."
    const calls = stub({ workflow: () => workflow({
      column: 'codeReview', substate: 'blocked', reason: 'authExpired', codeProvider: 'claudeCode',
      reviewProvider: 'codex', allowedActions: ['retry'], signInRestored: restored, detail: restored ? retry : 'Expired',
    }) })
    const { unmount } = render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Sign in' }))
    expect(calls).toContain('POST /api/providers/codex/login')
    expect(screen.queryByText('authExpired')).not.toBeInTheDocument()
    unmount()
    restored = true
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    expect(await screen.findByText(retry)).toBeVisible()
    expect(screen.queryByRole('button', { name: 'Sign in' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Retry' })).toBeEnabled()
  })

  it('has a sticky header with key, serif title, one status chip and Overview-only body with no tab bar', async () => {
    stub()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    const title = await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(title).toHaveClass('font-serif', 'text-title')
    expect(screen.getByText('PROJ-1')).toHaveClass('font-mono')
    expect(screen.queryAllByRole('tab')).toHaveLength(0)
    expect(screen.getByRole('navigation', { name: 'Workflow progress' })).toBeInTheDocument()
    expect(screen.getAllByRole('button', { name: 'Start' })).toHaveLength(1)
  })

  it('opens the centered Setup Modal Dialog from the header Start button and closes on Escape or Cancel', async () => {
    stub()
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    fireEvent.click(await screen.findByRole('button', { name: 'Start' }))
    const dialog = await screen.findByRole('dialog', { name: /Start PROJ-1/ })
    expect(dialog).toHaveAttribute('aria-modal', 'true')
    const form = within(dialog).getByRole('form', { name: 'Start ticket' })
    expect(within(form).getByRole('button', { name: 'Start Explain' })).toBeInTheDocument()

    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
  })

  it('opens the Setup Modal Dialog when the board asks to start a Backlog ticket', async () => {
    stub()
    const { rerender } = render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} startRequestKey={0} />)
    await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
    rerender(<TicketPanel ticketId="t1" projectId="p1" realtime={null} startRequestKey={1} />)
    const dialog = await screen.findByRole('dialog', { name: /Start PROJ-1/ })
    expect(within(dialog).getByRole('form', { name: 'Start ticket' })).toBeInTheDocument()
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

  it('keeps watcher, Settings permissions link, versions and technical ids behind Advanced without duplicate inline PermissionSettings', async () => {
    const onOpenPermissionsSettings = vi.fn()
    stub({ workflow: () => workflow({ column: 'implement', substate: 'running', workspacePath: 'C:/wt/PROJ-1', allowedActions: ['cancel'] }) })
    render(
      <TicketPanel
        ticketId="t1"
        projectId="p1"
        realtime={null}
        onOpenPermissionsSettings={onOpenPermissionsSettings}
      />,
    )

    await screen.findAllByText('Running')
    expect(screen.queryByText(/Jira watcher/)).not.toBeInTheDocument()
    expect(screen.queryByText('C:/wt/PROJ-1')).not.toBeInTheDocument()
    expect(screen.queryByText('rev 3')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Advanced' }))
    expect(await screen.findByText('Jira watcher · disabled')).toBeInTheDocument()
    expect(screen.getByText('Tools & permissions')).toBeInTheDocument()
    expect(screen.queryByText('Agent permissions')).not.toBeInTheDocument()
    expect(screen.queryByText('Verification commands')).not.toBeInTheDocument()
    expect(screen.getByText('C:/wt/PROJ-1')).toBeInTheDocument()
    expect(screen.getByText('rev 3')).toBeInTheDocument()
    expect(screen.getByRole('region', { name: 'Versions' })).toHaveTextContent('Imported from Jira.')
    expect(screen.getByRole('combobox', { name: 'From version' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Open permissions settings' }))
    expect(onOpenPermissionsSettings).toHaveBeenCalledTimes(1)
  })

  it('shows one quiet activity line per step with a readable status', async () => {
    const onResumeSessionInTerminal = vi.fn()
    const run = (over: Partial<StepRun>): StepRun => ({
      id: 's1',
      step: 'plan',
      attempt: 2,
      revision: 7,
      ticketVersion: 1,
      planVersion: 1,
      status: 'succeeded',
      sessionId: null,
      note: null,
      outcomeCode: null,
      outcomeDetail: 'A long summary of what the plan says.',
      startedAt: Date.now() - 6 * 60_000 - 42_000,
      endedAt: Date.now() - 6 * 60_000,
      openFindings: [],
      findingResponses: [],
      ...over,
    })
    stub({
      workflow: () =>
        workflow({
          column: 'implement',
          substate: 'blocked',
          reason: 'stepFailed',
          allowedActions: ['retry'],
          steps: [
            run({ id: 's3', step: 'implement', status: 'failed', outcomeDetail: 'The CLI stopped.', sessionId: 'sess-3' }),
            run({ id: 's2', step: 'codeReview' }),
            run({ id: 's1' }),
          ],
        }),
    })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} onResumeSessionInTerminal={onResumeSessionInTerminal} />)

    fireEvent.click(await screen.findByRole('button', { name: 'Advanced' }))
    const activity = screen.getByRole('region', { name: 'Activity' })
    const items = within(activity).getAllByRole('listitem')
    expect(items.map((item) => item.textContent)).toEqual([
      'Implement failed6m ago · 42 sThe CLI stopped.',
      'Code Review finished6m ago · 42 s',
      'Plan finished6m ago · 42 s',
    ])

    fireEvent.click(within(activity).getByRole('button', { name: 'Open Implement in terminal' }))
    expect(onResumeSessionInTerminal).toHaveBeenCalledWith(expect.objectContaining({ role: 'code', resumeSessionId: 'sess-3' }))
  })

  it('hides Versions while the ticket has a single version', async () => {
    stub({ detail: { ...detail, version: 1, versions: detail.versions.slice(1) } })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Advanced' }))
    expect(await screen.findByText('Jira watcher · disabled')).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Versions' })).not.toBeInTheDocument()
  })

  it('omits duplicate Git delivery commit/push forms at Done because ChangesPanel owns delivery and PR copy', async () => {
    stub({
      workflow: () =>
        workflow({ column: 'done', substate: 'idle', workspacePath: 'C:/wt/PROJ-1', workspaceMode: 'worktree', allowedActions: ['runTests', 'changeCode', 'changeScope'] }),
    })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(screen.queryByRole('region', { name: 'Git delivery' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /^Commit/ })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Push' })).not.toBeInTheDocument()
  })

  it('suppresses duplicate LiveStepStream when suppressLiveStream is true', async () => {
    stub({
      workflow: () =>
        workflow({
          column: 'implement',
          substate: 'running',
          workspacePath: 'C:/wt/PROJ-1',
          allowedActions: ['cancel'],
          steps: [
            {
              id: 's1',
              step: 'implement',
              attempt: 1,
              revision: 1,
              ticketVersion: 1,
              planVersion: 1,
              status: 'running',
              sessionId: 'sess-live-1',
              note: null,
              outcomeCode: null,
              outcomeDetail: null,
              startedAt: 1000,
              endedAt: null,
              openFindings: [],
              findingResponses: [],
            },
          ],
        }),
    })

    const { rerender } = render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} suppressLiveStream />)
    await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(screen.queryByRole('region', { name: 'Live Implement output' })).not.toBeInTheDocument()

    rerender(<TicketPanel ticketId="t1" projectId="p1" realtime={null} suppressLiveStream={false} />)
    expect(await screen.findByRole('region', { name: 'Live Implement output' })).toBeInTheDocument()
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

  it('offers Run Explain after stopping the editing terminal', async () => {
    const calls = stub({ workflow: () => workflow({ column: 'explain', allowedActions: ['runStep'] }) })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Run Explain' }))
    await waitFor(() => expect(calls).toContain('POST /api/tickets/t1/workflow/runStep'))
  })

  it('explains how to unlock an idle Plan step', async () => {
    stub({ workflow: () => workflow({ column: 'plan', allowedActions: [] }) })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    const run = await screen.findByRole('button', { name: 'Run Plan' })
    expect(run).toBeDisabled()
    expect(run).toHaveAccessibleDescription('Confirm the acceptance criteria first.')
  })

  it('shows Open terminal and Hand back to workflow for editing terminal leases without a right-panel Logs tab', async () => {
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
          waiting: 'workspaceBusy',
          codeProvider: 'claudeCode',
          reviewProvider: 'codex',
          allowedActions: ['cancel'],
        }),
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
    expect(screen.queryByRole('tab', { name: 'Logs' })).not.toBeInTheDocument()
    expect(within(pausedCard).queryByRole('button')).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Open terminal' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Insert ticket brief' }))
    await screen.findByText(/Brief inserted/)
    const post = vi.mocked(fetch).mock.calls.find(([url]) => url === '/api/terminals/term-edit/input')
    expect(JSON.parse(String(post?.[1]?.body)).data).toBe('PROJ-1 — Sign in with email | As a user I want to sign in. | AC-1: Email and password')
    fireEvent.click(screen.getByRole('button', { name: 'Hand back to workflow' }))
    await waitFor(() => expect(onHandBack).toHaveBeenCalledWith('term-edit'))
  })

  it('auto-refreshes a Backlog ticket once when its stored title equals issueKey and Jira is connected', async () => {
    let refreshed = false
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url.endsWith('/workflow/watch')) {
          return Promise.resolve(json({ mode: 'disabled', minutes: 5, dailyLimit: 3, outcome: null, lastCheck: null, nextCheck: null }))
        }

        if (url.endsWith('/refresh')) {
          refreshed = true
          return Promise.resolve(json({ issueKey: 'PROJ-1', outcome: 'updated', ticketId: 't1', version: 2, error: null, errorCode: null }))
        }

        if (url.endsWith('/workflow')) {
          return Promise.resolve(json(workflow()))
        }

        return Promise.resolve(json({ ...detail, title: refreshed ? 'Real Jira summary title' : 'PROJ-1' }))
      }),
    )

    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} jiraConnected />)

    expect(await screen.findByRole('heading', { name: 'Real Jira summary title' })).toBeInTheDocument()
    expect(calls.filter((c) => c === 'POST /api/tickets/t1/refresh')).toHaveLength(1)
  })

  it('renders ApprovalCard inside Needs your input when an Ask-mode session awaits approval and resolves via resolveApproval (B14)', async () => {
    const resolvedRequests: Array<{ url: string; body: unknown }> = []
    let pending = true
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url.endsWith('/workflow/watch')) {
          return Promise.resolve(json({ mode: 'disabled', minutes: 5, dailyLimit: 3, outcome: null, lastCheck: null, nextCheck: null }))
        }

        if (url.endsWith('/workflow')) {
          return Promise.resolve(
            json(
              workflow({
                column: 'implement',
                substate: 'running',
                allowedActions: ['cancel'],
              }),
            ),
          )
        }

        if (url.endsWith('/sessions')) {
          return Promise.resolve(
            json([
              {
                id: 'sess-ask-1',
                projectId: 'p1',
                ticketId: 't1',
                provider: 'claudeCode',
                profileId: null,
                model: 'sonnet',
                mode: 'write',
                status: pending ? 'awaitingApproval' : 'running',
                statusCode: null,
                statusDetail: null,
                lastSeq: 4,
                steering: 'none',
                usage: null,
                createdAt: 1000,
                startedAt: 1001,
                endedAt: null,
                queuePosition: null,
                pendingApproval: pending
                  ? {
                      requestId: 'req-approve-1',
                      toolName: 'Bash',
                      description: 'Run project build',
                      input: { command: 'npm run build' },
                      reason: 'Ask mode requires confirmation before running shell commands.',
                      canRemember: true,
                      createdAt: 1005,
                    }
                  : null,
              },
            ]),
          )
        }

        if (url === '/api/sessions/sess-ask-1/approvals/req-approve-1' && init?.method === 'POST') {
          pending = false
          resolvedRequests.push({ url, body: JSON.parse(String(init.body)) })
          return Promise.resolve(json({ id: 'sess-ask-1', status: 'running' }))
        }

        return Promise.resolve(json(detail))
      }),
    )

    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    const needsInput = await screen.findByRole('region', { name: 'Needs your input' })
    expect(within(needsInput).getByText(/The agent asks to use Bash/)).toBeInTheDocument()
    expect(within(needsInput).getByText('npm run build')).toBeInTheDocument()
    expect(within(needsInput).getByRole('button', { name: 'Allow once' })).toBeInTheDocument()
    expect(within(needsInput).getByRole('button', { name: 'Allow for this ticket' })).toBeInTheDocument()
    expect(within(needsInput).getByRole('button', { name: 'Allow for project' })).toBeInTheDocument()
    expect(within(needsInput).getByRole('button', { name: 'Deny' })).toBeInTheDocument()

    fireEvent.click(within(needsInput).getByRole('button', { name: 'Allow for project' }))

    await waitFor(() =>
      expect(resolvedRequests).toEqual([
        {
          url: '/api/sessions/sess-ask-1/approvals/req-approve-1',
          body: { decision: 'allow', scope: 'project' },
        },
      ]),
    )
    await waitFor(() => expect(screen.queryByText(/The agent asks to use Bash/)).not.toBeInTheDocument())
  })

  it('shows a visible Open in Jira link in the ticket header when jiraUrl is safe, and hides it when missing or unsafe', async () => {
    stub()
    const { unmount } = render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)

    const link = await screen.findByRole('link', { name: 'Open in Jira' })
    expect(link).toHaveAttribute('href', 'https://acme.atlassian.net/browse/PROJ-1')
    expect(link).toHaveAttribute('target', '_blank')
    expect(link).toHaveAttribute('rel', 'noreferrer noopener')
    expect(link).toHaveTextContent('Open in Jira')

    unmount()
    stub({ detail: { ...detail, jiraUrl: null } })
    const { unmount: unmountMissing } = render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(screen.queryByRole('link', { name: 'Open in Jira' })).not.toBeInTheDocument()

    unmountMissing()
    stub({ detail: { ...detail, jiraUrl: 'javascript:alert(1)' } })
    render(<TicketPanel ticketId="t1" projectId="p1" realtime={null} />)
    await screen.findByRole('heading', { name: 'Sign in with email' })
    expect(screen.queryByRole('link', { name: 'Open in Jira' })).not.toBeInTheDocument()
  })
})
