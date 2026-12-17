import { act, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AdditionalCliReadiness, ProviderStatus } from '../../lib/providers'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { Session, SessionDetail, SessionEvent } from '../../lib/sessions'
import { ApprovalMenu } from './ApprovalMenu'
import { ChatPanel } from './ChatPanel'
import { applyEvent, fromDetail, timeline, type ChatState } from './chatState'
import { useTicketSession } from './useTicketSession'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const session = (over: Partial<Session> = {}): Session => ({
  id: 's1',
  projectId: 'p1',
  ticketId: 't1',
  provider: 'claudeCode',
  profileId: null,
  model: 'sonnet',
  mode: 'ask',
  status: 'running',
  statusCode: null,
  statusDetail: null,
  lastSeq: 1,
  steering: 'queued',
  usage: null,
  createdAt: 1,
  startedAt: 1,
  endedAt: null,
  queuePosition: null,
  ...over,
})

const detail = (over: Partial<SessionDetail> = {}): SessionDetail => ({
  session: session(),
  messages: [{ id: 'm1', seq: 1, seqLast: 1, role: 'user', content: 'Explain login', status: 'complete', createdAt: 1, completedAt: 1 }],
  events: [],
  ...over,
})

const ev = (seq: number, type: string, data: Record<string, unknown> = {}): SessionEvent => ({ seq, type, at: seq, data })

function apply(state: ChatState, ...events: SessionEvent[]) {
  let next = state

  for (const e of events) {
    const r = applyEvent(next, e)

    if (r === 'gap') {
      throw new Error('unexpected gap')
    }

    next = r
  }

  return next
}

describe('chatState', () => {
  it('streams deltas into one assistant message, then completes it', () => {
    const s = apply(
      fromDetail(detail()),
      ev(2, 'delta', { messageId: 'a1', text: 'Hel' }),
      ev(3, 'delta', { messageId: 'a1', text: 'lo' }),
      ev(4, 'message', { messageId: 'a1', text: 'Hello' }),
      ev(5, 'status', { status: 'idle' }),
    )
    const assistant = s.detail.messages.filter((m) => m.role === 'assistant')
    expect(assistant).toHaveLength(1)
    expect(assistant[0]).toMatchObject({ content: 'Hello', status: 'complete', seq: 2 })
    expect(s.detail.session.status).toBe('idle')
    expect(s.lastSeq).toBe(5)
    // Transient stream events never land in the persisted event list.
    expect(s.detail.events.map((e) => e.type)).toEqual(['status'])
  })

  it('ignores duplicates and reports a gap when a seq is missing', () => {
    const s = apply(fromDetail(detail()), ev(2, 'delta', { messageId: 'a1', text: 'x' }))
    expect(applyEvent(s, ev(2, 'delta', { messageId: 'a1', text: 'x' }))).toBe(s)
    expect(applyEvent(s, ev(4, 'delta', { messageId: 'a1', text: 'y' }))).toBe('gap')
  })

  it('tracks queued user messages until they are sent', () => {
    let s = apply(fromDetail(detail()), ev(2, 'userMessage', { messageId: 'u2', text: 'then summarise', status: 'queued' }))
    expect(s.detail.messages.find((m) => m.id === 'u2')?.status).toBe('queued')
    s = apply(s, ev(3, 'userMessageSent', { messageId: 'u2' }))
    expect(s.detail.messages.find((m) => m.id === 'u2')?.status).toBe('complete')
  })

  it('merges tool start/complete and approval request/resolution in the timeline', () => {
    const d = detail({
      events: [
        ev(2, 'toolStarted', { callId: 'c1', name: 'Read', input: { file_path: 'README.md' } }),
        ev(3, 'toolCompleted', { callId: 'c1', output: '# readme', isError: false }),
        ev(4, 'approvalRequested', { requestId: 'r1', toolName: 'Bash', input: { command: 'npm test' } }),
        ev(5, 'approvalResolved', { requestId: 'r1', decision: 'deny' }),
        ev(6, 'turnCompleted', { status: 'interrupted' }),
      ],
    })
    const items = timeline(d)
    expect(items.map((i) => i.kind)).toEqual(['message', 'tool', 'approval', 'notice'])
    expect(items[1]).toMatchObject({ name: 'Read', output: '# readme', isError: false })
    expect(items[2]).toMatchObject({ toolName: 'Bash', decision: 'deny' })
  })

  it('shows policy denials as notices and the reach of an allow (D15)', () => {
    const d = detail({
      events: [
        ev(2, 'policyDenied', { requestId: 'p1', toolName: 'Bash', input: { command: 'git push' }, reason: 'Agents may never run git push.' }),
        ev(3, 'approvalRequested', { requestId: 'r1', toolName: 'Bash', input: { command: 'make deploy' }, reason: '`make deploy` needs your approval.', canRemember: true }),
        ev(4, 'approvalResolved', { requestId: 'r1', decision: 'allow', scope: 'project' }),
      ],
    })
    const items = timeline(d)
    expect(items[1]).toMatchObject({ kind: 'notice', tone: 'policy', text: 'Blocked by the permission policy: git push. Agents may never run git push.' })
    expect(items[2]).toMatchObject({ kind: 'approval', canRemember: true, decision: 'allow', scope: 'project', reason: '`make deploy` needs your approval.' })
  })
})

const claude: ProviderStatus = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: true,
  executablePath: 'C:\\bin\\claude.exe',
  pathOverridden: false,
  version: '2.0.1',
  verifiedVersion: '2.0.1',
  versionVerified: true,
  auth: { state: 'loggedIn', method: 'subscription', plan: 'pro', account: null, detail: null, checkedAt: 1 },
  models: [],
  profiles: [],
  loginCommand: 'claude auth login',
  installHint: '',
  sandboxStatus: null,
  detectedAt: 1,
}

const createGeminiReadiness = (overrides: Partial<AdditionalCliReadiness> = {}): AdditionalCliReadiness => ({
  kind: 'geminiCli',
  name: 'Gemini CLI',
  installed: true,
  version: '0.73.0',
  verifiedVersion: '0.73.0',
  versionVerified: true,
  jsonEvents: true,
  planMode: true,
  readyForAsk: true,
  allowedModes: ['ask'],
  blockedReason: null,
  writeBlockedReason: 'The CLI cannot request host approval before executing tools.',
  capabilities: {
    streaming: true,
    resume: true,
    liveSteering: 'none',
    interrupt: true,
    readOnly: true,
    approvalRequests: false,
    strictMcp: true,
    nativeStructuredOutput: false,
  },
  ...overrides,
})

