import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AgentSummary } from './agentApi'
import type { ProviderStatus } from '../providers/providerApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from './terminalApi'
import { TerminalInfoStrip } from './TerminalInfoStrip'
import { resetDockProvidersStore } from './useDockProviders'

function makeTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-1',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'SHOP-1051',
    provider: 'claudeCode',
    profileId: null,
    model: 'claude-opus-5-6',
    effort: 'high',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: 'cli-sess-1',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo.worktrees\\SHOP-1051',
    codexHomePath: null,
    status: 'running',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: true,
    exitCode: null,
    errorDetail: null,
    cols: 80,
    rows: 24,
    createdAt: Date.now() - 47 * 60 * 1000,
    startedAt: Date.now() - 47 * 60 * 1000,
    endedAt: null,
    ...over,
  }
}

function makeProviderStatus(over: Partial<ProviderStatus> = {}): ProviderStatus {
  return {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'C:\\tools\\claude.exe',
    pathOverridden: false,
    version: '2.1.352',
    verifiedVersion: '2.1.352',
    versionVerified: true,
    auth: {
      state: 'loggedIn',
      method: 'subscription',
      plan: 'max',
      account: 'dev@example.com',
      detail: null,
      checkedAt: Date.now(),
    },
    models: [
      {
        id: 'claude-opus-5-6',
        displayName: 'Opus 5.6',
        isDefault: true,
        efforts: ['low', 'medium', 'high', 'max'],
        defaultEffort: 'high',
      },
      {
        id: 'claude-sonnet-5-6',
        displayName: 'Sonnet 5.6',
        isDefault: false,
        efforts: ['low', 'medium', 'high'],
        defaultEffort: 'medium',
      },
    ],
    profiles: [],
    loginCommand: 'claude login',
    installHint: 'npm i -g @anthropic-ai/claude-code',
    sandboxStatus: null,
    detectedAt: Date.now(),
    quota: {
      windows: [
        { name: '5h', usedPercent: 20, resetsAt: Date.now() + 3_600_000, limited: false },
        { name: '7d', usedPercent: 8, resetsAt: Date.now() + 86_400_000, limited: false },
      ],
      limited: false,
      resetsAt: null,
      usingOverage: false,
      plan: 'max',
      updatedAt: Date.now(),
    },
    ...over,
  }
}

function makeSummary(over: Partial<AgentSummary> = {}): AgentSummary {
  return {
    ticketId: 't1',
    projectId: 'p1',
    status: 'running',
    provider: 'claudeCode',
    model: 'claude-opus-5-6',
    effort: 'high',
    lastLine: 'Running tests…',
    contextPercent: 53,
    needsUser: false,
    needsUserReason: null,
    updatedAt: Date.now(),
    ...over,
  }
}

