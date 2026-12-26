import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ProvidersSettings } from './ProvidersSettings'
import type { ProviderStatus } from './providerApi'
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

    fireEvent.click(screen.getByRole('button', { name: 'Check again' }))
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

  it('says which update brings the newest models', async () => {
    const modelNotice = 'Opus 5.6 needs Claude Code 2.1.354 or newer. Run `claude update`, then refresh.'
    vi.stubGlobal('fetch', vi.fn(() => Promise.resolve(json([{ ...claude, modelNotice }, codex]))))
    render(<ProvidersSettings />)

    const claudeCard = await screen.findByRole('region', { name: 'Claude Code' })
    expect(within(claudeCard).getByText(/Opus 5\.6 needs Claude Code 2\.1\.354 or newer/)).toBeInTheDocument()
    expect(within(claudeCard).getByText('claude update')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Codex' })).queryByText(/or newer/)).not.toBeInTheDocument()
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

  it('saves a long-lived Claude sign-in and removes it again', async () => {
    const token = 'sk-ant-oat01-example'
    const calls: string[] = []
    const active = { ...claude, auth: { ...claude.auth, state: 'loggedIn' as const, method: 'longLived', detail: 'Long-lived sign-in, saved on 2026-12-25.' } }
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${init?.method ?? 'GET'} ${url} ${typeof init?.body === 'string' ? init.body : ''}`.trim())

        if (url.endsWith('/long-lived/open')) {
          return Promise.resolve(json({ opened: true }))
        }

        if (url.endsWith('/long-lived')) {
          return Promise.resolve(json(init?.method === 'DELETE' ? claude : active))
        }

        return Promise.resolve(json([claude, codex]))
      }),
    )
    render(<ProvidersSettings />)

    const card = await screen.findByRole('region', { name: 'Claude Code' })
    fireEvent.click(within(card).getByRole('button', { name: 'Set up' }))
    fireEvent.click(within(card).getByRole('button', { name: 'Open console' }))
    await waitFor(() => expect(calls).toContain('POST /api/providers/claudeCode/long-lived/open'))
    const field = within(card).getByLabelText(/Paste the token here/)
    expect(field).toHaveAttribute('type', 'password')
    fireEvent.change(field, { target: { value: token } })
    await waitFor(() => expect(within(card).getByRole('button', { name: 'Save' })).toBeEnabled())
    fireEvent.click(within(card).getByRole('button', { name: 'Save' }))

    expect(await within(card).findByText(/Long-lived sign-in, saved on/)).toBeInTheDocument()
    expect(calls).toContain(`PUT /api/providers/claudeCode/long-lived ${JSON.stringify({ token })}`)
    fireEvent.click(within(card).getByRole('button', { name: 'Remove' }))
    expect(await within(card).findByText('Signed out')).toBeInTheDocument()
    expect(within(screen.getByRole('region', { name: 'Codex' })).queryByText('Long-lived sign-in')).not.toBeInTheDocument()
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

  it('omits per-project approval controls and does not fetch approval modes even when projectId is passed', async () => {
    const requestedUrls: string[] = []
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

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        requestedUrls.push(url)

        if (url === '/api/providers') {
          return Promise.resolve(json([claude, codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([geminiAcp]))
        }

        return Promise.resolve(json([]))
      }),
    )

    render(<ProvidersSettings />)

    const geminiCard = await screen.findByRole('article', { name: 'Gemini CLI' })
    expect(within(geminiCard).getByText('Ready: Ask, Write & workflow (ACP)')).toBeInTheDocument()
    expect(within(geminiCard).getByText('Host approvals')).toBeInTheDocument()
    expect(within(geminiCard).queryByText(/Write & workflow steps — Blocked/)).not.toBeInTheDocument()

    expect(screen.queryByRole('combobox', { name: /Default approval level/ })).not.toBeInTheDocument()
    expect(requestedUrls.some((u) => u.includes('/approval-modes'))).toBe(false)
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

    render(<ProvidersSettings compact />)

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
    expect(screen.getByRole('button', { name: 'Check again' })).toBeInTheDocument()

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

  it('auto-refreshes provider sign-in status on tab focus return after starting Sign in', async () => {
    const codexSignedOut: ProviderStatus = {
      ...codex,
      installed: true,
      executablePath: 'C:\\tools\\codex.exe',
      version: '0.175.0',
      versionVerified: true,
      auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
    }
    const codexSignedIn: ProviderStatus = {
      ...codexSignedOut,
      auth: { state: 'loggedIn', method: 'subscription', plan: 'plus', account: 'dev@example.com', detail: null, checkedAt: 2 },
    }

    let listCalls = 0
    let resolveStale!: (response: Response) => void
    const staleList = new Promise<Response>((resolve) => {
      resolveStale = resolve
    })
    const calls: string[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = (init?.method ?? 'GET').toUpperCase()
        calls.push(`${method} ${url}`)

        if (method === 'POST' && url === '/api/providers/codex/login') {
          return Promise.resolve(json({ opened: true }))
        }

        if (method === 'POST' && url === '/api/providers/codex/refresh') {
          return Promise.resolve(json(codexSignedIn))
        }

        if (url === '/api/providers') {
          return ++listCalls === 1 ? Promise.resolve(json([codexSignedOut])) : staleList
        }

        return Promise.resolve(json([]))
      }),
    )

    await act(async () => {
      render(<ProvidersSettings />)
    })
    const codexCard = screen.getByRole('region', { name: 'Codex' })
    await act(async () => {
      fireEvent.click(within(codexCard).getByRole('button', { name: 'Sign in' }))
    })
    expect(within(codexCard).getByRole('status')).toHaveTextContent('refreshes automatically')
    await act(async () => {
      fireEvent(window, new Event('focus'))
    })
    expect(listCalls).toBe(2)
    await act(async () => {
      resolveStale(json([codexSignedOut]))
    })
    expect(within(codexCard).getByText('Signed in')).toBeInTheDocument()
    expect(calls).toContain('POST /api/providers/codex/refresh')
  })
})
