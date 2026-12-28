import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import viCatalog from '../../../locales/vi.json'
import { changeLanguage, resetLanguageForTests } from '../../lib/i18n'
import type { AdditionalCliReadiness, ProviderStatus } from '../providers/providerApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import { SETUP_NOTICE_DISMISSED_KEY, SetupNotice } from './SetupNotice'

function makeProvider(over: Partial<ProviderStatus> = {}): ProviderStatus {
  return {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'C:\\bin\\claude.exe',
    pathOverridden: false,
    version: '2.1.346',
    verifiedVersion: '2.1.346',
    versionVerified: true,
    auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 },
    models: [],
    profiles: [{ id: 'pr1', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
    loginCommand: 'claude auth login',
    installHint: 'npm install -g @anthropic-ai/claude-code',
    sandboxStatus: null,
    detectedAt: 1,
    ...over,
  }
}

function makeAdditionalProvider(over: Partial<AdditionalCliReadiness> = {}): AdditionalCliReadiness {
  return {
    kind: 'geminiCli',
    name: 'Gemini CLI',
    installed: true,
    version: '0.74.0',
    verifiedVersion: '0.74.0',
    versionVerified: true,
    jsonEvents: true,
    planMode: true,
    readyForAsk: false,
    allowedModes: [],
    blockedReason: 'Not configured.',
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
    ...over,
  }
}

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

describe('SetupNotice', () => {
  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
    resetLanguageForTests()
  })

  afterEach(() => {
    resetLanguageForTests()
    vi.unstubAllGlobals()
  })

  it('does not flash before initial state resolves, then shows both actions when neither provider nor Jira is ready', async () => {
    let resolveProviders: (list: ProviderStatus[]) => void = () => {}
    const onOpenProviders = vi.fn()
    const onOpenJira = vi.fn()
    const props = {
      onOpenProviders,
      onOpenJira,
      loadProviders: () => new Promise<ProviderStatus[]>((resolve) => {
        resolveProviders = resolve
      }),
      loadAdditionalProviders: () => Promise.resolve([]),
    }
    const { rerender } = render(<SetupNotice {...props} jiraStatus={undefined} />)
    expect(screen.queryByRole('region', { name: 'Setup notice' })).not.toBeInTheDocument()

    resolveProviders([makeProvider()])
    rerender(<SetupNotice {...props} jiraStatus="disconnected" />)

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(notice).toHaveTextContent('Finish setup:')
    expect(notice.querySelector('svg')).not.toBeNull()

    const providersButton = within(notice).getByRole('button', { name: 'Provider settings' })
    const jiraButton = within(notice).getByRole('button', { name: 'Connect Jira' })

    fireEvent.click(providersButton)
    expect(onOpenProviders).toHaveBeenCalledOnce()

    fireEvent.click(jiraButton)
    expect(onOpenJira).toHaveBeenCalledOnce()
  })

  it('shows only the Jira action when a primary provider is ready and Jira is disconnected', async () => {
    const readyClaude = makeProvider({
      auth: { state: 'loggedIn', method: 'oauth', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
    })

    render(
      <SetupNotice
        onOpenProviders={vi.fn()}
        onOpenJira={vi.fn()}
        loadProviders={() => Promise.resolve([readyClaude])}
        loadAdditionalProviders={() => Promise.reject(new Error('endpoint unavailable'))}
        jiraStatus="disconnected"
      />,
    )

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(within(notice).queryByRole('button', { name: 'Provider settings' })).not.toBeInTheDocument()
    expect(within(notice).getByRole('button', { name: 'Connect Jira' })).toBeInTheDocument()
  })

  it('treats a ready additional CLI (Gemini CLI) as a ready agent CLI', async () => {
    render(
      <SetupNotice
        onOpenProviders={vi.fn()}
        onOpenJira={vi.fn()}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([makeAdditionalProvider({ readyForAsk: true })])}
        jiraStatus="disconnected"
      />,
    )

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(within(notice).queryByRole('button', { name: 'Provider settings' })).not.toBeInTheDocument()
    expect(within(notice).getByRole('button', { name: 'Connect Jira' })).toBeInTheDocument()
  })

  it('shows only the provider action when Jira is connected and no agent CLI is ready', async () => {
    render(
      <SetupNotice
        onOpenProviders={vi.fn()}
        onOpenJira={vi.fn()}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        jiraStatus="connected"
      />,
    )

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(within(notice).getByRole('button', { name: 'Provider settings' })).toBeInTheDocument()
    expect(within(notice).queryByRole('button', { name: 'Connect Jira' })).not.toBeInTheDocument()
  })

  it('does not render when both an agent CLI is ready and Jira is connected', async () => {
    const loadProviders = vi.fn(() =>
      Promise.resolve([
        makeProvider({
          auth: { state: 'loggedIn', method: 'oauth', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
        }),
      ]),
    )

    render(
      <SetupNotice
        onOpenProviders={vi.fn()}
        onOpenJira={vi.fn()}
        loadProviders={loadProviders}
        loadAdditionalProviders={() => Promise.resolve([])}
        jiraStatus="connected"
      />,
    )

    await waitFor(() => {
      expect(loadProviders).toHaveBeenCalledOnce()
    })

    expect(screen.queryByRole('region', { name: 'Setup notice' })).not.toBeInTheDocument()
  })

  it('hides when dismissed, persists in sessionStorage, and stays hidden on remount', async () => {
    const props = {
      onOpenProviders: vi.fn(),
      onOpenJira: vi.fn(),
      loadProviders: () => Promise.resolve([makeProvider()]),
      loadAdditionalProviders: () => Promise.resolve([]),
      jiraStatus: 'disconnected' as const,
    }

    const { unmount } = render(<SetupNotice {...props} />)

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    const dismissButton = within(notice).getByRole('button', { name: 'Dismiss setup notice' })
    expect(dismissButton).toHaveAttribute('title', 'Dismiss setup notice')

    fireEvent.click(dismissButton)

    expect(screen.queryByRole('region', { name: 'Setup notice' })).not.toBeInTheDocument()
    expect(sessionStorage.getItem(SETUP_NOTICE_DISMISSED_KEY)).toBe('1')

    unmount()

    render(<SetupNotice {...props} />)
    await act(async () => {
      await Promise.resolve()
    })
    expect(screen.queryByRole('region', { name: 'Setup notice' })).not.toBeInTheDocument()
  })

  it('updates on ProviderChanged and shared Jira status updates', async () => {
    const { realtime, emit } = createFakeRealtime()
    let providers: ProviderStatus[] = [makeProvider()]
    const props = {
      realtime,
      onOpenProviders: vi.fn(),
      onOpenJira: vi.fn(),
      loadProviders: () => Promise.resolve(providers),
      loadAdditionalProviders: () => Promise.resolve([]),
    }
    const { rerender } = render(<SetupNotice {...props} jiraStatus="disconnected" />)

    const notice = await screen.findByRole('region', { name: 'Setup notice' })
    expect(within(notice).getByRole('button', { name: 'Provider settings' })).toBeInTheDocument()
    expect(within(notice).getByRole('button', { name: 'Connect Jira' })).toBeInTheDocument()

    providers = [
      makeProvider({
        auth: { state: 'loggedIn', method: 'oauth', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 2 },
      }),
    ]
    emit({ id: 'e1', type: 'ProviderChanged', at: 2, payload: { provider: 'claudeCode' } })

    await waitFor(() => {
      expect(screen.queryByRole('button', { name: 'Provider settings' })).not.toBeInTheDocument()
    })
    expect(screen.getByRole('button', { name: 'Connect Jira' })).toBeInTheDocument()

    rerender(<SetupNotice {...props} jiraStatus="connected" />)

    await waitFor(() => {
      expect(screen.queryByRole('region', { name: 'Setup notice' })).not.toBeInTheDocument()
    })
  })

  it('switches notice text and action buttons to Vietnamese live', async () => {
    render(
      <SetupNotice
        onOpenProviders={vi.fn()}
        onOpenJira={vi.fn()}
        loadProviders={() => Promise.resolve([makeProvider()])}
        loadAdditionalProviders={() => Promise.resolve([])}
        jiraStatus="disconnected"
      />,
    )

    expect(await screen.findByRole('region', { name: 'Setup notice' })).toBeInTheDocument()

    await act(async () => {
      await changeLanguage('vi')
    })

    const viNotice = screen.getByRole('region', { name: viCatalog['setupNotice.regionAria'] })
    expect(viNotice).toHaveTextContent(viCatalog['setupNotice.prefix'])
    expect(within(viNotice).getByRole('button', { name: viCatalog['setupNotice.providerSettings'] })).toBeInTheDocument()
    expect(within(viNotice).getByRole('button', { name: viCatalog['setupNotice.connectJira'] })).toBeInTheDocument()
    expect(within(viNotice).getByRole('button', { name: viCatalog['setupNotice.dismiss'] })).toBeInTheDocument()
  })
})
