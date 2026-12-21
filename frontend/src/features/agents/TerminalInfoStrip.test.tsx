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
    ticketKey: 'DSDR-2468',
    provider: 'claudeCode',
    profileId: null,
    model: 'claude-opus-5-5',
    effort: 'high',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'acceptEdits',
    cliSessionId: 'cli-sess-1',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo.worktrees\\DSDR-2468',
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
        id: 'claude-opus-5-5',
        displayName: 'Opus 5.5',
        isDefault: true,
        efforts: ['low', 'medium', 'high', 'max'],
        defaultEffort: 'high',
      },
      {
        id: 'claude-sonnet-5-5',
        displayName: 'Sonnet 5.5',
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
    model: 'claude-opus-5-5',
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
        terminal={makeTerminal()}
        active
        branch="DSDR-2468"
        agentSummary={makeSummary({ contextPercent: 53 })}
        providerStatus={makeProviderStatus()}
        onSwitchModelEffort={vi.fn()}
        onHandBack={onHandBack}
      />,
    )

    expect(screen.getByText('Claude Code')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Model: Opus 5.5' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Reasoning effort: High' })).toBeInTheDocument()
    expect(screen.getByText('Accept edits')).toBeInTheDocument()
    expect(screen.getByTestId('terminal-context-meter')).toHaveTextContent('Context53%')
    expect(screen.getByTestId('terminal-quota-meter')).toHaveTextContent('5h 20%·7d 8%')
    expect(screen.getByLabelText(/^Elapsed /)).toBeInTheDocument()

    // Branch copy copies full workspace path.
    fireEvent.click(screen.getByRole('button', { name: /Copy workspace path DSDR-2468/ }))
    expect(writeText).toHaveBeenCalledWith('C:\\Code\\repo.worktrees\\DSDR-2468')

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
    fireEvent.click(screen.getByRole('button', { name: 'Model: Opus 5.5' }))
    fireEvent.click(screen.getByRole('menuitemradio', { name: /Sonnet 5\.5/ }))

    const confirmDialog = screen.getByRole('alertdialog')
    expect(confirmDialog).toHaveTextContent('The agent is currently working')
    expect(onSwitchModelEffort).not.toHaveBeenCalled()

    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Switch and resume' }))
    await waitFor(() => expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument())
    expect(onSwitchModelEffort).toHaveBeenCalledWith(expect.objectContaining({ terminalId: 'term-1' }), {
      model: 'claude-sonnet-5-5',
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
      model: 'claude-opus-5-5',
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

  it('exposes Search, Clear, Copy workspace path, Broadcast toggle, New session, Stop agent, and Colors are limited inside the overflow menu', () => {
    const onOpenSearch = vi.fn()
    const onClear = vi.fn()
    const onToggleBroadcast = vi.fn()
    const onNewSession = vi.fn()
    const onStop = vi.fn()

    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        branch="DSDR-2468"
        colorsLimited
        diagnosticNote="WebGL unavailable; using DOM fallback"
        broadcastEnabled={false}
        onOpenSearch={onOpenSearch}
        onClear={onClear}
        onToggleBroadcast={onToggleBroadcast}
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
    expect(within(menu).getByRole('menuitemcheckbox', { name: /Broadcast input/ })).toHaveAttribute('aria-checked', 'false')
    expect(within(menu).getByRole('menuitem', { name: 'New session' })).toBeInTheDocument()
    expect(within(menu).getByRole('menuitem', { name: 'Stop agent' })).toBeInTheDocument()

    fireEvent.click(within(menu).getByRole('menuitem', { name: /Search/ }))
    expect(onOpenSearch).toHaveBeenCalledTimes(1)

    fireEvent.click(screen.getByRole('button', { name: 'More terminal actions' }))
    fireEvent.click(screen.getByRole('menuitemcheckbox', { name: /Broadcast input/ }))
    expect(onToggleBroadcast).toHaveBeenCalledTimes(1)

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
        branch="DSDR-2468"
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
        branch="DSDR-2468"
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

  it('renders an expandable session token control showing available Claude measurements and closes on Escape with focus restored', () => {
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

    const trigger = screen.getByTestId('terminal-tokens-trigger')
    expect(trigger).toHaveTextContent('Tokens16k')
    expect(trigger).toHaveAttribute('aria-expanded', 'false')

    fireEvent.click(trigger)
    expect(trigger).toHaveAttribute('aria-expanded', 'true')

    const dialog = screen.getByRole('dialog', { name: 'Session tokens' })
    expect(within(dialog).getByText('Input')).toBeInTheDocument()
    expect(within(dialog).getByText('1.2k')).toBeInTheDocument()
    expect(within(dialog).getByText('Output')).toBeInTheDocument()
    expect(within(dialog).getByText('450')).toBeInTheDocument()
    expect(within(dialog).getByText('Cache read')).toBeInTheDocument()
    expect(within(dialog).getByText('14k')).toBeInTheDocument()
    expect(within(dialog).getByText('Cache write')).toBeInTheDocument()
    expect(within(dialog).getByText('800')).toBeInTheDocument()
    expect(within(dialog).getByText('Total')).toBeInTheDocument()
    expect(within(dialog).getByText('16k')).toBeInTheDocument()
    expect(within(dialog).getByText('53% · 200k window')).toBeInTheDocument()
    expect(within(dialog).getByText('Reported cost')).toBeInTheDocument()
    expect(within(dialog).getByText('$0.14')).toBeInTheDocument()
    expect(within(dialog).getByText('Latest reported usage')).toBeInTheDocument()
    expect(dialog).not.toHaveTextContent(/ratio|hit rate/i)

    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog', { name: 'Session tokens' })).not.toBeInTheDocument()
    expect(trigger).toHaveAttribute('aria-expanded', 'false')
    expect(trigger).toHaveFocus()
  })

  it('shows only available fields for partial token telemetry without inventing missing totals or non-Claude cost', () => {
    render(
      <TerminalInfoStrip
        terminal={makeTerminal({ provider: 'codex' })}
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

    const trigger = screen.getByTestId('terminal-tokens-trigger')
    expect(trigger).toHaveTextContent('Tokens')
    expect(trigger).not.toHaveTextContent('10k')

    fireEvent.click(trigger)
    const dialog = screen.getByRole('dialog', { name: 'Session tokens' })
    expect(within(dialog).getByText('Input')).toBeInTheDocument()
    expect(within(dialog).getByText('10k')).toBeInTheDocument()
    expect(within(dialog).getByText('Output')).toBeInTheDocument()
    expect(within(dialog).getByText('200')).toBeInTheDocument()
    expect(within(dialog).getByText('Cache read')).toBeInTheDocument()
    expect(within(dialog).getByText('8.0k')).toBeInTheDocument()
    expect(within(dialog).queryByText('Cache write')).not.toBeInTheDocument()
    expect(within(dialog).queryByText('Total')).not.toBeInTheDocument()
    expect(within(dialog).queryByText('Context')).not.toBeInTheDocument()
    expect(within(dialog).queryByText('Reported cost')).not.toBeInTheDocument()
  })

  it('preserves safe missing state when token telemetry is unavailable or empty', () => {
    const { rerender } = render(
      <TerminalInfoStrip
        terminal={makeTerminal({ provider: 'geminiCli' })}
        active
        agentSummary={makeSummary({ provider: 'geminiCli', contextPercent: null, tokenUsage: null })}
      />,
    )

    expect(screen.queryByTestId('terminal-tokens-trigger')).not.toBeInTheDocument()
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

    expect(screen.queryByTestId('terminal-tokens-trigger')).not.toBeInTheDocument()
    expect(screen.queryByText(/NaN/)).not.toBeInTheDocument()
  })

  it('folds session tokens into the +N details popover when narrow and expands breakdown inline', () => {
    render(
      <TerminalInfoStrip
        terminal={makeTerminal()}
        active
        forceNarrow
        branch="DSDR-2468"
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

    expect(screen.queryByTestId('terminal-tokens-trigger')).not.toBeInTheDocument()
    const foldBtn = screen.getByTestId('info-strip-folded-trigger')
    expect(foldBtn).toHaveTextContent('+6')

    fireEvent.click(foldBtn)
    const popover = screen.getByRole('dialog', { name: 'Session details' })
    const inlineTokensBtn = within(popover).getByRole('button', { name: '1.7k' })
    expect(inlineTokensBtn).toHaveAttribute('aria-expanded', 'false')

    fireEvent.click(inlineTokensBtn)
    expect(inlineTokensBtn).toHaveAttribute('aria-expanded', 'true')
    const breakdown = within(popover).getByTestId('terminal-tokens-breakdown')
    expect(within(breakdown).getByText('1.2k')).toBeInTheDocument()
    expect(within(breakdown).getByText('500')).toBeInTheDocument()
    expect(within(breakdown).getByText('1.7k')).toBeInTheDocument()
  })
})
