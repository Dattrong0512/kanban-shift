import { act, fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { TerminalDescriptor } from '../../lib/terminals'
import { SessionEndedBar } from './SessionEndedBar'
import { resetDockProvidersStore } from './useDockProviders'

function makeEndedTerminal(over: Partial<TerminalDescriptor> = {}): TerminalDescriptor {
  return {
    terminalId: 'term-ended',
    projectId: 'p1',
    ticketId: 't1',
    ticketKey: 'DSDR-2437',
    provider: 'codex',
    profileId: null,
    model: 'gpt-6.3-astra',
    effort: 'high',
    role: 'code',
    isReadOnly: false,
    permissionMode: 'default',
    cliSessionId: 'codex-cli-7',
    resumedFromSessionId: null,
    workspacePath: 'C:\\Code\\repo.worktrees\\DSDR-2437',
    codexHomePath: null,
    status: 'interrupted',
    waitingCode: null,
    waitingDetail: null,
    holdsWorkspaceLease: false,
    exitCode: null,
    errorDetail: null,
    cols: 80,
    rows: 24,
    createdAt: 1000,
    startedAt: 1001,
    endedAt: 5000,
    resume: { state: 'ready', reason: null },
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

describe('SessionEndedBar', () => {
  afterEach(() => {
    resetDockProvidersStore()
    vi.restoreAllMocks()
  })

  it('renders Session ended with Resume session, New session, and Close actions', () => {
    const terminal = makeEndedTerminal()
    const onResume = vi.fn()
    const onNewSession = vi.fn()
    const onClose = vi.fn()

    render(
      <SessionEndedBar
        terminal={terminal}
        onResume={onResume}
        onNewSession={onNewSession}
        onClose={onClose}
      />,
    )

    expect(screen.getByText('Session ended')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Resume session' }))
    expect(onResume).toHaveBeenCalledWith(terminal)

    fireEvent.click(screen.getByRole('button', { name: 'New session' }))
    expect(onNewSession).toHaveBeenCalledWith(terminal)

    fireEvent.click(screen.getByRole('button', { name: 'Close' }))
    expect(onClose).toHaveBeenCalledWith('term-ended')
  })

  it('disables Resume session with exact server reason when transcript is missing', () => {
    render(
      <SessionEndedBar
        terminal={makeEndedTerminal({
          status: 'exited',
          exitCode: 0,
          resume: { state: 'transcript_missing', reason: 'The CLI no longer has this conversation' },
        })}
        onResume={vi.fn()}
        onNewSession={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    expect(screen.getByRole('button', { name: 'Resume session' })).toBeDisabled()
    expect(screen.getByText('The CLI no longer has this conversation')).toBeInTheDocument()
  })

  it('shows Sign in when signed_out and switches to Resume session on ProviderChanged', () => {
    const { realtime, emit } = fakeRealtime()
    const onSignIn = vi.fn()
    const onResume = vi.fn()
    const terminal = makeEndedTerminal({
      resume: { state: 'signed_out', reason: 'Sign in to Codex to resume.' },
    })

    render(
      <SessionEndedBar
        terminal={terminal}
        realtime={realtime}
        onResume={onResume}
        onSignIn={onSignIn}
        onNewSession={vi.fn()}
        onClose={vi.fn()}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Sign in' }))
    expect(onSignIn).toHaveBeenCalledWith('codex')

    emit([{ id: 'evt-p2', type: 'ProviderChanged', at: Date.now(), payload: { provider: 'codex', signedIn: true } }])
    fireEvent.click(screen.getByRole('button', { name: 'Resume session' }))
    expect(onResume).toHaveBeenCalledWith(terminal)
  })
})
