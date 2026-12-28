import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import type { Session, SessionDetail, SessionEvent } from '../agents/sessionApi'
import type { TerminalDescriptor } from '../agents/terminalApi'
import type { ProviderStatus } from '../providers/providerApi'
import { ProjectChat } from './index'

type BatchListener = (events: EventEnvelope[]) => void

interface FakeRealtimeHarness {
  realtime: Realtime
  emit: (events: EventEnvelope[]) => void
  triggerReconnect: () => void
  subscribedProjects: string[]
}

function createFakeRealtime(): FakeRealtimeHarness {
  const listeners = new Set<BatchListener>()
  const reconnectListeners = new Set<() => void>()
  const subscribedProjects: string[] = []

  const realtime = {
    status: 'connected' as const,
    lastSystemStatus: null,
    subscribeProject(projectId: string) {
      subscribedProjects.push(projectId)
      return () => {
        const idx = subscribedProjects.indexOf(projectId)
        if (idx >= 0) {
          subscribedProjects.splice(idx, 1)
        }
      }
    },
    subscribe(listener: BatchListener) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    onStatus() {
      return () => undefined
    },
    onReconnected(listener: () => void) {
      reconnectListeners.add(listener)
      return () => {
        reconnectListeners.delete(listener)
      }
    },
    subscribeTerminal() {
      return () => undefined
    },
    isHubConnected() {
      return true
    },
    sendTerminalInput: vi.fn(async () => true),
    resizeTerminal: vi.fn(async () => true),
  } as unknown as Realtime

  return {
    realtime,
    subscribedProjects,
    emit(events: EventEnvelope[]) {
      act(() => {
        for (const listener of listeners) {
          listener(events)
        }
      })
    },
    triggerReconnect() {
      act(() => {
        for (const listener of reconnectListeners) {
          listener()
        }
      })
    },
  }
}

const repoA: Project = {
  id: 'proj-a',
  name: 'sandbox',
  repoPath: 'C:\\work\\A\\sandbox',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 20,
}

const repoB: Project = {
  id: 'proj-b',
  name: 'sandbox',
  repoPath: 'C:\\work\\B\\sandbox',
  currentBranch: 'dev',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 10,
}

function makeProviders(overrides?: Partial<ProviderStatus>[]): ProviderStatus[] {
  const defaults: ProviderStatus[] = [
    {
      kind: 'claudeCode',
      displayName: 'Claude Code',
      installed: true,
      executablePath: 'claude',
      pathOverridden: false,
      version: '1.0.0',
      verifiedVersion: '1.0.0',
      versionVerified: true,
      auth: { state: 'loggedIn', method: 'subscription', plan: 'Max', account: 'dev@example.com', detail: null, checkedAt: 1 },
      models: [
        {
          id: 'claude-sonnet-4-6',
          displayName: 'Sonnet 4.6',
          isDefault: true,
          efforts: ['low', 'medium', 'high'],
          defaultEffort: 'medium',
          contextWindow: 200000,
        } as ProviderStatus['models'][number],
        {
          id: 'claude-opus-4-6',
          displayName: 'Opus 4.6',
          isDefault: false,
          efforts: ['medium', 'high', 'max'],
          defaultEffort: 'high',
        },
      ],
      profiles: [],
      loginCommand: 'claude login',
      installHint: '',
      sandboxStatus: null,
      detectedAt: 1,
      supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess', 'readOnly'],
    },
    {
      kind: 'codex',
      displayName: 'Codex',
      installed: true,
      executablePath: 'codex',
      pathOverridden: false,
      version: '1.0.0',
      verifiedVersion: '1.0.0',
      versionVerified: true,
      auth: { state: 'loggedIn', method: 'subscription', plan: 'Plus', account: 'dev@example.com', detail: null, checkedAt: 1 },
      models: [
        {
          id: 'gpt-5.4',
          displayName: 'GPT-5.4',
          isDefault: true,
          efforts: ['low', 'medium', 'high'],
          defaultEffort: 'medium',
        },
      ],
      profiles: [],
      loginCommand: 'codex login',
      installHint: '',
      sandboxStatus: null,
      detectedAt: 1,
      supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess', 'readOnly'],
    },
    {
      kind: 'geminiCli',
      displayName: 'Gemini CLI',
      installed: true,
      executablePath: 'gemini',
      pathOverridden: false,
      version: '1.0.0',
      verifiedVersion: '1.0.0',
      versionVerified: true,
      auth: { state: 'loggedIn', method: 'subscription', plan: null, account: null, detail: null, checkedAt: 1 },
      models: [
        {
          id: 'gemini-2.5-pro',
          displayName: 'Gemini 2.5 Pro',
          isDefault: true,
        },
      ],
      profiles: [],
      loginCommand: 'gemini',
      installHint: '',
      sandboxStatus: null,
      detectedAt: 1,
      supportedApprovalModes: ['readOnly'],
    },
  ]

  if (!overrides) {
    return defaults
  }

  return defaults.map((base, idx) => ({ ...base, ...(overrides[idx] ?? {}) }))
}

