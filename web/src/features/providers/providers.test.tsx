import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ProvidersSettings } from './ProvidersSettings'
import type { ProviderStatus } from '../../lib/providers'
import type { EventEnvelope, Realtime } from '../../lib/realtime'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

function createFakeRealtime() {
  const listeners = new Set<(events: EventEnvelope[]) => void>()
  const realtime = {
    subscribe(listener: (events: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    subscribeProject() {
      return () => undefined
    },
  } as unknown as Realtime

  const emit = (...events: EventEnvelope[]) => {
    act(() => {
      for (const listener of listeners) {
        listener(events)
      }
    })
  }

  return { realtime, emit }
}

afterEach(() => vi.unstubAllGlobals())

const claude: ProviderStatus = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: true,
  executablePath: 'C:\\Users\\dev\\.local\\bin\\claude.exe',
  pathOverridden: false,
  version: '2.0.1',
  verifiedVersion: '2.1.346',
  versionVerified: false,
  auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
  models: [
    { id: 'sonnet', displayName: 'Sonnet', isDefault: true },
    { id: 'opus', displayName: 'Opus', isDefault: false },
  ],
  profiles: [{ id: 'p1', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
  loginCommand: 'claude auth login',
  installHint: 'npm install -g @anthropic-ai/claude-code',
  sandboxStatus: null,
  detectedAt: 1,
}

const codex: ProviderStatus = {
  ...claude,
  kind: 'codex',
  displayName: 'Codex',
  installed: false,
  executablePath: null,
  version: null,
  verifiedVersion: '0.175.0',
  auth: { ...claude.auth, state: 'unknown' },
  models: [],
  profiles: [{ id: 'p2', provider: 'codex', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
  loginCommand: 'codex login',
  installHint: 'npm install -g @openai/codex',
}

describe('ProvidersSettings', () => {
  it('renders Ready (Ask only) and Blocked states for Gemini CLI without a Sign in button', async () => {
    const geminiBlocked = {
      kind: 'geminiCli',
      name: 'Gemini CLI',
      version: '0.73.0',
      verifiedVersion: '0.73.0',
      versionVerified: true,
      installed: true,
      jsonEvents: true,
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
    }
    const geminiReady = {
      kind: 'geminiCli',
      name: 'Gemini CLI',
      version: '0.73.0',
      verifiedVersion: '0.73.0',
      versionVerified: true,
      installed: true,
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
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url.endsWith('check-additional')) {
          return Promise.resolve(json([geminiReady]))
        }

        if (url.endsWith('/additional')) {
          return Promise.resolve(json([geminiBlocked]))
        }

        return Promise.resolve(json([]))
      }),
    )
    render(<ProvidersSettings />)
    const blockedCard = await screen.findByRole('article', { name: 'Gemini CLI' })
    expect(within(blockedCard).getByText('Blocked: Cannot enforce read-only tool permissions.')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Check additional CLIs' }))
    expect(await screen.findByText('Ready: Ask (read-only)')).toBeInTheDocument()
    const geminiCard = screen.getByRole('article', { name: 'Gemini CLI' })
    expect(within(geminiCard).getByText(/Write & workflow steps — Blocked: The CLI cannot request host approval/)).toBeInTheDocument()
    expect(within(geminiCard).getByText('Exclusive MCP')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Sign in' })).toBeNull()
  })

  it('shows status as icon + text, the unverified version and install hints', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json([claude, codex]))))
    render(<ProvidersSettings />)

    const claudeCard = await screen.findByRole('region', { name: 'Claude Code' })
    expect(within(claudeCard).getByText('Signed out')).toBeInTheDocument()
    expect(within(claudeCard).getByText(/Not verified \(tested with 2\.1\.346\)/)).toBeInTheDocument()
    expect(within(claudeCard).getByText('claude auth login')).toBeInTheDocument()
    const codexCard = screen.getByRole('region', { name: 'Codex' })
    expect(within(codexCard).getByText('npm install -g @openai/codex')).toBeInTheDocument()
    expect(within(codexCard).queryByRole('button', { name: 'Sign in' })).not.toBeInTheDocument()
  })

  it('opens the login console and refreshes the status', async () => {
    const calls: string[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url}`)

        if (url.endsWith('/login')) {
          return Promise.resolve(json({ opened: true }))
        }

        if (url.endsWith('/refresh')) {
          return Promise.resolve(json({ ...claude, auth: { ...claude.auth, state: 'loggedIn', account: 'dev@example.com', plan: 'pro' } }))
        }

        return Promise.resolve(json([claude, codex]))
      }),
    )
    render(<ProvidersSettings />)

    const card = await screen.findByRole('region', { name: 'Claude Code' })
    fireEvent.click(within(card).getByRole('button', { name: 'Sign in' }))
    expect(await within(card).findByRole('status')).toHaveTextContent('console window opened')
    fireEvent.click(within(card).getByRole('button', { name: 'Refresh' }))
    expect(await within(card).findByText('Signed in')).toBeInTheDocument()
    expect(within(card).getByText('dev@example.com')).toBeInTheDocument()
    expect(calls).toContain('POST /api/providers/claudeCode/login')
    expect(calls).toContain('POST /api/providers/claudeCode/refresh')
  })

  it('adds an API-key profile without echoing the key and surfaces server errors', async () => {
    const bodies: unknown[] = []
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url.endsWith('/profiles') && init?.method === 'POST') {
          bodies.push(JSON.parse(init.body as string))
          return Promise.resolve(json({ error: 'A profile with this name already exists.', code: 'duplicate' }, 409))
        }

        return Promise.resolve(json([claude, codex]))
      }),
    )
    render(<ProvidersSettings />)

    const card = await screen.findByRole('region', { name: 'Claude Code' })
    fireEvent.click(within(card).getByRole('button', { name: 'Add profile' }))
    const form = within(card).getByRole('form', { name: 'New Claude Code profile' })
    fireEvent.change(within(form).getByLabelText('Name'), { target: { value: 'Work' } })
    fireEvent.change(within(form).getByLabelText(/API key/), { target: { value: 'sk-test' } })
    fireEvent.click(within(form).getByRole('button', { name: 'Add' }))

    expect(await within(card).findByRole('alert')).toHaveTextContent('already exists')
    await waitFor(() => expect(bodies).toHaveLength(1))
    expect(bodies[0]).toEqual({ name: 'Work', authMode: 'apiKey', apiKey: 'sk-test' })
    expect(within(card).queryByText('sk-test')).not.toBeInTheDocument()
  })

  it('renders per-project default approval selectors with only supported levels and confirms Full access once per project', async () => {
    const puts: Array<{ url: string; body: unknown }> = []
    let confirmed = false
    let claudeMode = 'ask'
    let codexMode = 'ask'

    const geminiReady = {
      kind: 'geminiCli',
      name: 'Gemini CLI',
      version: '0.73.0',
      verifiedVersion: '0.73.0',
      versionVerified: true,
      installed: true,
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
      supportedApprovalModes: ['readOnly'],
    }

    const payload = () => ({
      projectId: 'proj-1',
      fullAccessConfirmed: confirmed,
      fullAccessConfirmedAt: confirmed ? 1234 : null,
      providers: [
        { provider: 'claudeCode', approvalMode: claudeMode, supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: 1234 },
        { provider: 'codex', approvalMode: codexMode, supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
        { provider: 'geminiCli', approvalMode: 'readOnly', supportedModes: ['readOnly'], updatedAt: null },
      ],
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude, codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiReady]))
        }

        if (url === '/api/projects/proj-1/approval-modes') {
          return Promise.resolve(json(payload()))
        }

        if (url.startsWith('/api/projects/proj-1/approval-modes/') && init?.method === 'PUT') {
          const body = JSON.parse(String(init.body)) as { approvalMode: string; confirmFullAccess?: boolean }
          puts.push({ url, body })

          if (url.endsWith('/claudeCode')) {
            claudeMode = body.approvalMode
          } else if (url.endsWith('/codex')) {
            codexMode = body.approvalMode
          }

          if (body.confirmFullAccess) {
            confirmed = true
          }

          return Promise.resolve(json(payload()))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(<ProvidersSettings projectId="proj-1" projectName="DemoRepo" />)

    const claudeSelect = await screen.findByRole('combobox', { name: 'Default approval level for Claude Code' })
    expect(within(claudeSelect).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Ask every time',
      'Auto-approve edits',
      'Full access',
    ])

    const geminiSelect = await screen.findByRole('combobox', { name: 'Default approval level for Gemini CLI' })
    expect(within(geminiSelect).getAllByRole('option').map((o) => o.textContent)).toEqual(['Read only'])
    expect(geminiSelect).toBeDisabled()

    // First time choosing Full access on DemoRepo shows confirmation dialog.
    fireEvent.change(claudeSelect, { target: { value: 'fullAccess' } })
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Enable Full access for DemoRepo?')
    fireEvent.click(screen.getByRole('button', { name: 'Enable Full access' }))

    await waitFor(() =>
      expect(puts).toContainEqual({
        url: '/api/projects/proj-1/approval-modes/claudeCode',
        body: { approvalMode: 'fullAccess', confirmFullAccess: true },
      }),
    )
    await waitFor(() => expect(claudeSelect).toHaveValue('fullAccess'))

    // Choosing Full access for Codex on the same confirmed project skips the confirmation dialog.
    const codexSelect = screen.getByRole('combobox', { name: 'Default approval level for Codex' })
    fireEvent.change(codexSelect, { target: { value: 'fullAccess' } })
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    await waitFor(() =>
      expect(puts).toContainEqual({
        url: '/api/projects/proj-1/approval-modes/codex',
        body: { approvalMode: 'fullAccess', confirmFullAccess: false },
      }),
    )
  })

  it('enables all three approval levels and ACP readiness status for Gemini CLI 0.74.0', async () => {
    const puts: Array<{ url: string; body: unknown }> = []
    let geminiMode = 'ask'
    let confirmed = false

    const geminiAcp = {
      kind: 'geminiCli',
      name: 'Gemini CLI',
      version: '0.74.0',
      verifiedVersion: '0.74.0',
      versionVerified: true,
      installed: true,
      jsonEvents: true,
      planMode: true,
      readyForAsk: true,
      allowedModes: ['ask', 'write'],
      blockedReason: null,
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
    }

    const payload = () => ({
      projectId: 'proj-1',
      fullAccessConfirmed: confirmed,
      fullAccessConfirmedAt: confirmed ? 1234 : null,
      providers: [
        { provider: 'claudeCode', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
        { provider: 'codex', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
        { provider: 'geminiCli', approvalMode: geminiMode, supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
      ],
    })

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/providers') {
          return Promise.resolve(json([claude, codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiAcp]))
        }

        if (url === '/api/projects/proj-1/approval-modes') {
          return Promise.resolve(json(payload()))
        }

        if (url === '/api/projects/proj-1/approval-modes/geminiCli' && init?.method === 'PUT') {
          const body = JSON.parse(String(init.body)) as { approvalMode: string; confirmFullAccess?: boolean }
          puts.push({ url, body })
          geminiMode = body.approvalMode

          if (body.confirmFullAccess) {
            confirmed = true
          }

          return Promise.resolve(json(payload()))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(<ProvidersSettings projectId="proj-1" projectName="DemoRepo" />)

    const geminiCard = await screen.findByRole('article', { name: 'Gemini CLI' })
    expect(within(geminiCard).getByText('Ready: Ask, Write & workflow (ACP)')).toBeInTheDocument()
    expect(within(geminiCard).getByText('Host approvals')).toBeInTheDocument()
    expect(within(geminiCard).queryByText(/Write & workflow steps — Blocked/)).not.toBeInTheDocument()

    const geminiSelect = within(geminiCard).getByRole('combobox', { name: 'Default approval level for Gemini CLI' })
    expect(geminiSelect).not.toBeDisabled()
    expect(within(geminiSelect).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Ask every time',
      'Auto-approve edits',
      'Full access',
    ])

    fireEvent.change(geminiSelect, { target: { value: 'autoEdits' } })
    await waitFor(() =>
      expect(puts).toContainEqual({
        url: '/api/projects/proj-1/approval-modes/geminiCli',
        body: { approvalMode: 'autoEdits', confirmFullAccess: false },
      }),
    )
    await waitFor(() => expect(geminiSelect).toHaveValue('autoEdits'))
  })

  it('hides profiles and per-project approval controls in compact mode even when projectId is passed', async () => {
    const requestedUrls: string[] = []
    const geminiReady = {
      kind: 'geminiCli',
      name: 'Gemini CLI',
      version: '0.74.0',
      verifiedVersion: '0.74.0',
      versionVerified: true,
      installed: true,
      jsonEvents: true,
      planMode: true,
      readyForAsk: true,
      allowedModes: ['ask', 'write'],
      blockedReason: null,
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
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        requestedUrls.push(url)

        if (url === '/api/providers') {
          return Promise.resolve(json([claude, codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiReady]))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(<ProvidersSettings compact projectId="proj-1" projectName="DemoRepo" />)

    const claudeCard = await screen.findByRole('region', { name: 'Claude Code' })
    expect(screen.queryByRole('heading', { name: 'Settings' })).not.toBeInTheDocument()

    // Detection, sign-in state, login command, and executable override remain visible.
    expect(within(claudeCard).getByText(claude.executablePath!)).toBeInTheDocument()
    expect(within(claudeCard).getByText('Signed out')).toBeInTheDocument()
    expect(within(claudeCard).getByRole('button', { name: 'Sign in' })).toBeInTheDocument()
    expect(within(claudeCard).getByText('claude auth login')).toBeInTheDocument()
    expect(within(claudeCard).getByRole('form', { name: 'Claude Code executable' })).toBeInTheDocument()

    const codexCard = screen.getByRole('region', { name: 'Codex' })
    expect(within(codexCard).getByText('npm install -g @openai/codex')).toBeInTheDocument()
    expect(within(codexCard).getByRole('form', { name: 'Codex executable' })).toBeInTheDocument()

    // Gemini CLI card renders cleanly with status, Check button, and executable override.
    const geminiCard = await screen.findByRole('article', { name: 'Gemini CLI' })
    expect(within(geminiCard).getByText('Ready: Ask, Write & workflow (ACP)')).toBeInTheDocument()
    expect(within(geminiCard).getByRole('form', { name: 'Gemini CLI executable' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Check additional CLIs' })).toBeInTheDocument()

    // Profiles and per-project approval controls are hidden and approval modes are never fetched.
    expect(screen.queryByRole('heading', { name: 'Profiles' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Add profile' })).not.toBeInTheDocument()
    expect(screen.queryByRole('combobox', { name: /Default approval level/ })).not.toBeInTheDocument()
    expect(requestedUrls.some((u) => u.includes('/approval-modes'))).toBe(false)
  })

  it('notifies onProvidersChange on initial load, refresh, save path, and realtime ProviderChanged', async () => {
    const { realtime, emit } = createFakeRealtime()
    const onProvidersChange = vi.fn()
    const claudeLoggedIn: ProviderStatus = {
      ...claude,
      auth: { ...claude.auth, state: 'loggedIn', account: 'dev@example.com', plan: 'pro' },
    }
    const claudeCustomPath: ProviderStatus = {
      ...claudeLoggedIn,
      executablePath: 'D:\\tools\\claude.exe',
      pathOverridden: true,
    }
    const codexInstalled: ProviderStatus = {
      ...codex,
      installed: true,
      executablePath: 'C:\\tools\\codex.exe',
      version: '0.175.0',
      versionVerified: true,
      auth: { ...codex.auth, state: 'loggedIn', account: 'dev@example.com' },
    }

    let currentList: ProviderStatus[] = [claude, codex]

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (url === '/api/providers') {
          return Promise.resolve(json(currentList))
        }

        if (url === '/api/providers/claudeCode/refresh' && init?.method === 'POST') {
          currentList = [claudeLoggedIn, codex]
          return Promise.resolve(json(claudeLoggedIn))
        }

        if (url === '/api/providers/claudeCode/path' && init?.method === 'PUT') {
          currentList = [claudeCustomPath, codex]
          return Promise.resolve(json(claudeCustomPath))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(<ProvidersSettings compact realtime={realtime} onProvidersChange={onProvidersChange} />)

    const claudeCard = await screen.findByRole('region', { name: 'Claude Code' })
    await waitFor(() => expect(onProvidersChange).toHaveBeenLastCalledWith([claude, codex]))

    fireEvent.click(within(claudeCard).getByRole('button', { name: 'Refresh' }))
    await waitFor(() => expect(onProvidersChange).toHaveBeenLastCalledWith([claudeLoggedIn, codex]))

    const pathForm = within(claudeCard).getByRole('form', { name: 'Claude Code executable' })
    fireEvent.change(within(pathForm).getByRole('textbox'), { target: { value: 'D:\\tools\\claude.exe' } })
    fireEvent.click(within(pathForm).getByRole('button', { name: 'Save path' }))
    await waitFor(() => expect(onProvidersChange).toHaveBeenLastCalledWith([claudeCustomPath, codex]))

    currentList = [claudeCustomPath, codexInstalled]
    emit({ id: 'evt-1', type: 'ProviderChanged', at: 2, payload: { kind: 'codex' } })
    await waitFor(() => expect(onProvidersChange).toHaveBeenLastCalledWith([claudeCustomPath, codexInstalled]))
  })
})