describe('ChatPanel', () => {
  it('starts an Ask session with the ready agent on Ctrl+Enter', async () => {
    const bodies: Record<string, unknown> = {}
    let started = false
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (init?.body) {
        bodies[url] = JSON.parse(String(init.body))
      }

      if (url === '/api/providers') {
        return Promise.resolve(json([claude, { ...claude, kind: 'codex', displayName: 'Codex', installed: false }]))
      }

      if (url === '/api/tickets/t1/sessions' && init?.method === 'POST') {
        started = true
        return Promise.resolve(json(session({ status: 'queued' })))
      }

      if (url === '/api/tickets/t1/sessions') {
        return Promise.resolve(json(started ? [session()] : []))
      }

      return Promise.resolve(json(detail()))
    })
    vi.stubGlobal('fetch', fetchMock)
    render(<ChatPanel ticketId="t1" realtime={null} />)

    expect(await screen.findByText('Ask the agent about this ticket')).toBeInTheDocument()
    const agent = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agent).toHaveValue('claudeCode'))
    expect(screen.queryByRole('option', { name: 'Codex' })).not.toBeInTheDocument()

    const input = screen.getByLabelText('Message to the agent')
    fireEvent.change(input, { target: { value: 'Explain login' } })
    fireEvent.keyDown(input, { key: 'Enter', ctrlKey: true })

    await waitFor(() => expect(bodies['/api/tickets/t1/sessions']).toEqual({ provider: 'claudeCode', mode: 'ask', text: 'Explain login' }))
    expect(await screen.findByText('Explain login')).toBeInTheDocument()
    expect(screen.getByText('Working')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Interrupt/ })).toBeInTheDocument()
    // Claude cannot steer a running turn: the composer offers Queue and Stop & send, never a fake "Steer".
    expect(screen.getByRole('button', { name: /Queue/ })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Stop & send/ })).toBeInTheDocument()
  })

  it('renders user bubble, unboxed warm-paper agent reply, and collapsed tool call expandable to arguments and ANSI output', async () => {
    const rich = detail({
      session: session({ status: 'idle' }),
      messages: [
        { id: 'm1', seq: 1, seqLast: 1, role: 'user', content: 'Check README', status: 'complete', createdAt: 1, completedAt: 1 },
        { id: 'm2', seq: 4, seqLast: 4, role: 'assistant', content: '\u001b[32mREADME looks good.\u001b[0m', status: 'complete', createdAt: 4, completedAt: 4 },
      ],
      events: [
        ev(2, 'toolStarted', { callId: 'c1', name: 'Read', input: { file_path: 'README.md', offset: 1 } }),
        ev(3, 'toolCompleted', { callId: 'c1', output: '\u001b[32mOK\u001b[0m line 1', isError: false }),
      ],
    })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([rich.session]))
        }

        return Promise.resolve(json(rich))
      }),
    )

    render(<ChatPanel ticketId="t1" realtime={null} />)

    const userBubble = await screen.findByText('Check README')
    expect(userBubble).toHaveClass('rounded-[16px]', 'bg-muted')

    const assistantText = screen.getByText('README looks good.')
    const assistantItem = assistantText.closest('li')
    expect(assistantItem).not.toHaveClass('bg-muted')
    expect(assistantItem).not.toHaveClass('border')

    const toolTrigger = screen.getByRole('button', { name: /Read.*README\.md/ })
    expect(toolTrigger).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Arguments')).not.toBeInTheDocument()
    expect(screen.queryByText('line 1')).not.toBeInTheDocument()

    fireEvent.click(toolTrigger)
    expect(toolTrigger).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('Arguments')).toBeInTheDocument()
    expect(screen.getByText(/"offset": 1/)).toBeInTheDocument()
    expect(screen.getByText('OK')).toHaveClass('text-success')
  })

  it('shows a pending approval and sends the decision', async () => {
    const posted: string[] = []
    const awaiting = detail({
      session: session({ status: 'awaitingApproval', provider: 'codex', steering: 'inject' }),
      events: [ev(2, 'approvalRequested', { requestId: 'r1', toolName: 'Bash', input: { command: 'npm test' } })],
    })
    const fetchMock = vi.fn((url: string, init?: RequestInit) => {
      if (init?.method === 'POST') {
        posted.push(`${url} ${String(init.body)}`)
      }

      if (url === '/api/providers') {
        return Promise.resolve(json([claude]))
      }

      if (url === '/api/tickets/t1/sessions') {
        return Promise.resolve(json([awaiting.session]))
      }

      return Promise.resolve(json(awaiting))
    })
    vi.stubGlobal('fetch', fetchMock)
    render(<ChatPanel ticketId="t1" realtime={null} />)

    expect(await screen.findByText('Needs approval')).toBeInTheDocument()
    expect(screen.getByText('npm test')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Steer/ })).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Allow for project' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Deny/ }))
    await waitFor(() => expect(posted).toContain('/api/sessions/s1/approvals/r1 {"decision":"deny"}'))
  })

  it('shows provider quota inside the session options menu and prefers the latest streamed report over the saved one (D5)', async () => {
    const saved = { windows: [{ name: '5h', usedPercent: 10, resetsAt: null, limited: false }], limited: false, resetsAt: null, usingOverage: false, plan: null, updatedAt: 1 }
    const live = detail({
      session: session({ status: 'idle' }),
      events: [ev(2, 'quota', { provider: 'claudeCode', quota: { ...saved, windows: [{ name: '5h', usedPercent: 64, resetsAt: null, limited: false }] } })],
    })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([{ ...claude, quota: saved }]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([live.session]))
        }

        return Promise.resolve(json(live))
      }),
    )
    render(<ChatPanel ticketId="t1" realtime={null} />)

    const menuButton = await screen.findByRole('button', { name: 'Session options' })
    expect(screen.queryByLabelText('5h window 64% used')).not.toBeInTheDocument()
    fireEvent.click(menuButton)
    expect(await screen.findByLabelText('5h window 64% used')).toBeInTheDocument()
  })

  it('moves a queued session to the front with Run next (D17)', async () => {
    const posted: string[] = []
    const queued = detail({ session: session({ status: 'queued', queuePosition: 2 }) })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.method === 'POST') {
          posted.push(url)
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([queued.session]))
        }

        return Promise.resolve(json(queued))
      }),
    )
    render(<ChatPanel ticketId="t1" realtime={null} />)

    fireEvent.click(await screen.findByRole('button', { name: /Run next/ }))
    await waitFor(() => expect(posted).toContain('/api/sessions/s1/run-next'))
  })

  it('remembers an allow for the ticket or the project when the policy can', async () => {
    const posted: string[] = []
    const awaiting = detail({
      session: session({ status: 'awaitingApproval' }),
      events: [ev(2, 'approvalRequested', { requestId: 'r1', toolName: 'Bash', input: { command: 'make deploy' }, reason: 'Needs approval.', canRemember: true })],
    })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.method === 'POST') {
          posted.push(`${url} ${String(init.body)}`)
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([awaiting.session]))
        }

        return Promise.resolve(json(awaiting))
      }),
    )
    render(<ChatPanel ticketId="t1" realtime={null} />)

    expect(await screen.findByText('Needs approval.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Allow for project' }))
    await waitFor(() => expect(posted).toContain('/api/sessions/s1/approvals/r1 {"decision":"allow","scope":"project"}'))
    expect(screen.getByRole('button', { name: 'Allow for this ticket' })).toBeInTheDocument()
  })

  it('offers segmented pill modes once the ticket is in the workflow, supports Alt+M, holds Ask during a read-only step and sends Change code as a workflow request', async () => {
    const bodies: Record<string, unknown> = {}
    const review = session({ mode: 'review', status: 'running' })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(String(init.body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/workflow') {
          return Promise.resolve(json({ ticketId: 't1', projectId: 'p1', column: 'planReview', substate: 'running', allowedActions: [] }))
        }

        if (url === '/api/tickets/t1/workflow/changeCode') {
          return Promise.resolve(json({ ticketId: 't1', projectId: 'p1', column: 'implement', substate: 'running', allowedActions: [] }))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([review]))
        }

        return Promise.resolve(json(detail({ session: review })))
      }),
    )
    render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)

    const askRadio = await screen.findByRole('radio', { name: 'Ask' })
    const changeCodeRadio = screen.getByRole('radio', { name: 'Change code' })
    const changeScopeRadio = screen.getByRole('radio', { name: 'Change scope' })
    expect(askRadio).toHaveAttribute('aria-checked', 'true')
    expect(screen.getByText(/Review \(read-only\)/)).toBeInTheDocument()

    const input = screen.getByLabelText('Message to the agent')
    fireEvent.change(input, { target: { value: 'Use OAuth' } })
    expect(screen.getByText(/The Plan Review step is running/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Queue/ })).toBeDisabled()

    // Alt+M cycles Ask -> Change code -> Change scope -> Ask.
    fireEvent.keyDown(input, { key: 'm', altKey: true })
    expect(changeCodeRadio).toHaveAttribute('aria-checked', 'true')
    fireEvent.keyDown(input, { key: 'm', altKey: true })
    expect(changeScopeRadio).toHaveAttribute('aria-checked', 'true')
    fireEvent.keyDown(input, { key: 'm', altKey: true })
    expect(askRadio).toHaveAttribute('aria-checked', 'true')

    fireEvent.click(changeCodeRadio)
    const send = screen.getByRole('button', { name: 'Change code' })
    expect(send).toBeEnabled()
    fireEvent.click(send)
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/changeCode']).toEqual({ text: 'Use OAuth' }))
    await waitFor(() => expect(askRadio).toHaveAttribute('aria-checked', 'true'))
  })

  it('only applies a completed Ask answer after review and explicit confirmation, stripping ANSI escapes', async () => {
    const posts: unknown[] = []
    const ask = session({ status: 'idle' })
    vi.stubGlobal(
      'fetch',
      vi.fn(async (url: string, init: RequestInit) => {
        if (init.method === 'POST') {
          posts.push([url, JSON.parse(String(init.body))])
        }

        if (url.endsWith('/providers')) {
          return json([claude])
        }

        if (url.endsWith('/workflow') || url.endsWith('/changeCode')) {
          return json({ column: 'done', substate: 'idle', allowedActions: ['changeCode'] })
        }

        if (url.endsWith('/sessions')) {
          return json([ask])
        }

        return json(
          detail({
            session: ask,
            messages: [{ ...detail().messages[0]!, content: '\u001b[1mAdd login validation\u001b[0m', role: 'assistant' }],
          }),
        )
      }),
    )
    render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)
    fireEvent.click(await screen.findByRole('button', { name: 'Apply as code change' }))
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(posts).toEqual([])
    fireEvent.click(screen.getByRole('button', { name: 'Apply as code change' }))
    fireEvent.change(screen.getByDisplayValue('Add login validation'), { target: { value: 'Validate email' } })
    fireEvent.click(screen.getByRole('button', { name: 'Confirm code change' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(posts).toEqual([['/api/tickets/t1/workflow/changeCode', { text: 'Validate email' }]])
  })

  it('shows an earlier session read-only when picked in the session options menu', async () => {
    const latest = session({ id: 's2', status: 'idle', mode: 'ask', createdAt: 2 })
    const older = session({ id: 's1', status: 'completed', mode: 'write', createdAt: 1 })
    const loaded: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([latest, older]))
        }

        if (url.startsWith('/api/sessions/')) {
          const id = url.split('/').pop()!
          loaded.push(id)
          return Promise.resolve(
            json(
              detail({
                session: id === 's1' ? older : latest,
                messages: [{ id: `m-${id}`, seq: 1, seqLast: 1, role: 'user', content: `message of ${id}`, status: 'complete', createdAt: 1, completedAt: 1 }],
              }),
            ),
          )
        }

        return Promise.resolve(json({}, 404))
      }),
    )
    render(<ChatPanel ticketId="t1" realtime={null} />)

    expect(await screen.findByText('message of s2')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Session options' }))
    const olderItem = await screen.findByRole('menuitemradio', { name: /^#1 · Workflow step/ })
    fireEvent.click(olderItem)

    expect(await screen.findByText('message of s1')).toBeInTheDocument()
    expect(loaded).toContain('s1')
    expect(screen.getAllByText(/Viewing an earlier session/).length).toBeGreaterThan(0)
    fireEvent.change(screen.getByLabelText('Message to the agent'), { target: { value: 'hi' } })
    expect(screen.getByRole('button', { name: /Continue|Send|Ask/ })).toBeDisabled()
  })

  it('defaults to an older active resumed session and keeps live controls enabled even when selected manually (R2-12)', async () => {
    const newerCompletedReview = session({ id: 's2-review', status: 'completed', mode: 'review', createdAt: 200 })
    const olderResumedImplement = session({
      id: 's1-impl',
      status: 'running',
      mode: 'write',
      approvalMode: 'autoEdits',
      createdAt: 100,
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([newerCompletedReview, olderResumedImplement]))
        }

        if (url === '/api/sessions/s1-impl') {
          return Promise.resolve(
            json(
              detail({
                session: olderResumedImplement,
                messages: [{ id: 'm-impl', seq: 1, seqLast: 1, role: 'user', content: 'Resumed implement run', status: 'complete', createdAt: 100, completedAt: 100 }],
              }),
            ),
          )
        }

        if (url === '/api/sessions/s2-review') {
          return Promise.resolve(
            json(
              detail({
                session: newerCompletedReview,
                messages: [{ id: 'm-review', seq: 1, seqLast: 1, role: 'user', content: 'Completed review run', status: 'complete', createdAt: 200, completedAt: 200 }],
              }),
            ),
          )
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)

    // Defaults to the active resumed session, not the newer completed review.
    expect(await screen.findByText('Resumed implement run')).toBeInTheDocument()
    expect(screen.getByText('Working')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Interrupt/ })).toBeEnabled()
    expect(screen.getByRole('button', { name: /End session/ })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Approval level' })).toBeEnabled()
    expect(screen.queryByText(/Viewing an earlier session/)).not.toBeInTheDocument()

    const input = screen.getByLabelText('Message to the agent')
    fireEvent.change(input, { target: { value: 'Follow-up tweak' } })
    expect(screen.getByRole('button', { name: /Queue/ })).toBeEnabled()

    // Manually selecting the active resumed session from history keeps controls live.
    fireEvent.click(screen.getByRole('button', { name: 'Session options' }))
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /#1 · Workflow step/ }))
    expect(await screen.findByText('Resumed implement run')).toBeInTheDocument()
    expect(screen.queryByText(/Viewing an earlier session/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Interrupt/ })).toBeEnabled()
    expect(screen.getByRole('button', { name: 'Approval level' })).toBeEnabled()
    expect(screen.getByRole('button', { name: /Queue/ })).toBeEnabled()

    // Selecting the completed review session enters read-only view until returning to Latest session.
    fireEvent.click(screen.getByRole('button', { name: 'Session options' }))
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /#2 · Review/ }))
    expect(await screen.findByText('Completed review run')).toBeInTheDocument()
    expect(screen.getAllByText(/Viewing an earlier session/).length).toBeGreaterThan(0)
    expect(screen.getByRole('button', { name: 'Approval level' })).toBeDisabled()

    fireEvent.click(screen.getByRole('button', { name: 'Latest session' }))
    expect(await screen.findByText('Resumed implement run')).toBeInTheDocument()
    expect(screen.queryByText(/Viewing an earlier session/)).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Queue/ })).toBeEnabled()
  })

  it('starts a fresh Ask session instead of resuming an ended review or write workflow session (D8)', async () => {
    for (const endedMode of ['review', 'write'] as const) {
      const posts: { url: string; body: unknown }[] = []
      const ended = session({ id: `s-${endedMode}`, mode: endedMode, status: 'completed', provider: 'claudeCode' })
      vi.stubGlobal(
        'fetch',
        vi.fn((url: string, init?: RequestInit) => {
          if (init?.method === 'POST') {
            posts.push({ url, body: init.body ? JSON.parse(String(init.body)) : null })
            return Promise.resolve(json(session({ id: 's-ask', mode: 'ask', status: 'queued' })))
          }

          if (url === '/api/providers') {
            return Promise.resolve(json([claude]))
          }

          if (url === '/api/tickets/t1/sessions') {
            return Promise.resolve(json([ended]))
          }

          if (url === '/api/tickets/t1/workflow') {
            return Promise.resolve(json({ ticketId: 't1', projectId: 'p1', column: 'done', substate: 'idle', allowedActions: ['changeCode'] }))
          }

          return Promise.resolve(json(detail({ session: ended })))
        }),
      )

      const { unmount } = render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)
      const agent = await screen.findByRole('combobox', { name: /Agent/ })
      await waitFor(() => expect(agent).toHaveValue('claudeCode'))

      const askButton = screen.getByRole('button', { name: 'Ask' })
      expect(screen.queryByRole('button', { name: 'Continue' })).not.toBeInTheDocument()

      fireEvent.change(screen.getByLabelText('Message to the agent'), { target: { value: 'Explain login.txt' } })
      fireEvent.click(askButton)

      await waitFor(() =>
        expect(posts).toContainEqual({
          url: '/api/tickets/t1/sessions',
          body: { provider: 'claudeCode', mode: 'ask', text: 'Explain login.txt' },
        }),
      )
      expect(posts.some((p) => p.url.includes(`/api/sessions/${ended.id}/messages`))).toBe(false)
      unmount()
    }
  })

  it('continues an ended Ask session when using the same provider', async () => {
    const posts: { url: string; body: unknown }[] = []
    const endedAsk = session({ id: 's-ask-1', mode: 'ask', status: 'completed', provider: 'claudeCode' })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.method === 'POST') {
          posts.push({ url, body: init.body ? JSON.parse(String(init.body)) : null })
          return Promise.resolve(json(endedAsk))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([endedAsk]))
        }

        return Promise.resolve(json(detail({ session: endedAsk })))
      }),
    )

    render(<ChatPanel ticketId="t1" realtime={null} />)
    const agent = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agent).toHaveValue('claudeCode'))

    const continueButton = screen.getByRole('button', { name: 'Continue' })
    fireEvent.change(screen.getByLabelText('Message to the agent'), { target: { value: 'Follow up' } })
    fireEvent.click(continueButton)

    await waitFor(() =>
      expect(posts).toContainEqual({
        url: '/api/sessions/s-ask-1/messages',
        body: { text: 'Follow up', delivery: 'queue' },
      }),
    )
  })

  it('refreshes provider quota on ProviderChanged and surfaces Rate limited badge and Usage limit reached without page reload (D5)', async () => {
    const listeners = new Set<(batch: EventEnvelope[]) => void>()
    const realtime = {
      subscribeTicket: () => () => undefined,
      subscribeProject: () => () => undefined,
      subscribe(listener: (batch: EventEnvelope[]) => void) {
        listeners.add(listener)
        return () => {
          listeners.delete(listener)
        }
      },
      onStatus: () => () => undefined,
    } as unknown as Realtime

    let currentProvider: ProviderStatus = {
      ...claude,
      quota: { windows: [{ name: '5h', usedPercent: 39, resetsAt: null, limited: false }], limited: false, resetsAt: null, usingOverage: false, plan: null, updatedAt: 10 },
    }
    const rateLimitedSession = session({ status: 'failed', statusCode: 'rate_limited', statusDetail: "The provider's usage limit was reached." })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([currentProvider]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([rateLimitedSession]))
        }

        return Promise.resolve(json(detail({ session: rateLimitedSession })))
      }),
    )

    render(<ChatPanel ticketId="t1" realtime={realtime} />)
    expect(await screen.findByText('Rate limited')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Session options' }))
    expect(await screen.findByLabelText('5h window 39% used')).toBeInTheDocument()
    fireEvent.keyDown(document, { key: 'Escape' })

    currentProvider = {
      ...claude,
      quota: { windows: [{ name: '5h', usedPercent: 100, resetsAt: 2_000_000_000_000, limited: true }], limited: true, resetsAt: 2_000_000_000_000, usingOverage: false, plan: null, updatedAt: 20 },
    }
    act(() => {
      for (const listener of listeners) {
        listener([{ id: 'ev-p1', type: 'ProviderChanged', at: 20, payload: { kind: 'claudeCode' } }])
      }
    })

    expect(await screen.findByText(/Usage limit reached/)).toBeInTheDocument()
  })

  it('shows active approval level as icon + text in chat header and updates on approvalModeChanged events', async () => {
    const writeSession = session({ id: 's-write', mode: 'write', status: 'running', approvalMode: 'autoEdits' })
    const initial = detail({ session: writeSession })
    const updated = apply(fromDetail(initial), ev(2, 'approvalModeChanged', { approvalMode: 'autoEdits', pendingApprovalMode: 'fullAccess', pending: true }))
    expect(updated.detail.session.approvalMode).toBe('autoEdits')
    expect(updated.detail.session.pendingApprovalMode).toBe('fullAccess')

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([writeSession]))
        }

        if (url === '/api/sessions/s-write') {
          return Promise.resolve(json(initial))
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    render(<ChatPanel ticketId="t1" realtime={null} />)
    const header = (await screen.findByText('Working')).closest('header')!
    expect(header).toHaveTextContent('Auto-approve edits')
    expect(header.querySelector('svg')).not.toBeNull()
  })

  it('renders only provider-supported approval levels, updates on provider switch, supports keyboard navigation, and confirms Full access once per project', async () => {
    const requests: Array<{ method: string; url: string; body: unknown }> = []
    let fullAccessConfirmed = false
    let claudeDefault = 'ask'

    const geminiReady = createGeminiReadiness({ supportedApprovalModes: ['readOnly'] })

    const approvalPayload = () => ({
      projectId: 'p1',
      fullAccessConfirmed,
      fullAccessConfirmedAt: fullAccessConfirmed ? 1000 : null,
      providers: [
        { provider: 'claudeCode', approvalMode: claudeDefault, supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: 1000 },
        { provider: 'codex', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
        { provider: 'geminiCli', approvalMode: 'readOnly', supportedModes: ['readOnly'], updatedAt: null },
      ],
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = init?.method ?? 'GET'
        const body = init?.body ? JSON.parse(String(init.body)) : null
        requests.push({ method, url, body })

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiReady]))
        }

        if (url === '/api/projects/p1/approval-modes') {
          return Promise.resolve(json(approvalPayload()))
        }

        if (url === '/api/projects/p1/approval-modes/claudeCode' && method === 'PUT') {
          const next = body as { approvalMode: string; confirmFullAccess?: boolean }
          claudeDefault = next.approvalMode

          if (next.confirmFullAccess) {
            fullAccessConfirmed = true
          }

          return Promise.resolve(json(approvalPayload()))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([]))
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)

    const agentSelect = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agentSelect).toHaveValue('claudeCode'))

    // Keyboard open with Enter and Arrow navigation + Escape close.
    const approvalButton = screen.getByRole('button', { name: 'Approval level' })
    expect(approvalButton).toHaveTextContent('Ask every time')
    fireEvent.keyDown(approvalButton, { key: 'Enter' })

    const menu = await screen.findByRole('menu', { name: 'Approval level options' })
    const items = Array.from(menu.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]'))
    expect(items.map((el) => el.textContent)).toEqual([
      expect.stringContaining('Ask every time'),
      expect.stringContaining('Auto-approve edits'),
      expect.stringContaining('Full access'),
    ])
    items[0]!.focus()
    fireEvent.keyDown(menu, { key: 'ArrowDown' })
    expect(document.activeElement).toBe(items[1])
    fireEvent.keyDown(menu, { key: 'ArrowDown' })
    expect(document.activeElement).toBe(items[2])
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('menu', { name: 'Approval level options' })).not.toBeInTheDocument()
    expect(document.activeElement).toBe(approvalButton)

    // Selecting Full access for the first time on this project opens the risk confirmation dialog.
    fireEvent.keyDown(approvalButton, { key: ' ' })
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /Full access/ }))
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent(/git commit/)
    expect(dialog).toHaveTextContent(/git push/)

    // Cancelling does not persist Full access.
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(requests.some((r) => r.method === 'PUT')).toBe(false)

    // Confirming persists Full access with confirmFullAccess: true.
    fireEvent.click(approvalButton)
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /Full access/ }))
    fireEvent.click(await screen.findByRole('button', { name: 'Enable Full access' }))

    await waitFor(() =>
      expect(requests).toContainEqual({
        method: 'PUT',
        url: '/api/projects/p1/approval-modes/claudeCode',
        body: { approvalMode: 'fullAccess', confirmFullAccess: true },
      }),
    )
    await waitFor(() => expect(approvalButton).toHaveTextContent('Full access'))

    // Switching to Auto-approve edits and back to Full access on the SAME project does NOT re-open the confirmation dialog.
    fireEvent.click(approvalButton)
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /Auto-approve edits/ }))
    await waitFor(() => expect(approvalButton).toHaveTextContent('Auto-approve edits'))

    fireEvent.click(approvalButton)
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /Full access/ }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    await waitFor(() => expect(approvalButton).toHaveTextContent('Full access'))

    // Switching provider to Gemini CLI updates the approval menu to show ONLY Read only.
    fireEvent.change(agentSelect, { target: { value: 'geminiCli' } })
    await waitFor(() => expect(approvalButton).toHaveTextContent('Read only'))
    fireEvent.click(approvalButton)
    const geminiMenu = await screen.findByRole('menu', { name: 'Approval level options' })
    const geminiItems = Array.from(geminiMenu.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]'))
    expect(geminiItems).toHaveLength(1)
    expect(geminiItems[0]).toHaveTextContent('Read only')
  })

  it('patches an active write session approval level without restarting the running turn', async () => {
    const patches: Array<{ url: string; body: unknown }> = []
    let currentSession = session({ id: 's-live', mode: 'write', status: 'running', approvalMode: 'ask', pendingApprovalMode: null })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.method === 'PATCH') {
          const body = JSON.parse(String(init.body)) as { approvalMode: 'ask' | 'autoEdits' | 'fullAccess' | 'readOnly' }
          patches.push({ url, body })
          currentSession = { ...currentSession, pendingApprovalMode: body.approvalMode }
          return Promise.resolve(json(currentSession))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([currentSession]))
        }

        if (url === '/api/sessions/s-live') {
          return Promise.resolve(json(detail({ session: currentSession })))
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)
    const approvalButton = await screen.findByRole('button', { name: 'Approval level' })
    expect(approvalButton).toHaveTextContent('Ask every time')

    fireEvent.click(approvalButton)
    fireEvent.click(await screen.findByRole('menuitemradio', { name: /Auto-approve edits/ }))

    await waitFor(() =>
      expect(patches).toContainEqual({
        url: '/api/sessions/s-live/approval-mode',
        body: { approvalMode: 'autoEdits', confirmFullAccess: false },
      }),
    )
    await waitFor(() => expect(approvalButton).toHaveTextContent('Auto-approve edits'))
    expect(approvalButton).toHaveTextContent('(next turn)')
  })

  it('shows Sign-in expired badge and Re-login button invoking official CLI login on auth_expired (D5)', async () => {
    const posts: string[] = []
    const expired = session({ status: 'failed', statusCode: 'auth_expired', statusDetail: 'Your provider sign-in expired.' })
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.method === 'POST') {
          posts.push(url)
          return Promise.resolve(json({ opened: true }))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([expired]))
        }

        return Promise.resolve(json(detail({ session: expired })))
      }),
    )

    render(<ChatPanel ticketId="t1" realtime={null} />)
    expect(await screen.findByText('Sign-in expired')).toBeInTheDocument()
    const relogin = screen.getByRole('button', { name: 'Re-login' })
    fireEvent.click(relogin)

    await waitFor(() => expect(posts).toContain('/api/providers/claudeCode/login'))
    expect(await screen.findByText(/official login command/)).toBeInTheDocument()
  })

  it('lists ready Gemini CLI as Ask only and displays Write mode blocked reason', async () => {
    const geminiReady = createGeminiReadiness()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiReady]))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([]))
        }

        return Promise.resolve(json({}, 404))
      }),
    )
    render(<ChatPanel ticketId="t1" realtime={null} />)

    const agent = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agent).toHaveValue('geminiCli'))
    expect(screen.getByRole('option', { name: 'Gemini CLI (Ask only)' })).toBeInTheDocument()
    expect(screen.getByText(/Write mode — Blocked: The CLI cannot request host approval/)).toBeInTheDocument()
  })

  it('refreshes the Agent selector and Blocked warnings live when ProviderChanged arrives', async () => {
    const listeners = new Set<(batch: EventEnvelope[]) => void>()
    const fakeRealtime = {
      subscribe: (listener: (batch: EventEnvelope[]) => void) => {
        listeners.add(listener)
        return () => {
          listeners.delete(listener)
        }
      },
      subscribeProject: () => () => undefined,
      subscribeTicket: () => () => undefined,
      onStatus: () => () => undefined,
    } as unknown as Realtime
    const emit = (batch: EventEnvelope[]) => {
      act(() => {
        for (const listener of listeners) {
          listener(batch)
        }
      })
    }

    const geminiBlocked = createGeminiReadiness({
      planMode: false,
      readyForAsk: false,
      allowedModes: [],
      blockedReason: 'Cannot enforce read-only tool permissions.',
      writeBlockedReason: 'Cannot enforce read-only tool permissions.',
      capabilities: {
        streaming: false,
        resume: false,
        liveSteering: 'none',
        interrupt: false,
        readOnly: false,
        approvalRequests: false,
        strictMcp: false,
        nativeStructuredOutput: false,
      },
    })
    const geminiReady = createGeminiReadiness()

    let currentAdditional: AdditionalCliReadiness[] = [geminiBlocked]
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json(currentAdditional))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([]))
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    render(<ChatPanel ticketId="t1" projectId="p1" realtime={fakeRealtime} />)

    const agent = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agent).toHaveValue('claudeCode'))
    expect(screen.queryByRole('option', { name: /Gemini CLI/ })).not.toBeInTheDocument()
    expect(screen.getByText(/Gemini CLI — Blocked: Cannot enforce read-only tool permissions\./)).toBeInTheDocument()

    // Settings saves a valid Gemini CLI path and publishes a global ProviderChanged event (no projectId).
    currentAdditional = [geminiReady]
    emit([{ id: 'evt-1', type: 'ProviderChanged', at: 100, payload: { kind: 'geminiCli' } }])

    expect(await screen.findByRole('option', { name: 'Gemini CLI (Ask only)' })).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText(/Gemini CLI — Blocked:/)).not.toBeInTheDocument())

    fireEvent.change(agent, { target: { value: 'geminiCli' } })
    expect(agent).toHaveValue('geminiCli')
    expect(screen.getByText(/Write mode — Blocked: The CLI cannot request host approval/)).toBeInTheDocument()

    // If the currently selected CLI becomes Blocked again, ChatPanel updates the warning and falls back cleanly.
    currentAdditional = [geminiBlocked]
    emit([{ id: 'evt-2', type: 'ProviderChanged', at: 200, payload: { kind: 'geminiCli' } }])

    await waitFor(() => expect(screen.queryByRole('option', { name: /Gemini CLI/ })).not.toBeInTheDocument())
    expect(await screen.findByText(/Gemini CLI — Blocked: Cannot enforce read-only tool permissions\./)).toBeInTheDocument()
    expect(agent).toHaveValue('claudeCode')
  })

  it('renders a calm 1-line error with Retry and tucks technical output behind Details', async () => {
    let attempts = 0
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/tickets/t1/sessions' && init?.method === 'POST') {
          attempts += 1
          return Promise.resolve(json({ error: 'Could not start the agent.', detail: 'stderr: exit code 127 at cli.exe' }, 500))
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([]))
        }

        return Promise.resolve(json(detail()))
      }),
    )

    render(<ChatPanel ticketId="t1" realtime={null} />)
    const agent = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agent).toHaveValue('claudeCode'))

    fireEvent.change(screen.getByLabelText('Message to the agent'), { target: { value: 'Hello' } })
    fireEvent.click(screen.getByRole('button', { name: 'Ask' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Could not start the agent.')
    expect(screen.queryByText(/exit code 127/)).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Details' }))
    expect(screen.getByText(/exit code 127/)).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(attempts).toBe(2))
  })
})