function makeSession(overrides: Partial<Session> = {}): Session {
  return {
    id: 'sess-a1',
    projectId: repoA.id,
    ticketId: null,
    provider: 'claudeCode',
    profileId: null,
    model: 'claude-sonnet-4-6',
    mode: 'ask',
    status: 'idle',
    statusCode: null,
    statusDetail: null,
    lastSeq: 2,
    steering: 'queued',
    usage: null,
    createdAt: 100,
    startedAt: 100,
    endedAt: null,
    queuePosition: null,
    approvalMode: 'readOnly',
    effort: 'medium',
    cliSessionId: 'cli-a1',
    workflowStep: null,
    agentLabel: null,
    stepGroup: null,
    ...overrides,
  }
}

function makeDetail(session: Session, messages: SessionDetail['messages'] = [], events: SessionEvent[] = []): SessionDetail {
  return { session, messages, events }
}

function makeTerminal(overrides: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-1',
    projectId: repoA.id,
    ticketId: '',
    ticketKey: 'PROJECT',
    provider: 'claudeCode',
    kind: 'chat',
    profileId: null,
    model: 'claude-sonnet-4-6',
    effort: 'medium',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'default',
    cliSessionId: 'cli-a1',
    resumedFromSessionId: null,
    workspacePath: repoA.repoPath,
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: false,
    exitCode: null,
    errorDetail: null,
    cols: 80,
    rows: 24,
    createdAt: 100,
    startedAt: 100,
    endedAt: null,
    chatSessionId: 'sess-a1',
    ...overrides,
  }
}

interface FetchCall {
  url: string
  method: string
  body: unknown
}

