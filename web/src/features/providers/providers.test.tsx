import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ProvidersSettings } from './ProvidersSettings'
import type { ProviderStatus } from '../../lib/providers'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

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
  it('renders Ready (Ask only) and Blocked states for additional CLIs without a Sign in button', async () => {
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
    const openCodeBlocked = {
      kind: 'openCode',
      name: 'OpenCode',
      version: '1.19.6',
      verifiedVersion: '1.19.6',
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
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url.endsWith('check-additional')) {
          return Promise.resolve(json([geminiReady, openCodeBlocked]))
        }

        if (url.endsWith('/additional')) {
          return Promise.resolve(json([]))
        }

        return Promise.resolve(json([]))
      }),
    )
    render(<ProvidersSettings />)
    fireEvent.click(await screen.findByRole('button', { name: 'Check additional CLIs' }))
    expect(await screen.findByText('Gemini CLI 0.73.0')).toBeInTheDocument()
    const geminiCard = screen.getByRole('article', { name: 'Gemini CLI' })
    expect(within(geminiCard).getByText('Ready: Ask (read-only)')).toBeInTheDocument()
    expect(within(geminiCard).getByText(/Write & workflow steps — Blocked: The CLI cannot request host approval/)).toBeInTheDocument()
    expect(within(geminiCard).getByText('Exclusive MCP')).toBeInTheDocument()

    const openCodeCard = screen.getByRole('article', { name: 'OpenCode' })
    expect(within(openCodeCard).getByText('Blocked: Cannot enforce read-only tool permissions.')).toBeInTheDocument()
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
})