describe('ApprovalMenu', () => {
  it('anchors right-0 when opening near the right viewport edge and left-0 when space allows', () => {
    const onSelect = vi.fn()
    render(<ApprovalMenu value="ask" options={['ask', 'autoEdits', 'fullAccess']} onSelect={onSelect} />)
    const trigger = screen.getByRole('button', { name: 'Approval level' })

    vi.spyOn(trigger, 'getBoundingClientRect').mockReturnValue({
      left: window.innerWidth - 150,
      right: window.innerWidth - 12,
      top: 600,
      bottom: 632,
      width: 138,
      height: 32,
      x: window.innerWidth - 150,
      y: 600,
      toJSON: () => ({}),
    })

    fireEvent.click(trigger)
    expect(screen.getByRole('menu', { name: 'Approval level options' })).toHaveClass('right-0')
    fireEvent.click(trigger)

    vi.spyOn(trigger, 'getBoundingClientRect').mockReturnValue({
      left: 120,
      right: 258,
      top: 600,
      bottom: 632,
      width: 138,
      height: 32,
      x: 120,
      y: 600,
      toJSON: () => ({}),
    })

    fireEvent.click(trigger)
    expect(screen.getByRole('menu', { name: 'Approval level options' })).toHaveClass('left-0')
  })
})