function setupFetchMock(options?: {
  providers?: ProviderStatus[]
  sessionsByProject?: Record<string, Session[]>
  detailsBySession?: Record<string, SessionDetail>
  eventsBySession?: Record<string, SessionEvent[] | { events: SessionEvent[]; gap?: boolean; lastSeq?: number }>
  terminalsByProject?: Record<string, TerminalDescriptor[]>
  filesByProject?: Record<string, string[]>
  onStartSession?: (projectId: string, body: unknown) => Response | Promise<Response>
  onSendMessage?: (projectId: string, sessionId: string, body: unknown) => Response | Promise<Response>
}) {
  const calls: FetchCall[] = []
  const providers = options?.providers ?? makeProviders()
  const sessionsByProject = options?.sessionsByProject ?? {}
  const detailsBySession = options?.detailsBySession ?? {}
  const eventsBySession = options?.eventsBySession ?? {}
  const terminalsByProject = options?.terminalsByProject ?? {}
  const filesByProject = options?.filesByProject ?? {}

  vi.stubGlobal(
    'fetch',
    vi.fn(async (input: string | URL | Request, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
      const method = (init?.method ?? 'GET').toUpperCase()
      const rawBody = typeof init?.body === 'string' ? JSON.parse(init.body) : undefined
      calls.push({ url, method, body: rawBody })

      if (url === '/api/providers') {
        return Response.json(providers)
      }

      const approvalModesMatch = /^\/api\/projects\/([^/]+)\/approval-modes$/.exec(url)
      if (approvalModesMatch) {
        return Response.json({
          projectId: decodeURIComponent(approvalModesMatch[1]!),
          fullAccessConfirmed: false,
          fullAccessConfirmedAt: null,
          providers: [
            { provider: 'claudeCode', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess', 'readOnly'], updatedAt: null },
            { provider: 'codex', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess', 'readOnly'], updatedAt: null },
            { provider: 'geminiCli', approvalMode: 'readOnly', supportedModes: ['readOnly'], updatedAt: null },
          ],
        })
      }

      const slashMatch = /^\/api\/projects\/([^/]+)\/slash-commands/.exec(url)
      if (slashMatch) {
        return Response.json([
          { name: 'review', description: 'Review current changes', argumentHint: null, source: 'builtIn', action: 'send' },
          { name: 'model', description: 'Switch model', argumentHint: null, source: 'builtIn', action: 'app', appAction: 'model' },
        ])
      }

      const checkoutsMatch = /^\/api\/projects\/([^/]+)\/git\/checkouts$/.exec(url)
      if (checkoutsMatch) {
        const pid = decodeURIComponent(checkoutsMatch[1]!)
        return Response.json([{ id: `co-${pid}`, name: 'main', path: pid === repoA.id ? repoA.repoPath : repoB.repoPath, primary: true, branch: 'main', headSha: 'abc', holdsBase: true, ticketId: null, ticketKey: null, locked: null, busy: null, missing: false }])
      }

      const filesMatch = /^\/api\/projects\/([^/]+)\/git\/checkouts\/[^/]+\/files\/find/.exec(url)
      if (filesMatch) {
        const pid = decodeURIComponent(filesMatch[1]!)
        return Response.json({ paths: filesByProject[pid] ?? [], truncated: false })
      }

      const terminalsMatch = /^\/api\/projects\/([^/]+)\/terminals/.exec(url)
      if (terminalsMatch) {
        const pid = decodeURIComponent(terminalsMatch[1]!)
        return Response.json(terminalsByProject[pid] ?? [])
      }

      const startMatch = /^\/api\/projects\/([^/]+)\/sessions$/.exec(url)
      if (startMatch && method === 'POST') {
        const pid = decodeURIComponent(startMatch[1]!)
        if (options?.onStartSession) {
          return options.onStartSession(pid, rawBody)
        }
        const created = makeSession({ id: `new-${pid}`, projectId: pid, status: 'running' })
        return Response.json(created)
      }

      if (startMatch && method === 'GET') {
        const pid = decodeURIComponent(startMatch[1]!)
        return Response.json(sessionsByProject[pid] ?? [])
      }

      const eventsMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/?]+)\/events/.exec(url)
      if (eventsMatch && method === 'GET') {
        const sid = decodeURIComponent(eventsMatch[2]!)
        const payload = eventsBySession[sid] ?? { events: [], lastSeq: 0, gap: false }
        return Response.json(payload)
      }

      const msgMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/]+)\/messages$/.exec(url)
      if (msgMatch && method === 'POST') {
        const pid = decodeURIComponent(msgMatch[1]!)
        const sid = decodeURIComponent(msgMatch[2]!)
        if (options?.onSendMessage) {
          return options.onSendMessage(pid, sid, rawBody)
        }
        return Response.json(makeSession({ id: sid, projectId: pid, status: 'running' }))
      }

      const detailMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/?]+)$/.exec(url)
      if (detailMatch && method === 'GET') {
        const sid = decodeURIComponent(detailMatch[2]!)
        const detail = detailsBySession[sid]
        if (detail) {
          return Response.json(detail)
        }
        return Response.json({ error: 'Not found', code: 'not_found' }, { status: 404 })
      }

      const settingsMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/]+)\/settings$/.exec(url)
      if (settingsMatch && method === 'PATCH') {
        const pid = decodeURIComponent(settingsMatch[1]!)
        const sid = decodeURIComponent(settingsMatch[2]!)
        const existing = detailsBySession[sid]?.session ?? makeSession({ id: sid, projectId: pid })
        return Response.json({
          ...existing,
          model: (rawBody as { model?: string }).model ?? existing.model,
          effort: (rawBody as { effort?: string }).effort ?? existing.effort,
        })
      }

      const approvalPatchMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/]+)\/approval-mode$/.exec(url)
      if (approvalPatchMatch && method === 'PATCH') {
        const pid = decodeURIComponent(approvalPatchMatch[1]!)
        const sid = decodeURIComponent(approvalPatchMatch[2]!)
        const existing = detailsBySession[sid]?.session ?? makeSession({ id: sid, projectId: pid })
        return Response.json({
          ...existing,
          approvalMode: (rawBody as { approvalMode: Session['approvalMode'] }).approvalMode,
        })
      }

      const approvalPostMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/]+)\/approvals\/([^/]+)$/.exec(url)
      if (approvalPostMatch && method === 'POST') {
        const pid = decodeURIComponent(approvalPostMatch[1]!)
        const sid = decodeURIComponent(approvalPostMatch[2]!)
        return Response.json(makeSession({ id: sid, projectId: pid, status: 'running' }))
      }

      const queueMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/]+)\/queue$/.exec(url)
      if (queueMatch && method === 'GET') {
        return Response.json([])
      }

      const stopMatch = /^\/api\/projects\/([^/]+)\/sessions\/([^/]+)\/stop$/.exec(url)
      if (stopMatch && method === 'POST') {
        const pid = decodeURIComponent(stopMatch[1]!)
        const sid = decodeURIComponent(stopMatch[2]!)
        return Response.json(makeSession({ id: sid, projectId: pid, status: 'cancelled' }))
      }

      return Response.json([])
    }),
  )

  return calls
}

