import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../../lib/realtime'
import type { LeadChatDto, LeadMessageDto } from './leadChatApi'
import { resetLeadChatStoreForTests } from './leadChatStore'
import { LeadSideChat } from './LeadSideChat'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

function makeDeferred<T>() {
  let resolve!: (value: T) => void
  let reject!: (reason?: unknown) => void
  const promise = new Promise<T>((res, rej) => {
    resolve = res
    reject = rej
  })
  return { promise, resolve, reject }
}

function makeFakeRealtime() {
  const listeners = new Set<(events: EventEnvelope[]) => void>()
  const reconnected = new Set<() => void>()
  const realtime = {
    subscribeProject: vi.fn(() => () => undefined),
    subscribe: vi.fn((listener: (events: EventEnvelope[]) => void) => {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    }),
    onReconnected: vi.fn((listener: () => void) => {
      reconnected.add(listener)
      return () => {
        reconnected.delete(listener)
      }
    }),
  } as unknown as Realtime

  return {
    realtime,
    emit(events: EventEnvelope[]) {
      listeners.forEach((listener) => listener(events))
    },
    reconnect() {
      reconnected.forEach((listener) => listener())
    },
  }
}

function makeLeadChat(over: Partial<LeadChatDto> = {}): LeadChatDto {
  return {
    ticketId: 't-43',
    lead: {
      provider: 'claudeCode',
      profileId: null,
      model: 'claude-opus-5-6',
      effort: 'medium',
    },
    column: 'implement',
    substate: 'running',
    reason: null,
    revision: 3,
    workers: [
      { id: 'w-1', role: 'worker', label: 'Worker 1', status: 'running', task: 'Build API route' },
      { id: 'w-2', role: 'worker', label: 'Worker 2', status: 'running', task: 'Add unit tests' },
    ],
    messages: [],
    ...over,
  }
}

function makeMessage(over: Partial<LeadMessageDto> = {}): LeadMessageDto {
  return {
    id: 'msg-1',
    text: 'How far are you?',
    state: 'waiting',
    answer: null,
    problem: null,
    proposalId: null,
    lead: null,
    createdAt: 1000,
    answeredAt: null,
    ...over,
  }
}

function parseUrl(input: string | URL | Request): string {
  if (typeof input === 'string') {
    return input
  }

  if (input instanceof URL) {
    return input.toString()
  }

  return input.url
}

function getMethod(init?: RequestInit): string {
  return (init?.method ?? 'GET').toUpperCase()
}