describe('useTicketSession', () => {
  it('discards stale replay responses and buffered events after switching sessions (F-20)', async () => {
    const listeners = new Set<(batch: EventEnvelope[]) => void>()
    const fakeRealtime = {
      subscribe(listener: (batch: EventEnvelope[]) => void) {
        listeners.add(listener)
        return () => {
          listeners.delete(listener)
        }
      },
      subscribeProject: () => () => undefined,
      subscribeTicket: () => () => undefined,
      onStatus: () => () => undefined,
    } as unknown as Realtime

    const sessionA = session({ id: 'sA', lastSeq: 1 })
    const sessionB = session({ id: 'sB', lastSeq: 1 })
    const detailA = detail({
      session: sessionA,
      messages: [{ id: 'mA', seq: 1, seqLast: 1, role: 'user', content: 'Prompt A', status: 'complete', createdAt: 1, completedAt: 1 }],
    })
    const detailB = detail({
      session: sessionB,
      messages: [{ id: 'mB', seq: 1, seqLast: 1, role: 'user', content: 'Prompt B', status: 'complete', createdAt: 2, completedAt: 2 }],
    })

    let resolveReplayA: ((response: Response) => void) | null = null
    const replayAPromise = new Promise<Response>((resolve) => {
      resolveReplayA = resolve
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([sessionB, sessionA]))
        }

        if (url === '/api/sessions/sA') {
          return Promise.resolve(json(detailA))
        }

        if (url === '/api/sessions/sB') {
          return Promise.resolve(json(detailB))
        }

        if (url === '/api/sessions/sA/events?afterSeq=1') {
          return replayAPromise
        }

        if (url === '/api/sessions/sB/events?afterSeq=1') {
          return Promise.resolve(
            json({
              gap: false,
              events: [ev(2, 'delta', { messageId: 'b-reply', text: 'Answer B' })],
            }),
          )
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    const { result, rerender } = renderHook(
      ({ pinned }: { pinned: string | null }) => useTicketSession('t1', fakeRealtime, pinned),
      { initialProps: { pinned: 'sA' as string | null } },
    )

    await waitFor(() => expect(result.current.chat?.detail.session.id).toBe('sA'))

    // Trigger a seq gap on session A (seq 3 after lastSeq 1) plus a buffered seq 4 while replay is in flight.
    act(() => {
      for (const listener of listeners) {
        listener([
          {
            id: 'env-1',
            type: 'SessionEvent',
            at: 10,
            ticketId: 't1',
            sessionId: 'sA',
            payload: ev(3, 'message', { messageId: 'a-reply', text: 'Leaked from A' }),
          },
          {
            id: 'env-2',
            type: 'SessionEvent',
            at: 11,
            ticketId: 't1',
            sessionId: 'sA',
            payload: ev(4, 'status', { status: 'completed' }),
          },
        ])
      }
    })

    // Switch to session B before session A's replay resolves.
    rerender({ pinned: 'sB' })
    await waitFor(() => expect(result.current.chat?.detail.session.id).toBe('sB'))
    expect(result.current.chat?.detail.messages.map((m) => m.content)).toEqual(['Prompt B'])

    // Now resolve the stale session A replay; session B must remain completely untouched.
    await act(async () => {
      resolveReplayA!(
        json({
          gap: false,
          events: [ev(2, 'delta', { messageId: 'a-reply', text: 'Leaked from A' })],
        }),
      )
      await Promise.resolve()
    })

    expect(result.current.chat?.detail.session.id).toBe('sB')
    expect(result.current.chat?.lastSeq).toBe(1)
    expect(result.current.chat?.detail.messages.map((m) => m.content)).toEqual(['Prompt B'])

    // Session B can still perform its own replay afterward without interference from A's cleanup.
    act(() => {
      for (const listener of listeners) {
        listener([
          {
            id: 'env-3',
            type: 'SessionEvent',
            at: 20,
            ticketId: 't1',
            sessionId: 'sB',
            payload: ev(3, 'message', { messageId: 'b-reply', text: 'Answer B' }),
          },
        ])
      }
    })

    await waitFor(() => expect(result.current.chat?.detail.messages.map((m) => m.content)).toEqual(['Prompt B', 'Answer B']))
    expect(result.current.chat?.detail.session.id).toBe('sB')
    expect(result.current.chat?.lastSeq).toBe(3)
  })

  it('reloads sessions on SignalR reconnect to pick up offline sessions and reconciles events arriving mid-reload (R2-13)', async () => {
    const listeners = new Set<(batch: EventEnvelope[]) => void>()
    const reconnectedListeners = new Set<() => void>()
    const fakeRealtime = {
      subscribe(listener: (batch: EventEnvelope[]) => void) {
        listeners.add(listener)
        return () => {
          listeners.delete(listener)
        }
      },
      subscribeProject: () => () => undefined,
      subscribeTicket: () => () => undefined,
      onStatus: () => () => undefined,
      onReconnected(listener: () => void) {
        reconnectedListeners.add(listener)
        return () => {
          reconnectedListeners.delete(listener)
        }
      },
    } as unknown as Realtime

    const offlineSession = session({ id: 's-offline', status: 'running', lastSeq: 1 })
    const offlineDetail = detail({
      session: offlineSession,
      messages: [{ id: 'm-off', seq: 1, seqLast: 1, role: 'user', content: 'Created while offline', status: 'complete', createdAt: 1, completedAt: 1 }],
    })

    let currentSessions: Session[] = []
    let resolveOfflineDetail: ((response: Response) => void) | null = null

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json(currentSessions))
        }

        if (url === '/api/sessions/s-offline') {
          return new Promise<Response>((resolve) => {
            resolveOfflineDetail = resolve
          })
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    const { result } = renderHook(() => useTicketSession('t1', fakeRealtime))
    await waitFor(() => expect(result.current.loading).toBe(false))
    expect(result.current.chat).toBeNull()

    // A new session starts while disconnected, then SignalR finishes resubscribing and fires onReconnected.
    currentSessions = [offlineSession]
    act(() => {
      for (const listener of reconnectedListeners) {
        listener()
      }
    })

    await waitFor(() => expect(resolveOfflineDetail).not.toBeNull())

    // A final approval event arrives over SignalR while the reconnect snapshot request is still in flight.
    act(() => {
      for (const listener of listeners) {
        listener([
          {
            id: 'env-final',
            type: 'SessionEvent',
            at: 2,
            ticketId: 't1',
            sessionId: 's-offline',
            payload: ev(2, 'approvalRequested', { requestId: 'req-1', toolName: 'Bash', input: { command: 'npm test' } }),
          },
        ])
      }
    })

    await act(async () => {
      resolveOfflineDetail!(json(offlineDetail))
      await Promise.resolve()
    })

    await waitFor(() => expect(result.current.chat?.detail.session.id).toBe('s-offline'))
    expect(result.current.sessions.map((s) => s.id)).toEqual(['s-offline'])
    expect(result.current.chat?.lastSeq).toBe(2)
    expect(result.current.chat?.detail.events.some((e) => e.type === 'approvalRequested' && e.data.requestId === 'req-1')).toBe(true)
  })

  it('exposes all three approval levels and hides Write blocked notice for ACP-enabled Gemini CLI', async () => {
    const geminiAcp = createGeminiReadiness({
      version: '0.74.0',
      verifiedVersion: '0.74.0',
      allowedModes: ['ask', 'write'],
      writeBlockedReason: null,
      capabilities: {
        streaming: true,
        resume: true,
        liveSteering: 'none',
        interrupt: true,
        readOnly: true,
        approvalRequests: true,
        strictMcp: true,
        nativeStructuredOutput: false,
      },
      supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess'],
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiAcp]))
        }

        if (url === '/api/projects/p1/approval-modes') {
          return Promise.resolve(
            json({
              projectId: 'p1',
              fullAccessConfirmed: false,
              fullAccessConfirmedAt: null,
              providers: [
                { provider: 'geminiCli', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
              ],
            }),
          )
        }

        if (url === '/api/tickets/t1/sessions') {
          return Promise.resolve(json([]))
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    render(<ChatPanel ticketId="t1" projectId="p1" realtime={null} />)

    const agentSelect = await screen.findByRole('combobox', { name: /Agent/ })
    await waitFor(() => expect(agentSelect).toHaveValue('geminiCli'))
    expect(screen.getByRole('option', { name: 'Gemini CLI' })).toBeInTheDocument()
    expect(screen.queryByText(/Write mode — Blocked/)).not.toBeInTheDocument()

    const approvalButton = screen.getByRole('button', { name: 'Approval level' })
    expect(approvalButton).toHaveTextContent('Ask every time')
    fireEvent.click(approvalButton)
    const menu = await screen.findByRole('menu', { name: 'Approval level options' })
    const items = Array.from(menu.querySelectorAll<HTMLButtonElement>('[role="menuitemradio"]'))
    expect(items.map((el) => el.textContent)).toEqual([
      expect.stringContaining('Ask every time'),
      expect.stringContaining('Auto-approve edits'),
      expect.stringContaining('Full access'),
    ])
  })
})