describe('ProjectChat', () => {
  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('renders the calm centered composer with no send button, hero, tiles, helper hints, or dead mic control', async () => {
    setupFetchMock()
    render(
      <ProjectChat
        project={repoA}
        projects={[repoA, repoB]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    const composer = await screen.findByTestId('project-chat-composer')
    expect(composer).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /send/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /microphone|mic|voice/i })).not.toBeInTheDocument()
    expect(screen.queryByRole('heading', { level: 1 })).not.toBeInTheDocument()
    expect(screen.queryByText(/press enter/i)).not.toBeInTheDocument()
    expect(composer.querySelector('[style]')).toBeNull()

    const folderTrigger = screen.getByTestId('project-folder-trigger')
    expect(composer.compareDocumentPosition(folderTrigger) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  })

  it('slots an independent microphone control when provided and blocks Enter while recording', async () => {
    const calls = setupFetchMock()
    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
        isMicRecording={true}
        renderMicControl={() => <button type="button" aria-label="Voice input slot">Mic</button>}
      />,
    )

    expect(await screen.findByRole('button', { name: 'Voice input slot' })).toBeInTheDocument()
    const input = screen.getByRole('textbox', { name: 'Message agent' })
    fireEvent.change(input, { target: { value: 'Dictating draft' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/sessions'))).toBe(false)
    })
    expect(input).toHaveValue('Dictating draft')
  })

  it('WS-01: disambiguates duplicate folder names by path and isolates drafts, sessions, and terminal context per project id', async () => {
    const sessionA = makeSession({ id: 'sess-a', projectId: repoA.id, status: 'idle' })
    const sessionB = makeSession({ id: 'sess-b', projectId: repoB.id, status: 'idle' })
    setupFetchMock({
      sessionsByProject: {
        [repoA.id]: [sessionA],
        [repoB.id]: [sessionB],
      },
      detailsBySession: {
        'sess-a': makeDetail(sessionA, [{ id: 'm-a', seq: 1, seqLast: 1, role: 'assistant', content: 'marker-a-content', status: 'complete', createdAt: 100, completedAt: 100 }]),
        'sess-b': makeDetail(sessionB, [{ id: 'm-b', seq: 1, seqLast: 1, role: 'assistant', content: 'marker-b-content', status: 'complete', createdAt: 100, completedAt: 100 }]),
      },
    })
    const onSelectProject = vi.fn()
    const onAddProject = vi.fn()

    const { rerender } = render(
      <ProjectChat
        project={repoA}
        projects={[repoA, repoB]}
        onSelectProject={onSelectProject}
        onAddProject={onAddProject}
      />,
    )

    expect(await screen.findByText('marker-a-content')).toBeInTheDocument()
    expect(screen.queryByText('marker-b-content')).not.toBeInTheDocument()

    // Disambiguate duplicate repo names in folder menu and search by path.
    fireEvent.click(screen.getByTestId('project-folder-trigger'))
    const menu = screen.getByRole('dialog', { name: 'Select repository' })
    expect(within(menu).getByText(repoA.repoPath)).toBeInTheDocument()
    expect(within(menu).getByText(repoB.repoPath)).toBeInTheDocument()
    expect(within(menu).queryByText(/environment/i)).not.toBeInTheDocument()

    const search = within(menu).getByRole('searchbox', { name: 'Search repositories' })
    fireEvent.change(search, { target: { value: 'B\\sandbox' } })
    expect(within(menu).queryByText(repoA.repoPath)).not.toBeInTheDocument()
    expect(within(menu).getByText(repoB.repoPath)).toBeInTheDocument()

    fireEvent.click(within(menu).getByRole('button', { name: /Open repository/i }))
    expect(onAddProject).toHaveBeenCalledTimes(1)

    // Draft in A, open Terminal showing A's path.
    const input = screen.getByRole('textbox', { name: 'Message agent' })
    fireEvent.change(input, { target: { value: 'Draft for repo A' } })
    fireEvent.click(screen.getByRole('button', { name: 'Terminal' }))
    expect(await screen.findByText(repoA.repoPath)).toBeInTheDocument()

    // Switch to B: must show B's session & empty draft, then Terminal shows B's path.
    rerender(
      <ProjectChat
        project={repoB}
        projects={[repoA, repoB]}
        onSelectProject={onSelectProject}
        onAddProject={onAddProject}
      />,
    )

    expect(await screen.findByText('marker-b-content')).toBeInTheDocument()
    expect(screen.queryByText('marker-a-content')).not.toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Message agent' })).toHaveValue('')
    fireEvent.click(screen.getByRole('button', { name: 'Terminal' }))
    expect(await screen.findByText(repoB.repoPath)).toBeInTheDocument()

    // Switch back to A: A's terminal view is restored with A's path, and switching to Chat preserves A's session and draft.
    rerender(
      <ProjectChat
        project={repoA}
        projects={[repoA, repoB]}
        onSelectProject={onSelectProject}
        onAddProject={onAddProject}
      />,
    )

    expect(await screen.findByText(repoA.repoPath)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Chat' }))
    expect(await screen.findByText('marker-a-content')).toBeInTheDocument()
    expect(screen.getByRole('textbox', { name: 'Message agent' })).toHaveValue('Draft for repo A')
  })

  it('CLI-02: warns when saved model disappears without auto-downgrading model or escalating permissions, and never invents context size', async () => {
    const savedKey = `kanbanshift.projectChat.v1.${repoA.id}`
    localStorage.setItem(
      savedKey,
      JSON.stringify({
        provider: 'claudeCode',
        model: 'claude-retired-model',
        effort: 'high',
        approvalMode: 'ask',
        draft: '',
        selectionStart: 0,
        selectionEnd: 0,
        view: 'chat',
        sessionId: null,
      }),
    )

    const calls = setupFetchMock()
    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(await screen.findByText(/Saved model claude-retired-model is no longer available/i)).toBeInTheDocument()

    // Open picker: saved retired model is not silently downgraded, Sonnet shows reported 200k context, Opus shows no fabricated context size.
    fireEvent.click(screen.getByTestId('project-agent-trigger'))
    const dialog = screen.getByRole('dialog', { name: 'Agent and model' })
    expect(within(dialog).getByText('200k context')).toBeInTheDocument()

    const opusOption = within(dialog).getByRole('radio', { name: /Opus 4\.6/i })
    expect(opusOption.textContent).not.toMatch(/context|200k|272k|1M/i)

    // Permission mode stays Manual (ask), never escalated.
    fireEvent.keyDown(dialog, { key: 'Escape' })
    expect(screen.getByRole('button', { name: 'Permission mode: Manual' })).toBeInTheDocument()

    // Sending without choosing a new model does not silently substitute another model.
    const input = screen.getByRole('textbox', { name: 'Message agent' })
    fireEvent.change(input, { target: { value: 'Hello' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/sessions'))).toBe(false)
    })
    expect(screen.getByText('Select an available model before sending.')).toBeInTheDocument()
  })

  it('CHAT-01: preserves draft and cursor across agent changes, file mentions, slash commands, IME, and Shift+Enter', async () => {
    const calls = setupFetchMock({
      filesByProject: {
        [repoA.id]: ['src/index.ts', 'README.md'],
      },
    })

    const { rerender } = render(
      <ProjectChat
        project={repoA}
        projects={[repoA, repoB]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    const input = (await screen.findByRole('textbox', { name: 'Message agent' })) as HTMLTextAreaElement
    fireEvent.change(input, { target: { value: 'Inspect  carefully' } })
    input.setSelectionRange(8, 8)
    fireEvent.select(input)

    // Change agent/model: draft and cursor position stay intact.
    fireEvent.click(screen.getByTestId('project-agent-trigger'))
    const picker = screen.getByRole('dialog', { name: 'Agent and model' })
    fireEvent.click(within(picker).getByRole('radio', { name: /Codex/i }))
    fireEvent.click(within(picker).getByRole('button', { name: 'Apply' }))

    expect(input.value).toBe('Inspect  carefully')
    expect(input.selectionStart).toBe(8)

    // Insert file reference via compact '+' menu at cursor position.
    fireEvent.click(screen.getByRole('button', { name: 'Add context' }))
    const contextMenu = screen.getByRole('menu', { name: 'Context options' })
    fireEvent.click(within(contextMenu).getByRole('menuitem', { name: /File reference/i }))
    const fileSearch = await screen.findByRole('searchbox', { name: 'Search files' })
    fireEvent.change(fileSearch, { target: { value: 'index' } })
    fireEvent.click(await screen.findByRole('option', { name: /src\/index\.ts/i }))

    expect(input.value).toBe('Inspect @src/index.ts carefully')
    expect(input.selectionStart).toBe('Inspect @src/index.ts'.length)

    // Switch to repo B and back to repo A: draft and cursor position restored.
    rerender(
      <ProjectChat
        project={repoB}
        projects={[repoA, repoB]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    await waitFor(() => {
      expect(screen.getByRole('textbox', { name: 'Message agent' })).toHaveValue('')
    })

    rerender(
      <ProjectChat
        project={repoA}
        projects={[repoA, repoB]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    const restored = (await screen.findByRole('textbox', { name: 'Message agent' })) as HTMLTextAreaElement
    expect(restored.value).toBe('Inspect @src/index.ts carefully')
    expect(restored.selectionStart).toBe('Inspect @src/index.ts'.length)

    // Shift+Enter inserts newline without sending.
    fireEvent.keyDown(restored, { key: 'Enter', shiftKey: true })
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/sessions'))).toBe(false)

    // IME composition Enter does not send.
    fireEvent.compositionStart(restored)
    fireEvent.keyDown(restored, { key: 'Enter', keyCode: 229 })
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/sessions'))).toBe(false)
    fireEvent.compositionEnd(restored)

    // Slash command menu opens and executes app action /model without losing draft.
    fireEvent.change(restored, { target: { value: '/mod' } })
    const slashMenu = await screen.findByTestId('slash-command-menu')
    expect(within(slashMenu).getByText('/model')).toBeInTheDocument()
    fireEvent.keyDown(restored, { key: 'Enter' })
    expect(await screen.findByRole('dialog', { name: 'Agent and model' })).toBeInTheDocument()
    fireEvent.keyDown(screen.getByRole('dialog', { name: 'Agent and model' }), { key: 'Escape' })

    // Plain Enter sends exactly once.
    fireEvent.change(restored, { target: { value: 'Send me once' } })
    fireEvent.keyDown(restored, { key: 'Enter' })
    fireEvent.keyDown(restored, { key: 'Enter' })

    await waitFor(() => {
      const posts = calls.filter((c) => c.method === 'POST' && c.url.endsWith(`/api/projects/${repoA.id}/sessions`))
      expect(posts).toHaveLength(1)
    })
  })

  it('CHAT-02: never auto-answers CLI trust, startup question, or permission dialogs and holds pending messages until ready', async () => {
    const gatedSession = makeSession({ id: 'sess-gate', projectId: repoA.id, status: 'awaitingApproval' })
    const calls = setupFetchMock({
      sessionsByProject: { [repoA.id]: [gatedSession] },
      detailsBySession: {
        'sess-gate': makeDetail(gatedSession, [], [
          { seq: 1, type: 'notice', at: 100, data: { code: 'answer_in_terminal', kind: 'trust', text: 'Trust this folder?' } },
        ]),
      },
    })
    const harness = createFakeRealtime()

    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        realtime={harness.realtime}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(await screen.findByRole('button', { name: /Answer in terminal/i })).toBeInTheDocument()
    const input = screen.getByRole('textbox', { name: 'Message agent' })
    fireEvent.change(input, { target: { value: 'yes' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    // Message MUST NOT be sent to answer the trust prompt.
    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.includes('/messages'))).toBe(false)
      expect(calls.some((c) => c.method === 'POST' && c.url.includes('/approvals/'))).toBe(false)
    })
    expect(screen.getByText(/waiting for the CLI prompt/i)).toBeInTheDocument()

    // Once CLI emits ready notice and becomes idle, the user can send explicitly.
    harness.emit([
      {
        id: 'ev-ready',
        type: 'SessionEvent',
        at: 200,
        projectId: repoA.id,
        sessionId: 'sess-gate',
        payload: { seq: 2, type: 'notice', at: 200, data: { code: 'prompt_ready', text: 'Ready' } },
      },
      {
        id: 'ev-idle',
        type: 'SessionChanged',
        at: 201,
        projectId: repoA.id,
        sessionId: 'sess-gate',
        payload: { session: { ...gatedSession, status: 'idle', lastSeq: 2 } },
      },
    ])

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: /Answer in terminal/i })).not.toBeInTheDocument()
    })

    // Still never auto-sent without explicit user confirmation or ready state send.
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/messages'))).toBe(false)
    fireEvent.keyDown(input, { key: 'Enter' })

    await waitFor(() => {
      const msgPosts = calls.filter((c) => c.method === 'POST' && c.url.endsWith(`/api/projects/${repoA.id}/sessions/sess-gate/messages`))
      expect(msgPosts).toHaveLength(1)
    })
  })

  it('CHAT-03: uses project-only session payloads with no ticket, team, or board requests and surfaces project_busy conflicts', async () => {
    const calls = setupFetchMock({
      onStartSession: () =>
        Response.json({ error: 'Another agent is already active in this project.', code: 'project_busy' }, { status: 409 }),
    })

    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(screen.queryByText(/team|worker|jira|create ticket/i)).not.toBeInTheDocument()
    const input = await screen.findByRole('textbox', { name: 'Message agent' })
    fireEvent.change(input, { target: { value: 'Explain architecture' } })
    fireEvent.keyDown(input, { key: 'Enter' })

    expect(await screen.findByRole('alert')).toHaveTextContent('Another agent is already active in this project.')
    expect(calls.some((c) => c.url.includes('/tickets'))).toBe(false)

    const startCall = calls.find((c) => c.method === 'POST' && c.url === `/api/projects/${repoA.id}/sessions`)
    expect(startCall).toBeDefined()
    const body = startCall!.body as Record<string, unknown>
    expect(body).not.toHaveProperty('ticketId')
    expect(body).not.toHaveProperty('workflowStep')
    expect(body).not.toHaveProperty('stepGroup')
    expect(body).not.toHaveProperty('agentLabel')
  })

  it('TERM-01: keeps one session id without duplicate transcript on Chat/Terminal switches and marks Gemini CLI as independent terminal', async () => {
    const session = makeSession({ id: 'sess-shared', projectId: repoA.id, status: 'idle', provider: 'claudeCode' })
    const geminiSession = makeSession({ id: 'sess-gem', projectId: repoB.id, status: 'running', provider: 'geminiCli', model: 'gemini-2.5-pro' })
    const term = makeTerminal({ terminalId: 'term-shared', projectId: repoA.id, chatSessionId: 'sess-shared' })
    const calls = setupFetchMock({
      sessionsByProject: { [repoA.id]: [session], [repoB.id]: [geminiSession] },
      detailsBySession: {
        'sess-shared': makeDetail(
          session,
          [{ id: 'm1', seq: 1, seqLast: 1, role: 'assistant', content: 'Ordered reply', status: 'complete', createdAt: 100, completedAt: 100 }],
          [{ seq: 1, type: 'delta', at: 100, data: { text: 'Ordered reply' } }],
        ),
        'sess-gem': makeDetail(geminiSession, [{ id: 'mg', seq: 1, seqLast: 1, role: 'assistant', content: 'Gemini reply', status: 'complete', createdAt: 100, completedAt: 100 }]),
      },
      terminalsByProject: {
        [repoA.id]: [term],
      },
    })

    const { rerender } = render(
      <ProjectChat
        project={repoA}
        projects={[repoA, repoB]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(await screen.findAllByText('Ordered reply')).toHaveLength(1)

    // Switch Chat -> Terminal -> Chat -> Terminal -> Chat.
    fireEvent.click(screen.getByRole('button', { name: 'Terminal' }))
    expect(await screen.findByText(/Shared session sess-shared/i)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Chat' }))
    fireEvent.click(screen.getByRole('button', { name: 'Terminal' }))
    fireEvent.click(screen.getByRole('button', { name: 'Chat' }))

    expect(screen.getAllByText('Ordered reply')).toHaveLength(1)
    expect(calls.filter((c) => c.method === 'POST' && c.url.endsWith('/sessions'))).toHaveLength(0)

    // Gemini CLI does not share terminal: must explicitly indicate independent terminal while chat stays running.
    rerender(
      <ProjectChat
        project={repoB}
        projects={[repoA, repoB]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )
    expect(await screen.findByText('Gemini reply')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Terminal' }))
    expect(await screen.findByText(/Independent terminal/i)).toBeInTheDocument()
    expect(screen.getByText(/chat keeps running/i)).toBeInTheDocument()
  })

  it('TERM-02: reattaches live session via afterSeq replay on reconnect, ignores foreign events, and offers explicit recovery without auto-replay for interrupted sessions', async () => {
    const interrupted = makeSession({
      id: 'sess-dead',
      projectId: repoA.id,
      status: 'interrupted',
      statusCode: 'app_restarted',
      statusDetail: 'Process ended while closed.',
      lastSeq: 2,
    })
    const calls = setupFetchMock({
      sessionsByProject: { [repoA.id]: [interrupted] },
      detailsBySession: {
        'sess-dead': makeDetail(
          interrupted,
          [{ id: 'm1', seq: 1, seqLast: 1, role: 'user', content: 'Previous question', status: 'complete', createdAt: 100, completedAt: 100 }],
          [],
        ),
      },
      eventsBySession: {
        'sess-dead': {
          events: [{ seq: 3, type: 'notice', at: 300, data: { text: 'Replayed notice' } }],
          lastSeq: 3,
          gap: false,
        },
      },
    })
    const harness = createFakeRealtime()

    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        realtime={harness.realtime}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(await screen.findByText('Interrupted')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Resume' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Start new chat' })).toBeInTheDocument()

    // Never auto-replays messages or approvals.
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/messages'))).toBe(false)
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/approvals/'))).toBe(false)

    // Foreign-project event is ignored.
    harness.emit([
      {
        id: 'ev-foreign',
        type: 'SessionEvent',
        at: 250,
        projectId: repoB.id,
        sessionId: 'sess-dead',
        payload: { seq: 99, type: 'notice', at: 250, data: { text: 'Foreign leak' } },
      },
    ])
    expect(screen.queryByText('Foreign leak')).not.toBeInTheDocument()

    // Reconnect replays afterSeq=2 from project-scoped events endpoint.
    harness.triggerReconnect()
    await waitFor(() => {
      expect(screen.getByText('Replayed notice')).toBeInTheDocument()
    })
    expect(calls.some((c) => c.url.includes(`/api/projects/${repoA.id}/sessions/sess-dead/events?afterSeq=2`))).toBe(true)
  })

  it('shows a subtle placeholder on a blank composer while preserving no send button or noisy hints', async () => {
    setupFetchMock()
    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    const input = await screen.findByRole('textbox', { name: 'Message agent' })
    const placeholder = input.getAttribute('placeholder') ?? ''
    expect(placeholder.trim().length).toBeGreaterThan(0)
    expect(placeholder).not.toMatch(/press enter/i)
    expect(screen.queryByRole('button', { name: /send/i })).not.toBeInTheDocument()
  })

  it('guards against malformed non-string message content without crashing valid messages', async () => {
    const session = makeSession({ id: 'sess-bad-msg', projectId: repoA.id, status: 'idle' })
    const malformedMessages = [
      { id: 'm-null', seq: 1, seqLast: 1, role: 'assistant', content: null, status: 'complete', createdAt: 100, completedAt: 100 },
      { id: 'm-obj', seq: 2, seqLast: 2, role: 'user', content: { text: 'bad' }, status: 'complete', createdAt: 101, completedAt: 101 },
      { id: 'm-num', seq: 3, seqLast: 3, role: 'assistant', content: 42, status: 'complete', createdAt: 102, completedAt: 102 },
      { id: 'm-good', seq: 4, seqLast: 4, role: 'assistant', content: 'Valid message survives', status: 'complete', createdAt: 103, completedAt: 103 },
    ] as unknown as SessionDetail['messages']

    setupFetchMock({
      sessionsByProject: { [repoA.id]: [session] },
      detailsBySession: {
        'sess-bad-msg': makeDetail(session, malformedMessages, []),
      },
    })

    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
      />,
    )

    expect(await screen.findByText('Valid message survives')).toBeInTheDocument()
  })

  it('inserts transcript at cursor preserving prefix/suffix, blocks Enter while slot reports recording, and drops stale session transcripts', async () => {
    const session = makeSession({ id: 'sess-mic', projectId: repoA.id, status: 'idle' })
    const calls = setupFetchMock({
      sessionsByProject: { [repoA.id]: [session] },
      detailsBySession: { 'sess-mic': makeDetail(session, [], []) },
    })

    render(
      <ProjectChat
        project={repoA}
        projects={[repoA]}
        onSelectProject={vi.fn()}
        onAddProject={vi.fn()}
        renderMicControl={(slot) => {
          const extended = slot as typeof slot & {
            sessionId?: string | null
            onRecordingChange?: (recording: boolean) => void
            onInsertTranscript: (text: string, expectedSessionId?: string | null) => void
          }
          return (
            <div>
              <button type="button" onClick={() => extended.onRecordingChange?.(true)}>
                Start slot
              </button>
              <button type="button" onClick={() => extended.onRecordingChange?.(false)}>
                Stop slot
              </button>
              <button type="button" onClick={() => extended.onInsertTranscript('middle', extended.sessionId)}>
                Insert current
              </button>
              <button type="button" onClick={() => extended.onInsertTranscript('stale', 'other-session')}>
                Insert stale
              </button>
            </div>
          )
        }}
      />,
    )

    const input = (await screen.findByRole('textbox', { name: 'Message agent' })) as HTMLTextAreaElement
    await waitFor(() => {
      expect(calls.some((c) => c.url.endsWith('/sessions/sess-mic'))).toBe(true)
    })

    fireEvent.change(input, { target: { value: 'Prefix  suffix' } })
    input.setSelectionRange(7, 7)
    fireEvent.select(input)

    fireEvent.click(screen.getByRole('button', { name: 'Start slot' }))
    fireEvent.keyDown(input, { key: 'Enter' })
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/messages'))).toBe(false)

    // Stale session transcript is ignored.
    fireEvent.click(screen.getByRole('button', { name: 'Insert stale' }))
    expect(input.value).toBe('Prefix  suffix')

    // Valid transcript inserts at cursor preserving prefix and suffix without auto-submit.
    fireEvent.click(screen.getByRole('button', { name: 'Insert current' }))
    expect(input.value).toBe('Prefix middle suffix')
    expect(input.selectionStart).toBe('Prefix middle'.length)
    expect(calls.some((c) => c.method === 'POST' && c.url.includes('/messages'))).toBe(false)

    // After recording ends, pressing Enter submits explicitly.
    fireEvent.click(screen.getByRole('button', { name: 'Stop slot' }))
    fireEvent.keyDown(input, { key: 'Enter' })
    await waitFor(() => {
      expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/sessions/sess-mic/messages'))).toBe(true)
    })
  })
})