describe('LeadSideChat', () => {
  beforeEach(() => {
    localStorage.clear()
    resetLeadChatStoreForTests()
  })

  afterEach(() => {
    vi.restoreAllMocks()
    vi.unstubAllGlobals()
  })

  // LEAD-01: Correct recipient, Lead identity, read-only workers, no auto-start, no Send button.
  it('loads NS-43 lead chat without auto-starting or sending, shows Lead avatar, step, and read-only worker statuses, and has no send button', async () => {
    const fetchMock = vi.fn<(input: string | URL | Request, init?: RequestInit) => Promise<Response>>((input) => {
      const url = parseUrl(input)

      if (url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeLeadChat()))
      }

      return Promise.reject(new Error(`Unexpected request: ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    const panel = screen.getByTestId('lead-side-chat')
    expect(within(panel).getByText('NS-43')).toBeVisible()
    expect(await within(panel).findByText('Worker 1')).toBeVisible()
    expect(within(panel).getByText('Worker 2')).toBeVisible()
    expect(within(panel).getByText('Build API route')).toBeVisible()
    expect(within(panel).getByText('Add unit tests')).toBeVisible()
    expect(within(panel).getByTestId('lead-chat-step')).toHaveTextContent(/Implement/i)
    expect(within(panel).getByTestId('lead-chat-lead')).toHaveTextContent(/Claude Code/i)
    expect(within(panel).getByRole('img', { name: /Claude Code/i })).toBeVisible()

    // Workers list is strictly read-only: no interactive buttons to stop, interrupt, or message workers.
    const workersRegion = within(panel).getByRole('region', { name: 'Team status' })
    expect(within(workersRegion).queryAllByRole('button')).toHaveLength(0)

    // No Send button anywhere in the side chat panel.
    expect(within(panel).queryByRole('button', { name: /^send$/i })).not.toBeInTheDocument()

    // Only GET /api/tickets/t-43/lead-chat was called: no POST, no session/workflow mutation.
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(getMethod(fetchMock.mock.calls[0]?.[1])).toBe('GET')
  })

  it('posts progress questions only to /lead-chat/messages with a requestId, never to worker sessions, and preserves Enter/Shift+Enter/IME behavior', async () => {
    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeLeadChat()))
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages') {
        const body = JSON.parse(String(init?.body)) as { text: string; requestId: string }
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [makeMessage({ id: 'm-1', text: body.text, state: 'waiting' })],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const onOpenTranscript = vi.fn()

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
        onOpenTranscript={onOpenTranscript}
      />,
    )

    const input = await screen.findByLabelText('Message the Lead')
    await waitFor(() => expect(input).toBeEnabled())

    // Shift+Enter inserts a newline and does not send.
    fireEvent.change(input, { target: { value: 'Line 1' } })
    fireEvent.keyDown(input, { key: 'Enter', shiftKey: true })
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)

    // IME composition Enter does not send.
    fireEvent.keyDown(input, { key: 'Enter', isComposing: true })
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)

    // Plain Enter sends strictly to the Lead side chat endpoint.
    fireEvent.change(input, { target: { value: 'How far are you?' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(await screen.findByText('How far are you?')).toBeVisible()
    expect(screen.getByText('Waiting')).toBeVisible()
    expect((input as HTMLTextAreaElement).value).toBe('')

    const postCalls = fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')
    expect(postCalls).toHaveLength(1)
    expect(parseUrl(postCalls[0]![0])).toBe('/api/tickets/t-43/lead-chat/messages')
    const payload = JSON.parse(String(postCalls[0]![1]?.body)) as { text: string; requestId: string }
    expect(payload.text).toBe('How far are you?')
    expect(typeof payload.requestId).toBe('string')
    expect(payload.requestId.length).toBeGreaterThan(0)

    // No session/worker endpoint was ever touched.
    expect(fetchMock.mock.calls.some(([req]) => parseUrl(req).includes('/sessions'))).toBe(false)

    // Transcript context control remains accessible.
    fireEvent.click(screen.getByRole('button', { name: /Previous transcript/i }))
    expect(onOpenTranscript).toHaveBeenCalledTimes(1)
  })

  it('disables input and explains when a ticket has not started and has no Lead yet', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() =>
        Promise.resolve(
          jsonResponse(
            makeLeadChat({
              ticketId: 't-new',
              lead: null,
              column: 'backlog',
              substate: 'idle',
              workers: [],
              messages: [],
            }),
          ),
        ),
      ),
    )

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-new"
        ticketKey="NS-99"
        realtime={null}
      />,
    )

    expect(await screen.findByText(/Start this ticket first/i)).toBeVisible()
    expect(screen.getByLabelText('Message the Lead')).toBeDisabled()
  })

  // LEAD-02: Per-ticket draft isolation, late response scoping, collapse/reopen/restart safety, idempotent requestId.
  it('isolates drafts and history across NS-43 and NS-44 and ignores late responses from the previous ticket', async () => {
    const t43Get = makeDeferred<Response>()
    const t43Post = makeDeferred<Response>()

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return t43Get.promise
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages') {
        return t43Post.promise
      }

      if (method === 'GET' && url === '/api/tickets/t-44/lead-chat') {
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              ticketId: 't-44',
              column: 'plan',
              substate: 'awaitingUser',
              workers: [],
              messages: [
                makeMessage({
                  id: 'm-44',
                  text: 'Status of NS-44?',
                  state: 'answered',
                  answer: 'Plan is waiting for you.',
                  lead: { provider: 'codex', profileId: null, model: 'gpt-5.4', effort: 'high' },
                }),
              ],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { rerender, unmount } = render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    // Switch to NS-44 before NS-43 GET settles.
    rerender(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-44"
        ticketKey="NS-44"
        realtime={null}
      />,
    )

    expect(await screen.findByText('Plan is waiting for you.')).toBeVisible()
    const input44 = screen.getByLabelText('Message the Lead') as HTMLTextAreaElement
    fireEvent.change(input44, { target: { value: 'Draft for NS-44' } })

    // Late response for NS-43 arrives while NS-44 is displayed: must NOT leak into NS-44!
    await act(async () => {
      t43Get.resolve(
        jsonResponse(
          makeLeadChat({
            ticketId: 't-43',
            messages: [
              makeMessage({
                id: 'm-43-old',
                text: 'NS-43 question',
                state: 'answered',
                answer: 'NS-43 secret answer',
              }),
            ],
          }),
        ),
      )
      await Promise.resolve()
    })

    expect(screen.getByText('Plan is waiting for you.')).toBeVisible()
    expect(screen.queryByText('NS-43 secret answer')).not.toBeInTheDocument()
    expect(input44.value).toBe('Draft for NS-44')

    // Switch back to NS-43: NS-43 draft starts empty, NS-43 history is shown.
    rerender(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    expect(await screen.findByText('NS-43 secret answer')).toBeVisible()
    const input43 = screen.getByLabelText('Message the Lead') as HTMLTextAreaElement
    expect(input43.value).toBe('')
    fireEvent.change(input43, { target: { value: 'Draft for NS-43' } })

    // Simulate closing/reopening (unmount/remount) — draft survives and no auto-send occurs.
    unmount()
    const fetchAfterRemount = vi.fn<(input: string | URL | Request, init?: RequestInit) => Promise<Response>>((input) => {
      const url = parseUrl(input)
      if (url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeLeadChat({ ticketId: 't-43' })))
      }
      if (url === '/api/tickets/t-44/lead-chat') {
        return Promise.resolve(jsonResponse(makeLeadChat({ ticketId: 't-44' })))
      }
      return Promise.reject(new Error(`Unexpected request: ${url}`))
    })
    vi.stubGlobal('fetch', fetchAfterRemount)

    const { rerender: rerenderAfter } = render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )
    expect((await screen.findByLabelText('Message the Lead') as HTMLTextAreaElement).value).toBe('Draft for NS-43')

    rerenderAfter(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-44"
        ticketKey="NS-44"
        realtime={null}
      />,
    )
    expect((await screen.findByLabelText('Message the Lead') as HTMLTextAreaElement).value).toBe('Draft for NS-44')
    expect(fetchAfterRemount.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)
  })

  it('reuses the same requestId when the user retries a send whose response was lost, and keeps draft on failure', async () => {
    const requestIds: string[] = []
    let postAttempt = 0

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeLeadChat()))
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages') {
        const body = JSON.parse(String(init?.body)) as { text: string; requestId: string }
        requestIds.push(body.requestId)
        postAttempt += 1

        if (postAttempt === 1) {
          return Promise.reject(new TypeError('Network lost'))
        }

        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [makeMessage({ id: 'm-1', text: body.text, state: 'waiting' })],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    const input = (await screen.findByLabelText('Message the Lead')) as HTMLTextAreaElement
    await waitFor(() => expect(input).toBeEnabled())

    fireEvent.change(input, { target: { value: 'Check worker 1' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(await screen.findByRole('alert')).toHaveTextContent(/could not send/i)
    // Draft stays intact so the user can retry without losing their text.
    expect(input.value).toBe('Check worker 1')

    // Manual retry reuses the exact same requestId so host deduplicates.
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(await screen.findByText('Check worker 1')).toBeVisible()
    expect(input.value).toBe('')
    expect(requestIds).toHaveLength(2)
    expect(requestIds[0]).toBe(requestIds[1])
  })

  it('never auto-retries interrupted messages on load, and calls retry only when the user clicks Ask again', async () => {
    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [
                makeMessage({
                  id: 'm-int',
                  text: 'Are tests green?',
                  state: 'interrupted',
                  problem: 'KanbanShift was closed before the Lead answered. Ask again when you are ready.',
                }),
              ],
            }),
          ),
        )
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages/m-int/retry') {
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [
                makeMessage({
                  id: 'm-int',
                  text: 'Are tests green?',
                  state: 'waiting',
                }),
              ],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    expect(await screen.findByText('Interrupted')).toBeVisible()
    expect(screen.getByText(/closed before the Lead answered/i)).toBeVisible()
    // Zero POST calls happened automatically on mount.
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)

    fireEvent.click(screen.getByRole('button', { name: 'Ask again' }))
    expect(await screen.findByText('Waiting')).toBeVisible()
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(1)
  })

  // LEAD-03: Across Plan, Implement, and Code Review steps, progress questions only hit /lead-chat/messages.
  it.each([
    ['plan', 'Plan'],
    ['implement', 'Implement'],
    ['codeReview', 'Code Review'],
  ] as const)('keeps %s progress questions strictly in lead-chat without mutating workflow or plan', async (column, label) => {
    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeLeadChat({ column, substate: 'running' })))
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages') {
        const body = JSON.parse(String(init?.body)) as { text: string }
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              column,
              substate: 'running',
              messages: [makeMessage({ id: `m-${column}`, text: body.text, state: 'waiting' })],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    expect(await screen.findByTestId('lead-chat-step')).toHaveTextContent(new RegExp(label, 'i'))
    const input = screen.getByLabelText('Message the Lead')
    fireEvent.change(input, { target: { value: `Progress during ${label}?` } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(await screen.findByText(`Progress during ${label}?`)).toBeVisible()
    expect(fetchMock.mock.calls.some(([req]) => parseUrl(req).includes('/workflow') || parseUrl(req).includes('/sessions'))).toBe(false)
  })

  // LEAD-04..08: Explicit pending proposal prompt, no fake data, no invented decision endpoint, OK never approves.
  it('displays a pending proposal panel without inventing decision endpoints or auto-approving on OK messages', async () => {
    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [
                makeMessage({
                  id: 'm-prop',
                  text: 'Add one small edge-case test',
                  state: 'answered',
                  answer: 'I propose adding one unit test for empty input. Nothing has been changed yet.',
                  proposalId: 'prop-42',
                  lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
                  answeredAt: 2000,
                }),
              ],
            }),
          ),
        )
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages') {
        const body = JSON.parse(String(init?.body)) as { text: string }
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [
                makeMessage({
                  id: 'm-prop',
                  text: 'Add one small edge-case test',
                  state: 'answered',
                  answer: 'I propose adding one unit test for empty input. Nothing has been changed yet.',
                  proposalId: 'prop-42',
                  lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
                  answeredAt: 2000,
                }),
                makeMessage({
                  id: 'm-ok',
                  text: body.text,
                  state: 'waiting',
                }),
              ],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { unmount } = render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    const proposalPanel = await screen.findByTestId('lead-chat-proposal-panel')
    expect(proposalPanel).toHaveTextContent('Pending your approval')
    expect(proposalPanel).toHaveTextContent('prop-42')
    expect(proposalPanel).toHaveTextContent(/not applied/i)
    expect(proposalPanel).toHaveTextContent(/Auto/i)
    // No invented Approve/Reject buttons before the host decision route exists.
    expect(within(proposalPanel).queryByRole('button', { name: /approve/i })).not.toBeInTheDocument()

    // Typing "OK" sends only a plain question to the Lead; the proposal stays pending.
    const input = screen.getByLabelText('Message the Lead')
    fireEvent.change(input, { target: { value: 'OK' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(await screen.findByText('OK')).toBeVisible()
    expect(screen.getByTestId('lead-chat-proposal-panel')).toHaveTextContent('Pending your approval')

    // Closing and remounting preserves pending state without sending any decision.
    unmount()
    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )
    expect(await screen.findByTestId('lead-chat-proposal-panel')).toHaveTextContent('prop-42')
    expect(fetchMock.mock.calls.some(([req]) => parseUrl(req).includes('/proposal') || parseUrl(req).includes('/approve') || parseUrl(req).includes('/decide'))).toBe(false)
  })

  it('refreshes on matching WorkflowLeadChatChanged realtime events and ignores events for other tickets', async () => {
    const { realtime, emit } = makeFakeRealtime()
    let getCount = 0

    const fetchMock = vi.fn<(input: string | URL | Request, init?: RequestInit) => Promise<Response>>((input) => {
      const url = parseUrl(input)
      if (url === '/api/tickets/t-43/lead-chat') {
        getCount += 1
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages:
                getCount > 1
                  ? [
                      makeMessage({
                        id: 'm-live',
                        text: 'How far?',
                        state: 'answered',
                        answer: 'Worker 1 is halfway done.',
                        lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
                      }),
                    ]
                  : [],
            }),
          ),
        )
      }
      return Promise.reject(new Error(`Unexpected request: ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={realtime}
      />,
    )

    await waitFor(() => expect(getCount).toBe(1))

    // Event for another ticket is ignored.
    act(() => {
      emit([
        {
          id: 'ev-other',
          type: 'WorkflowLeadChatChanged',
          at: 1000,
          projectId: 'p-1',
          ticketId: 't-44',
          payload: { ticketId: 't-44' },
        },
      ])
    })
    expect(getCount).toBe(1)

    // Matching event refreshes NS-43 snapshot.
    act(() => {
      emit([
        {
          id: 'ev-43',
          type: 'WorkflowLeadChatChanged',
          at: 1001,
          projectId: 'p-1',
          ticketId: 't-43',
          payload: { ticketId: 't-43' },
        },
      ])
    })

    expect(await screen.findByText('Worker 1 is halfway done.')).toBeVisible()
    expect(getCount).toBe(2)
  })

  it('scopes a late POST response to NS-43 and drops a stale GET that resolves after a newer POST', async () => {
    const staleGet = makeDeferred<Response>()
    const latePost = makeDeferred<Response>()
    let t43GetCount = 0

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        t43GetCount += 1

        if (t43GetCount === 1) {
          return Promise.resolve(jsonResponse(makeLeadChat({ ticketId: 't-43', messages: [] })))
        }

        return staleGet.promise
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages') {
        return latePost.promise
      }

      if (method === 'GET' && url === '/api/tickets/t-44/lead-chat') {
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              ticketId: 't-44',
              messages: [makeMessage({ id: 'm-44', text: 'NS-44 question', state: 'waiting' })],
            }),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { realtime, emit } = makeFakeRealtime()

    const { rerender } = render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={realtime}
      />,
    )

    const input43 = (await screen.findByLabelText('Message the Lead')) as HTMLTextAreaElement
    await waitFor(() => expect(input43).toBeEnabled())

    // Trigger a refresh GET for NS-43 that stays in flight, then send a message via POST.
    act(() => {
      emit([
        {
          id: 'ev-stale',
          type: 'WorkflowLeadChatChanged',
          at: 1000,
          projectId: 'p-1',
          ticketId: 't-43',
          payload: { ticketId: 't-43' },
        },
      ])
    })

    fireEvent.change(input43, { target: { value: 'Fresh NS-43 question' } })
    fireEvent.keyDown(input43, { key: 'Enter' })

    // Switch to NS-44 while NS-43 POST is still in flight.
    rerender(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-44"
        ticketKey="NS-44"
        realtime={realtime}
      />,
    )
    expect(await screen.findByText('NS-44 question')).toBeVisible()
    const input44 = screen.getByLabelText('Message the Lead') as HTMLTextAreaElement
    fireEvent.change(input44, { target: { value: 'NS-44 untouched draft' } })

    // Late POST for NS-43 resolves: must NOT leak into NS-44 or clear NS-44's draft.
    await act(async () => {
      latePost.resolve(
        jsonResponse(
          makeLeadChat({
            ticketId: 't-43',
            messages: [makeMessage({ id: 'm-fresh', text: 'Fresh NS-43 question', state: 'waiting' })],
          }),
        ),
      )
      await Promise.resolve()
    })

    expect(screen.getByText('NS-44 question')).toBeVisible()
    expect(screen.queryByText('Fresh NS-43 question')).not.toBeInTheDocument()
    expect(input44.value).toBe('NS-44 untouched draft')

    // Earlier stale GET for NS-43 resolves AFTER the POST: must NOT overwrite Fresh NS-43 question!
    await act(async () => {
      staleGet.resolve(jsonResponse(makeLeadChat({ ticketId: 't-43', messages: [] })))
      await Promise.resolve()
    })

    // Return to NS-43: wait for refresh? Stub returns staleGet again so inspect store directly before remounting.
    const { getLeadChatTicketState } = await import('./leadChatStore')
    expect(getLeadChatTicketState('t-43').snapshot?.messages.map((m) => m.text)).toEqual(['Fresh NS-43 question'])
    expect(getLeadChatTicketState('t-43').draft).toBe('')
  })

  it('shows failed state with problem text and guards against duplicate retry clicks', async () => {
    const retryDeferred = makeDeferred<Response>()
    let retryCalls = 0

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(
          jsonResponse(
            makeLeadChat({
              messages: [
                makeMessage({
                  id: 'm-fail',
                  text: 'Any blocker?',
                  state: 'failed',
                  problem: 'Provider rate limit reached.',
                }),
              ],
            }),
          ),
        )
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/messages/m-fail/retry') {
        retryCalls += 1
        return retryDeferred.promise
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <LeadSideChat
        projectId="p-1"
        ticketId="t-43"
        ticketKey="NS-43"
        realtime={null}
      />,
    )

    expect(await screen.findByText('Failed')).toBeVisible()
    expect(screen.getByText('Provider rate limit reached.')).toBeVisible()

    const retryButton = screen.getByRole('button', { name: 'Ask again' })
    fireEvent.click(retryButton)
    fireEvent.click(retryButton)
    expect(retryCalls).toBe(1)

    await act(async () => {
      retryDeferred.resolve(
        jsonResponse(
          makeLeadChat({
            messages: [
              makeMessage({
                id: 'm-fail',
                text: 'Any blocker?',
                state: 'waiting',
              }),
            ],
          }),
        ),
      )
      await Promise.resolve()
    })

    expect(await screen.findByText('Waiting')).toBeVisible()
  })

  // ================================================================ D45 proposal contract (LEAD-04..08)

  function makeProposal(over: Record<string, unknown> = {}) {
    return {
      id: 'prop-1',
      messageId: 'm-prop-1',
      ticketId: 't-43',
      kind: 'code',
      summary: 'Test a lost network.',
      instructions: 'Add the test Sign_in_without_network. Test a lost network.',
      impact: 'One more test. The step takes a little longer.',
      unchanged: 'The sign-in form stays as it is.',
      handling: 'Lead runs this after the current workers finish.',
      basis: {
        projectId: 'p-1',
        ticketId: 't-43',
        revision: 3,
        planVersion: 2,
        stepRunId: 'run-1',
      },
      contentHash: 'sha256-abc123',
      state: 'pending',
      problem: null,
      decidedBy: null,
      events: [{ type: 'proposed', actor: 'lead', at: 1500 }],
      appliedRevision: null,
      ...over,
    }
  }

  function makeChatWithProposals(proposals: unknown[], over: Partial<LeadChatDto> = {}) {
    return {
      ...makeLeadChat({
        messages: [
          makeMessage({
            id: 'm-prop-1',
            text: 'Add a check for a lost network',
            state: 'answered',
            answer: 'I can do that when you approve it.',
            proposalId: 'prop-1',
            lead: { provider: 'claudeCode', profileId: null, model: 'claude-opus-5-6', effort: 'medium' },
            answeredAt: 1500,
          }),
        ],
        ...over,
      }),
      proposals,
    }
  }

  it('LEAD-04: renders code and scope proposals with impact, unchanged, handling, basis, and explicit buttons without auto-approving', async () => {
    const fetchMock = vi.fn<(input: string | URL | Request, init?: RequestInit) => Promise<Response>>((input) => {
      const url = parseUrl(input)

      if (url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(
          jsonResponse(
            makeChatWithProposals([
              makeProposal(),
              makeProposal({
                id: 'prop-2',
                messageId: 'm-prop-2',
                kind: 'scope',
                summary: 'Sign in with a phone number.',
                impact: 'Plan changes before implementation continues.',
                unchanged: 'Existing email sign-in stays supported.',
                handling: 'Creates a new plan for approval.',
                contentHash: 'sha256-scope999',
              }),
            ]),
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} />)

    const panel = await screen.findByTestId('lead-chat-proposal-panel')
    const cards = within(panel).getAllByTestId('lead-proposal-card')
    expect(cards).toHaveLength(2)

    expect(cards[0]).toHaveTextContent('Code change')
    expect(cards[0]).toHaveTextContent('Test a lost network.')
    expect(cards[0]).toHaveTextContent('One more test. The step takes a little longer.')
    expect(cards[0]).toHaveTextContent('The sign-in form stays as it is.')
    expect(cards[0]).toHaveTextContent('Lead runs this after the current workers finish.')
    expect(cards[0]).toHaveTextContent('Waiting for your approval')
    expect(cards[0]).toHaveTextContent(/Rev 3/i)
    expect(cards[0]).toHaveTextContent(/Plan v2/i)
    expect(within(cards[0]!).getByRole('button', { name: /Approve/i })).toBeEnabled()
    expect(within(cards[0]!).getByRole('button', { name: /Keep old plan/i })).toBeEnabled()

    expect(cards[1]).toHaveTextContent('Scope change')
    expect(cards[1]).toHaveTextContent('Sign in with a phone number.')
    expect(cards[1]).toHaveTextContent('Creates a new plan for approval.')
    expect(panel).toHaveTextContent(/Auto/i)

    // Still no Send button anywhere in the side chat.
    expect(screen.queryByRole('button', { name: /^send$/i })).not.toBeInTheDocument()
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)
  })

  it('LEAD-05: Keep old plan posts /reject with contentHash, closes without deciding, and restart keeps pending with zero POSTs', async () => {
    let current = makeProposal({ state: 'pending' })
    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeChatWithProposals([current])))
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/proposals/prop-1/reject') {
        const body = JSON.parse(String(init?.body)) as { contentHash: string }
        expect(body).toEqual({ contentHash: 'sha256-abc123' })
        current = makeProposal({
          state: 'rejected',
          decidedBy: 'user',
          events: [
            { type: 'proposed', actor: 'lead', at: 1500 },
            { type: 'rejected', actor: 'user', at: 2000 },
          ],
        })
        return Promise.resolve(jsonResponse(makeChatWithProposals([current])))
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const onClose = vi.fn()
    const { unmount } = render(
      <LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} onClose={onClose} />,
    )

    expect(await screen.findByText('Waiting for your approval')).toBeVisible()
    // Closing the chat panel never approves or rejects.
    fireEvent.click(screen.getByRole('button', { name: 'Close Lead chat' }))
    expect(onClose).toHaveBeenCalledTimes(1)
    unmount()
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)

    // Reopening restores pending state with zero automatic POSTs.
    render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} />)
    expect(await screen.findByText('Waiting for your approval')).toBeVisible()
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(0)

    // Explicit Keep old plan calls /reject with contentHash and ends the proposal.
    fireEvent.click(screen.getByRole('button', { name: /Keep old plan/i }))
    expect(await screen.findByText('Kept old plan')).toBeVisible()
    expect(screen.queryByRole('button', { name: /Approve/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Keep old plan/i })).not.toBeInTheDocument()
  })

  it('LEAD-06: double-clicking Approve sends one POST, never optimistically shows Applied, and distinguishes queued, waitingSafePoint, and applied', async () => {
    const approveDeferred = makeDeferred<Response>()
    let approveCalls = 0
    let current = makeProposal({ state: 'pending' })

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeChatWithProposals([current])))
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/proposals/prop-1/approve') {
        approveCalls += 1
        expect(JSON.parse(String(init?.body))).toEqual({ contentHash: 'sha256-abc123' })
        return approveDeferred.promise
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { realtime, emit } = makeFakeRealtime()
    render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={realtime} />)

    const approveBtn = await screen.findByRole('button', { name: /Approve/i })
    fireEvent.click(approveBtn)
    fireEvent.click(approveBtn)

    expect(approveCalls).toBe(1)
    // While awaiting host response, NEVER show Applied.
    expect(screen.queryByText(/^Applied/i)).not.toBeInTheDocument()

    // Host responds with waitingSafePoint (still NOT applied!).
    await act(async () => {
      current = makeProposal({
        state: 'waitingSafePoint',
        decidedBy: 'user',
        events: [
          { type: 'proposed', actor: 'lead', at: 1500 },
          { type: 'approved', actor: 'user', at: 1600 },
          { type: 'waitingSafePoint', actor: 'system', at: 1601 },
        ],
      })
      approveDeferred.resolve(jsonResponse(makeChatWithProposals([current])))
      await Promise.resolve()
    })

    expect(await screen.findByText('Approved · waiting for safe point')).toBeVisible()
    expect(screen.queryByText(/^Applied/i)).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Approve/i })).not.toBeInTheDocument()

    // Host reports approved (queued) distinctly from applied.
    current = makeProposal({ state: 'approved', decidedBy: 'user' })
    act(() => {
      emit([{ id: 'e1', type: 'WorkflowLeadChatChanged', at: 1700, projectId: 'p-1', ticketId: 't-43', payload: {} }])
    })
    expect(await screen.findByText('Approved · queued')).toBeVisible()
    expect(screen.queryByText(/^Applied/i)).not.toBeInTheDocument()

    // Only once the host confirms applied does the card show Applied with appliedRevision.
    current = makeProposal({ state: 'applied', decidedBy: 'user', appliedRevision: 4 })
    act(() => {
      emit([{ id: 'e2', type: 'WorkflowLeadChatChanged', at: 1800, projectId: 'p-1', ticketId: 't-43', payload: {} }])
    })
    const appliedCard = await screen.findByTestId('lead-proposal-card')
    expect(appliedCard).toHaveTextContent('Applied')
    expect(appliedCard).toHaveTextContent(/rev 4/i)
  })

  it('LEAD-07: fails closed on mismatched basis, missing hash, stale/expired states, and 409 conflicts without silent retry', async () => {
    let getCount = 0
    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        getCount += 1

        if (getCount === 1) {
          return Promise.resolve(
            jsonResponse(
              makeChatWithProposals([
                makeProposal({ id: 'p-wrong-proj', basis: { projectId: 'p-OTHER', revision: 3 } }),
                makeProposal({ id: 'p-no-hash', contentHash: '' }),
                makeProposal({ id: 'p-stale', state: 'stale', problem: 'Plan changed since this proposal.' }),
                makeProposal({ id: 'p-expired', state: 'expired' }),
                makeProposal({ id: 'p-conflict', contentHash: 'sha256-old' }),
              ]),
            ),
          )
        }

        return Promise.resolve(
          jsonResponse(
            makeChatWithProposals([
              makeProposal({ id: 'p-conflict', state: 'stale', problem: 'Plan version changed.' }),
            ]),
          ),
        )
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/proposals/p-conflict/approve') {
        return Promise.resolve(
          jsonResponse({ code: 'proposal_stale', error: 'This proposal is out of date. Ask the Lead again.' }, 409),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} />)

    const cards = await screen.findAllByTestId('lead-proposal-card')
    expect(cards).toHaveLength(5)
    // Wrong project, missing hash, stale, and expired must NOT expose Approve/Keep-old/Retry.
    for (let i = 0; i < 4; i += 1) {
      expect(within(cards[i]!).queryByRole('button', { name: /Approve/i })).not.toBeInTheDocument()
      expect(within(cards[i]!).queryByRole('button', { name: /Keep old plan/i })).not.toBeInTheDocument()
      expect(within(cards[i]!).queryByRole('button', { name: /Retry/i })).not.toBeInTheDocument()
    }

    expect(cards[2]).toHaveTextContent('Out of date')
    expect(cards[3]).toHaveTextContent('Expired')

    // Conflict response fails closed, shows host error verbatim, refreshes authoritative state, and does NOT retry.
    fireEvent.click(within(cards[4]!).getByRole('button', { name: /Approve/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent(/out of date/i)
    expect(await screen.findByText('Plan version changed.')).toBeVisible()
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(1)
  })

  it('LEAD-08: displays failed and approved-with-problem proposals distinctly and retries only on explicit user click', async () => {
    let current = makeProposal({ state: 'failed', problem: 'The disk is full.' })
    let retryCalls = 0

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(jsonResponse(makeChatWithProposals([current])))
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/proposals/prop-1/retry') {
        retryCalls += 1
        expect(JSON.parse(String(init?.body))).toEqual({ contentHash: 'sha256-abc123' })
        current = makeProposal({ state: 'waitingSafePoint', problem: null })
        return Promise.resolve(jsonResponse(makeChatWithProposals([current])))
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    const { unmount } = render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} />)

    expect(await screen.findByText('Could not apply')).toBeVisible()
    expect(screen.getByText('The disk is full.')).toBeVisible()
    expect(screen.queryByText(/^Applied/i)).not.toBeInTheDocument()
    // Approve must not act as retry on failed proposals.
    expect(screen.queryByRole('button', { name: /Approve/i })).not.toBeInTheDocument()
    expect(retryCalls).toBe(0)

    fireEvent.click(screen.getByRole('button', { name: /Retry/i }))
    expect(await screen.findByText('Approved · waiting for safe point')).toBeVisible()
    expect(retryCalls).toBe(1)

    // Restart case: approved with a problem also offers explicit Retry without auto-retrying.
    unmount()
    resetLeadChatStoreForTests()
    current = makeProposal({ state: 'approved', problem: 'The app stopped while waiting for the workspace.' })
    render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} />)
    expect(await screen.findByText('The app stopped while waiting for the workspace.')).toBeVisible()
    expect(screen.getByRole('button', { name: /Retry/i })).toBeEnabled()
    expect(retryCalls).toBe(1)
  })

  it('matches the exact LeadChatModels backend wire shape (no top-level ticketId), fails closed without ticket binding, and surfaces proposal_busy verbatim', async () => {
    const backendProposal = {
      id: 'prop-wire-1',
      messageId: 'm-prop-1',
      kind: 'code',
      summary: 'Handle offline retry.',
      instructions: 'Add an offline retry test.',
      impact: 'Adds one test.',
      unchanged: 'API contract stays the same.',
      handling: 'After approval, the Lead applies this change at the next safe point.',
      basis: {
        projectId: 'p-1',
        ticketId: 't-43',
        ticketVersion: 2,
        revision: 3,
        column: 'implement',
        planVersion: 2,
        planHash: 'plan-hash-1',
        stepRunId: 'run-1',
      },
      contentHash: 'sha256-wire-1',
      state: 'pending',
      problem: null,
      decidedBy: null,
      createdAt: 1500,
      expiresAt: 999999,
      decidedAt: null,
      appliedAt: null,
      appliedRevision: null,
      events: [{ id: 'ev-1', type: 'proposed', actor: 'lead', detail: 'Handle offline retry.', at: 1500 }],
    }
    const unboundProposal = {
      ...backendProposal,
      id: 'prop-unbound',
      basis: {
        ...backendProposal.basis,
        ticketId: '',
      },
      contentHash: 'sha256-unbound',
    }
    const wrongTicketProposal = {
      ...backendProposal,
      id: 'prop-wrong-ticket',
      basis: {
        ...backendProposal.basis,
        ticketId: 't-OTHER',
      },
      contentHash: 'sha256-wrong-ticket',
    }

    const fetchMock = vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = parseUrl(input)
      const method = getMethod(init)

      if (method === 'GET' && url === '/api/tickets/t-43/lead-chat') {
        return Promise.resolve(
          jsonResponse(makeChatWithProposals([backendProposal, unboundProposal, wrongTicketProposal])),
        )
      }

      if (method === 'POST' && url === '/api/tickets/t-43/lead-chat/proposals/prop-wire-1/approve') {
        expect(JSON.parse(String(init?.body))).toEqual({ contentHash: 'sha256-wire-1' })
        return Promise.resolve(
          jsonResponse(
            {
              code: 'proposal_busy',
              error: 'Another approved change is already waiting for a safe point.',
            },
            409,
          ),
        )
      }

      return Promise.reject(new Error(`Unexpected request: ${method} ${url}`))
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<LeadSideChat projectId="p-1" ticketId="t-43" ticketKey="NS-43" realtime={null} />)

    const cards = await screen.findAllByTestId('lead-proposal-card')
    expect(cards).toHaveLength(3)

    // Unbound (empty basis.ticketId, no top-level ticketId) and mismatched basis.ticketId must fail closed.
    for (const index of [1, 2]) {
      expect(within(cards[index]!).queryByRole('button', { name: /Approve/i })).not.toBeInTheDocument()
      expect(within(cards[index]!).queryByRole('button', { name: /Keep old plan/i })).not.toBeInTheDocument()
      expect(within(cards[index]!).queryByRole('button', { name: /Retry/i })).not.toBeInTheDocument()
    }

    // Valid wire-shape proposal exposes Approve and surfaces 409 proposal_busy verbatim with no silent retry.
    fireEvent.click(within(cards[0]!).getByRole('button', { name: /Approve/i }))
    expect(await screen.findByRole('alert')).toHaveTextContent(
      'Another approved change is already waiting for a safe point.',
    )
    expect(fetchMock.mock.calls.filter(([, init]) => getMethod(init) === 'POST')).toHaveLength(1)
  })
})