function fakeRealtime() {
  const listeners = new Set<(batch: EventEnvelope[]) => void>()
  const realtime = {
    subscribeProject: () => () => undefined,
    subscribe(listener: (batch: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    onReconnected: () => () => undefined,
  } as unknown as Realtime

  const emit = (batch: EventEnvelope[]) => {
    act(() => {
      listeners.forEach((l) => l(batch))
    })
  }

  return { realtime, emit }
}

describe('TerminalInfoStrip', () => {
  afterEach(() => {
    resetDockProvidersStore()
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('renders provider, clickable model/effort, permission pill, branch copy, context meter, 5h/7d quota meters, elapsed clock, and primary action', () => {
    const writeText = vi.fn(async () => undefined)
    vi.stubGlobal('navigator', { clipboard: { writeText } })
    const onHandBack = vi.fn()

    render(
      <TerminalInfoStrip
        terminal={makeTerminal({ model: 'opus' })}
        active
        branch="SHOP-1051"
        agentSummary={makeSummary({ contextPercent: 53 })}
        providerStatus={makeProviderStatus({
          models: [{ id: 'opus', resolvedId: 'claude-opus-5-6', displayName: 'Claude Opus 5.6', isDefault: true, efforts: ['medium', 'high'] }],
        })}
        onSwitchModelEffort={vi.fn()}
        onHandBack={onHandBack}
      />,
    )

    expect(screen.getByText('Claude Code')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Model: Opus 5.6' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reasoning effort: High' })).toBeInTheDocument()
    expect(screen.getByText('Accept edits')).toBeInTheDocument()
    expect(screen.getByTestId('terminal-context-meter')).toHaveTextContent('Context53%')
    expect(screen.getByTestId('terminal-quota-meter')).toHaveTextContent('5h 20%·7d 8%')
    expect(screen.getByLabelText(/^Elapsed /)).toBeInTheDocument()

    // Branch copy copies full workspace path.
    fireEvent.click(screen.getByRole('button', { name: /Copy workspace path SHOP-1051/ }))
    expect(writeText).toHaveBeenCalledWith('C:\\Code\\repo.worktrees\\SHOP-1051')

    // Contextual primary action for writable terminal holding lease is Hand back to workflow.
    fireEvent.click(screen.getByRole('button', { name: 'Hand back to workflow' }))
    expect(onHandBack).toHaveBeenCalledWith('term-1')
  })

  it('highlights context above 70% in warning tone and quota windows above 70% / 90% in warning / danger tones', () => {
    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        agentSummary={makeSummary({ contextPercent: 82 })}
        providerStatus={makeProviderStatus({
          quota: {
            windows: [
              { name: '5h', usedPercent: 76, resetsAt: Date.now() + 1_800_000, limited: false },
              { name: '7d', usedPercent: 94, resetsAt: Date.now() + 86_400_000, limited: false },
            ],
            limited: false,
            resetsAt: null,
            usingOverage: false,
            plan: 'max',
            updatedAt: Date.now(),
          },
        })}
      />,
    )

    const ctx = screen.getByTestId('terminal-context-meter')
    expect(ctx.className).toContain('text-warning')
    const quota = screen.getByTestId('terminal-quota-meter')
    expect(quota).toHaveTextContent('5h 76%')
    expect(quota).toHaveTextContent('7d 94%')
    expect(quota.innerHTML).toContain('text-warning')
    expect(quota.innerHTML).toContain('text-danger')
  })

  it('asks confirmation before switching model while agent is working, and switches effort directly when agent is idle', async () => {
    const onSwitchModelEffort = vi.fn()
    const { rerender } = render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        agentSummary={makeSummary({ status: 'running' })}
        providerStatus={makeProviderStatus()}
        onSwitchModelEffort={onSwitchModelEffort}
      />,
    )

    // Working agent -> picking a new model opens confirmation dialog.
    fireEvent.click(screen.getByRole('button', { name: 'Model: Opus 5.6' }))
    fireEvent.click(screen.getByRole('menuitemradio', { name: /Sonnet 5\.6/ }))

    const confirmDialog = screen.getByRole('alertdialog')
    expect(confirmDialog).toHaveTextContent('The agent is currently working')
    expect(onSwitchModelEffort).not.toHaveBeenCalled()

    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Switch and resume' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(onSwitchModelEffort).toHaveBeenCalledWith(expect.objectContaining({ terminalId: 'term-1' }), {
      model: 'claude-sonnet-5-6',
      effort: 'high',
    })

    // Idle agent (Your turn / completed) -> switching effort fires directly without confirmation.
    onSwitchModelEffort.mockClear()
    rerender(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        agentSummary={makeSummary({ status: 'completed' })}
        providerStatus={makeProviderStatus()}
        onSwitchModelEffort={onSwitchModelEffort}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Reasoning effort: High' }))
    fireEvent.click(screen.getByRole('menuitemradio', { name: 'Low' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(onSwitchModelEffort).toHaveBeenCalledWith(expect.objectContaining({ terminalId: 'term-1' }), {
      model: 'claude-opus-5-6',
      effort: 'low',
    })
  })

  it('shows Sign in when ended terminal is signed_out and auto-updates to Resume session on ProviderChanged', () => {
    const { realtime, emit } = fakeRealtime()
    const onSignIn = vi.fn()
    const onResumeTerminal = vi.fn()

    render(
      <TerminalInfoStrip
        terminal={makeTerminal({
          status: 'interrupted',
          holdsWorkspaceLease: false,
          resume: { state: 'signed_out', reason: 'Sign in to Claude Code to resume.' },
        })}
        active
        realtime={realtime}
        onSignIn={onSignIn}
        onResumeTerminal={onResumeTerminal}
      />,
    )

    const signInBtn = screen.getByRole('button', { name: 'Sign in' })
    fireEvent.click(signInBtn)
    expect(onSignIn).toHaveBeenCalledWith('claudeCode')

    // Emit ProviderChanged reporting Claude Code signed in -> button flips to Resume session.
    emit([
      {
        id: 'evt-auth-1',
        type: 'ProviderChanged',
        at: Date.now(),
        payload: { provider: 'claudeCode', authState: 'loggedIn' },
      },
    ])

    const resumeBtn = screen.getByRole('button', { name: 'Resume session' })
    expect(screen.queryByRole('button', { name: 'Sign in' })).not.toBeInTheDocument()
    fireEvent.click(resumeBtn)
    expect(onResumeTerminal).toHaveBeenCalledWith(expect.objectContaining({ terminalId: 'term-1' }))
  })

  it('exposes Search, Clear, Copy workspace path, New session, Stop agent, and Colors are limited inside the overflow menu without Broadcast clutter', () => {
    const onOpenSearch = vi.fn()
    const onClear = vi.fn()
    const onNewSession = vi.fn()
    const onStop = vi.fn()

    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        branch="SHOP-1051"
        colorsLimited
        diagnosticNote="WebGL unavailable; using DOM fallback"
        onOpenSearch={onOpenSearch}
        onClear={onClear}
        onNewSession={onNewSession}
        onStop={onStop}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'More terminal actions' }))
    const menu = screen.getByRole('menu', { name: 'Terminal actions' })
    expect(within(menu).getByTestId('terminal-colors-limited')).toHaveTextContent('Colors are limited')
    expect(within(menu).getByRole('menuitem', { name: /Search/ })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Clear' })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Copy workspace path' })).toBeInTheDocument()
    expect(within(menu).queryByRole('menuitemcheckbox', { name: /Broadcast/i })).not.toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'New session' })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Stop agent' })).toBeInTheDocument()

    fireEvent.click(within(menu).getByRole('menuitem', { name: /Search/ }))
    expect(onOpenSearch).toHaveBeenCalledTimes(1)

    fireEvent.click(screen.getByRole('button', { name: 'More terminal actions' }))
    fireEvent.click(screen.getByRole('menuitem', { name: 'Stop agent' }))
    expect(onStop).toHaveBeenCalledWith('term-1')
  })

  it('folds secondary metadata into a compact +N popover button when narrow (< 1100px)', () => {
    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        forceNarrow
        branch="SHOP-1051"
        agentSummary={makeSummary({ contextPercent: 53 })}
        providerStatus={makeProviderStatus()}
      />,
    )

    // Secondary items are folded out of the inline strip.
    expect(screen.queryByTestId('terminal-context-meter')).not.toBeInTheDocument()
    expect(screen.queryByTestId('terminal-quota-meter')).not.toBeInTheDocument()

    const foldBtn = screen.getByTestId('info-strip-folded-trigger')
    expect(foldBtn).toHaveTextContent('+5')

    fireEvent.click(foldBtn)
    const popover = screen.getByRole('dialog', { name: 'Session details' })
    expect(within(popover).getByText('Accept edits')).toBeInTheDocument()
    expect(within(popover).getByTestId('terminal-context-meter')).toHaveTextContent('53%')
    expect(within(popover).getByTestId('terminal-quota-meter')).toHaveTextContent('5h 20%·7d 8%')
  })

  it('compacts provider, reasoning effort, and hand-back label below 640px without dropping details', () => {
    const callbacks: ResizeObserverCallback[] = []
    vi.stubGlobal(
      'ResizeObserver',
      class MockResizeObserver {
        constructor(cb: ResizeObserverCallback) {
          callbacks.push(cb)
        }
        observe() {}
        unobserve() {}
        disconnect() {}
      },
    )

    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        branch="SHOP-1051"
        agentSummary={makeSummary({ contextPercent: 53 })}
        providerStatus={makeProviderStatus()}
        onHandBack={vi.fn()}
      />,
    )

    act(() => {
      callbacks[0]?.(
        [{ contentRect: { width: 420 } } as ResizeObserverEntry],
        {} as ResizeObserver,
      )
    })

    const handBackBtn = screen.getByRole('button', { name: 'Hand back to workflow' })
    expect(handBackBtn).toHaveTextContent('Hand back')

    const foldBtn = screen.getByTestId('info-strip-folded-trigger')
    expect(foldBtn).toHaveTextContent('+6')

    fireEvent.click(foldBtn)
    const popover = screen.getByRole('dialog', { name: 'Session details' })
    expect(within(popover).getByText('Claude Code')).toBeInTheDocument()
    expect(within(popover).getByText('High')).toBeInTheDocument()

    vi.unstubAllGlobals()
  })

  it('renders a compact SessionStatsTrigger pill that opens the full Session Statistics popover and closes on Escape with focus restored', async () => {
    const fetchMock = vi.fn(() =>
      Promise.resolve(
        Response.json({
          turns: 4,
          steps: 12,
          actualModel: 'claude-opus-5-6',
          provider: 'claudeCode',
          inputTokens: 1200,
          outputTokens: 450,
          cacheReadTokens: 14000,
          cacheCreationTokens: 800,
          totalTokens: 16450,
          contextUsedTokens: 106000,
          contextWindow: 200000,
          apiEquivalentUsd: 0.14,
          costSource: 'reported',
          avgSpeedTokPerSec: 120.5,
          peakSpeedTokPerSec: 185.0,
          latestSpeedTokPerSec: 142.2,
          latestOutputTokens: 450,
          latestTtftMs: 1400,
          cacheHitPercent: 87.5,
          modelTimeMs: 4200,
          toolTimeMs: 1800,
          firstTokenLatencyMs: 1400,
          recentTurns: [
            { atMs: 1000, outputTokens: 200, speedTokPerSec: 100.0, cacheHitPercent: 85.0, ttftMs: 1200 },
            { atMs: 2000, outputTokens: 450, speedTokPerSec: 142.2, cacheHitPercent: 87.5, ttftMs: 1400 },
          ],
          subagentCount: 0,
          subagentTokens: 0,
          combinedTotalTokens: 16450,
          requestCount: 4,
          toolCallCount: 6,
          subagentCacheHitPercent: null,
          subagentEstCostUsd: null,
          combinedEstCostUsd: 0.14,
          streamMode: 'terminal',
        }),
      ),
    )
    vi.stubGlobal('fetch', fetchMock)

    render(
      <TerminalInfoStrip
        terminal={makeTerminal({ provider: 'claudeCode' })}
        active
        agentSummary={makeSummary({
          contextPercent: 53,
          tokenUsage: {
            inputTokens: 1200,
            outputTokens: 450,
            cacheReadInputTokens: 14000,
            cacheCreationInputTokens: 800,
            totalTokens: 16450,
            contextWindow: 200000,
            reportedCostUsd: 0.14,
          },
        })}
        providerStatus={makeProviderStatus()}
      />,
    )

    const trigger = screen.getByTestId('session-stats-trigger')
    expect(trigger).toHaveTextContent('16k')
    expect(trigger).not.toHaveTextContent('·')
    expect(trigger).toHaveAttribute('aria-expanded', 'false')

    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')

    const dialog = await screen.findByRole('dialog', { name: 'Session statistics' })
    expect(fetchMock).toHaveBeenCalledWith('/api/tickets/t1/stats', expect.objectContaining({ method: 'GET' }))
    expect(within(dialog).queryByLabelText('Auto-compact at')).not.toBeInTheDocument()
    fireEvent.click(within(dialog).getByRole('button', { name: 'More statistics' }))
    expect(await within(dialog).findByText('4 / 12')).toBeInTheDocument()
    expect(within(dialog).getByText('claude-opus-5-6')).toBeInTheDocument()
    expect(within(dialog).getAllByText('16k').length).toBeGreaterThanOrEqual(1)
    expect(within(dialog).getAllByText('$0.14').length).toBeGreaterThanOrEqual(1)
    expect(within(dialog).getByText('87.5%')).toBeInTheDocument()
    expect(within(dialog).getByText('Terminal')).toBeInTheDocument()

    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: 'Session statistics' })).not.toBeInTheDocument()
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    expect(trigger).toHaveFocus()
  })

  it('shows honest fallback statistics for partial Codex telemetry without inventing non-Claude reported cost', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.reject(new Error('offline'))))

    render(
      <TerminalInfoStrip
        terminal={makeTerminal({ provider: 'codex', model: 'gpt-5.4' })}
        active
        agentSummary={makeSummary({
          provider: 'codex',
          contextPercent: null,
          tokenUsage: {
            inputTokens: 10000,
            outputTokens: 200,
            cacheReadInputTokens: 8000,
            cacheCreationInputTokens: null,
            totalTokens: null,
            contextWindow: null,
            reportedCostUsd: 0.99,
          },
        })}
      />,
    )

    const trigger = screen.getByTestId('session-stats-trigger')
    expect(trigger).toHaveTextContent('18k')

    fireEvent.click(trigger)
    const dialog = await screen.findByRole('dialog', { name: 'Session statistics' })
    fireEvent.click(within(dialog).getByRole('button', { name: 'More statistics' }))
    expect(within(dialog).getByText('gpt-5.4')).toBeInTheDocument()
    expect(within(dialog).queryByText('$0.99')).not.toBeInTheDocument()
    expect(within(dialog).getByText('44.4%')).toBeInTheDocument()
  })

  it('preserves safe missing state when token telemetry is unavailable or empty', () => {
    const { rerender } = render(
      <TerminalInfoStrip
        terminal={makeTerminal({ provider: 'geminiCli' })}
        active
        agentSummary={makeSummary({ provider: 'geminiCli', contextPercent: null, tokenUsage: null })}
      />,
    )

    expect(screen.queryByTestId('session-stats-trigger')).not.toBeInTheDocument()
    expect(screen.getByText('Gemini CLI')).toBeInTheDocument()

    rerender(
      <TerminalInfoStrip
        terminal={makeTerminal({ provider: 'geminiCli' })}
        active
        agentSummary={makeSummary({
          provider: 'geminiCli',
          contextPercent: null,
          tokenUsage: {
            inputTokens: 0,
            outputTokens: 0,
            cacheReadInputTokens: null,
            cacheCreationInputTokens: null,
            totalTokens: Number.NaN,
          },
        })}
      />,
    )

    expect(screen.queryByTestId('session-stats-trigger')).not.toBeInTheDocument()
    expect(screen.queryByText(/NaN/)).not.toBeInTheDocument()
  })

  it('folds compact SessionStatsTrigger into the +N details popover when narrow', async () => {
    vi.stubGlobal('fetch', vi.fn(() => Promise.reject(new Error('offline'))))

    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        forceNarrow
        branch="SHOP-1051"
        agentSummary={makeSummary({
          contextPercent: 53,
          tokenUsage: {
            inputTokens: 1200,
            outputTokens: 500,
            totalTokens: 1700,
          },
        })}
        providerStatus={makeProviderStatus()}
      />,
    )

    expect(screen.queryByTestId('session-stats-trigger')).not.toBeInTheDocument()
    const foldBtn = screen.getByTestId('info-strip-folded-trigger')
    expect(foldBtn).toHaveTextContent('+6')

    fireEvent.click(foldBtn)
    const popover = screen.getByRole('dialog', { name: 'Session details' })
    const trigger = within(popover).getByTestId('session-stats-trigger')
    expect(trigger).toHaveTextContent('1.7k')
    expect(trigger).toHaveAttribute('aria-expanded', 'false')

    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')
    const statsDialog = await within(popover).findByRole('dialog', { name: 'Session statistics' })
    fireEvent.click(within(statsDialog).getByRole('button', { name: 'More statistics' }))
    expect(within(statsDialog).getByText('1.7k')).toBeInTheDocument()
  })
})
