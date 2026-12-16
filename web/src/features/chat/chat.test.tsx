import { act, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AdditionalCliReadiness, ProviderStatus } from '../../lib/providers'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { Session, SessionDetail, SessionEvent } from '../../lib/sessions'
import { ChatPanel } from './ChatPanel'
import { applyEvent, fromDetail, timeline, type ChatState } from './chatState'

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

  it('shows the provider quota in the header and the latest streamed report over the saved one (D5)', async () => {
    const saved = { windows: [{ name: '5h', usedPercent: 10, resetsAt: null, limited: false }], limited: false, resetsAt: null, usingOverage: false, plan: null, updatedAt: 1 }
    const live = detail({
      session: session({ status: 'idle' }),
      events: [ev(2, 'quota', { provider: 'claudeCode', quota: { ...saved, windows: [{ name: '5h', usedPercent: 64, resetsAt: null, limited: false }] } })],
    })
    vi.stubGlobal('fetch', vi.fn((url: string) => {
      if (url === '/api/providers') {
        return Promise.resolve(json([{ ...claude, quota: saved }]))
      }

      if (url === '/api/tickets/t1/sessions') {
        return Promise.resolve(json([live.session]))
      }

      return Promise.resolve(json(live))
    }))
    render(<ChatPanel ticketId="t1" realtime={null} />)

    expect(await screen.findByLabelText('5h window 64% used')).toBeInTheDocument()
  })

  it('moves a queued session to the front with Run next (D17)', async () => {
    const posted: string[] = []
    const queued = detail({ session: session({ status: 'queued', queuePosition: 2 }) })
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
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
    }))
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
    vi.stubGlobal('fetch', vi.fn((url: string, init?: RequestInit) => {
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
    }))
    render(<ChatPanel ticketId="t1" realtime={null} />)

    expect(await screen.findByText('Needs approval.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Allow for project' }))
    await waitFor(() => expect(posted).toContain('/api/sessions/s1/approvals/r1 {"decision":"allow","scope":"project"}'))
    expect(screen.getByRole('button', { name: 'Allow for this ticket' })).toBeInTheDocument()
  })

  it('offers explicit modes once the ticket is in the workflow, holds Ask during a read-only step and sends Change code as a workflow request', async () => {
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

    const modeSelect = await screen.findByRole('combobox', { name: /Mode/ })
    expect(screen.getByText(/Review \(read-only\)/)).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Message to the agent'), { target: { value: 'Use OAuth' } })
    expect(screen.getByText(/The Plan Review step is running/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Queue/ })).toBeDisabled()

    fireEvent.change(modeSelect, { target: { value: 'changeCode' } })
    const send = screen.getByRole('button', { name: 'Change code' })
    expect(send).toBeEnabled()
    fireEvent.click(send)
    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/changeCode']).toEqual({ text: 'Use OAuth' }))
    await waitFor(() => expect(modeSelect).toHaveValue('ask'))
  })

  it('only applies a completed Ask answer after review and explicit confirmation', async () => {
    const posts: unknown[] = []
    const ask = session({ status: 'idle' })
    vi.stubGlobal('fetch', vi.fn(async (url: string, init: RequestInit) => {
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
      return json(detail({ session: ask, messages: [{ ...detail().messages[0]!, content: 'Add login validation', role: 'assistant' }] }))
    }))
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

  it('shows an earlier session read-only when picked in the session selector', async () => {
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
    const selector = screen.getByRole('combobox', { name: 'Session' })
    expect(screen.getByRole('option', { name: /^#1 · Workflow step/ })).toBeInTheDocument()
    fireEvent.change(selector, { target: { value: 's1' } })

    expect(await screen.findByText('message of s1')).toBeInTheDocument()
    expect(loaded).toContain('s1')
    expect(screen.getByText(/Viewing an earlier session/)).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Message to the agent'), { target: { value: 'hi' } })
    expect(screen.getByRole('button', { name: /Continue|Send|Ask/ })).toBeDisabled()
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

      // Must say "Ask", never "Continue", for an ended review or write session.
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

  it('refreshes provider quota on ProviderChanged and shows Rate limited badge without page reload (D5)', async () => {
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
    expect(screen.getByLabelText('5h window 39% used')).toBeInTheDocument()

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

  it('lists ready headless CLIs as Ask only and displays Blocked reasons without letting blocked CLIs be selected', async () => {
    const geminiReady = {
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
    }
    const openCodeBlocked = {
      ...geminiReady,
      kind: 'openCode',
      name: 'OpenCode',
      readyForAsk: false,
      allowedModes: [],
      blockedReason: 'Cannot enforce read-only tool permissions.',
    }
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiReady, openCodeBlocked]))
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
    expect(screen.queryByRole('option', { name: /OpenCode/ })).not.toBeInTheDocument()
    expect(screen.getByText(/Write mode — Blocked: The CLI cannot request host approval/)).toBeInTheDocument()
    expect(screen.getByText(/OpenCode — Blocked: Cannot enforce read-only tool permissions\./)).toBeInTheDocument()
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

    const geminiReady: AdditionalCliReadiness = {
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
    }
    const openCodeBlocked: AdditionalCliReadiness = {
      ...geminiReady,
      kind: 'openCode',
      name: 'OpenCode',
      version: '1.19.6',
      verifiedVersion: '1.19.6',
      planMode: false,
      readyForAsk: false,
      allowedModes: [],
      blockedReason: 'Cannot enforce read-only tool permissions.',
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
    }
    const openCodeReady: AdditionalCliReadiness = {
      ...geminiReady,
      kind: 'openCode',
      name: 'OpenCode',
      version: '1.19.6',
      verifiedVersion: '1.19.6',
    }

    let currentAdditional: AdditionalCliReadiness[] = [geminiReady, openCodeBlocked]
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
    expect(screen.getByRole('option', { name: 'Gemini CLI (Ask only)' })).toBeInTheDocument()
    expect(screen.queryByRole('option', { name: /OpenCode/ })).not.toBeInTheDocument()
    expect(screen.getByText(/OpenCode — Blocked: Cannot enforce read-only tool permissions\./)).toBeInTheDocument()

    // Settings saves a valid OpenCode path and publishes a global ProviderChanged event (no projectId).
    currentAdditional = [geminiReady, openCodeReady]
    emit([{ id: 'evt-1', type: 'ProviderChanged', at: 100, payload: { kind: 'openCode' } }])

    expect(await screen.findByRole('option', { name: 'OpenCode (Ask only)' })).toBeInTheDocument()
    await waitFor(() => expect(screen.queryByText(/OpenCode — Blocked:/)).not.toBeInTheDocument())

    fireEvent.change(agent, { target: { value: 'openCode' } })
    expect(agent).toHaveValue('openCode')
    expect(screen.getByText(/Write mode — Blocked: The CLI cannot request host approval/)).toBeInTheDocument()

    // If the currently selected CLI becomes Blocked again, ChatPanel updates the warning and falls back cleanly.
    currentAdditional = [geminiReady, openCodeBlocked]
    emit([{ id: 'evt-2', type: 'ProviderChanged', at: 200, payload: { kind: 'openCode' } }])

    await waitFor(() => expect(screen.queryByRole('option', { name: /OpenCode/ })).not.toBeInTheDocument())
    expect(await screen.findByText(/OpenCode — Blocked: Cannot enforce read-only tool permissions\./)).toBeInTheDocument()
    expect(agent).toHaveValue('claudeCode')
  })
})
