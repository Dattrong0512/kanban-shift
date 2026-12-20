import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { ResumableSession, TerminalDescriptor } from '../../lib/terminals'
import { SessionsMenu } from './SessionsMenu'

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

describe('SessionsMenu', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('opens a running conversation and shows background sessions without launching another process', async () => {
    const live = { terminalId: 'live', provider: 'claudeCode', status: 'running', ticketId: 't1', cliSessionId: 'cli' }
    const background = { ...live, terminalId: 'hidden', hiddenAt: 1, cliSessionId: 'other' }
    vi.stubGlobal('fetch', vi.fn(async () => Response.json([
      { ...live, id: 'live', source: 'terminal', role: 'code', resume: { state: 'ready' } },
      { ...background, id: 'hidden', source: 'terminal', role: 'code', resume: { state: 'ready' } },
    ])))
    const focus = vi.fn()
    const launch = vi.fn()
    render(<SessionsMenu ticketId="t1" ticketKey="PROJ-1" projectId="p1" realtime={null}
      terminals={[live, background] as TerminalDescriptor[]}
      onResumeSession={launch} onFocusTerminal={focus} onSignIn={vi.fn()} />)
    const trigger = screen.getByRole('button', { name: 'Sessions for PROJ-1' })
    fireEvent.click(trigger)
    fireEvent.click(await screen.findByRole('button', { name: 'Open' }))
    expect(focus).toHaveBeenCalledWith('live')
    fireEvent.click(trigger)
    const group = screen.getByRole('region', { name: 'Running in background' })
    fireEvent.click(within(group).getByRole('button', { name: 'Show' }))
    expect(focus).toHaveBeenCalledWith('hidden')
    expect(launch).not.toHaveBeenCalled()
  })

  it('fetches resumable sessions newest-first and handles ready, busy conflict dialog, signed_out with live ProviderChanged, and blocked reasons', async () => {
    const now = Date.now()
    let signedIn = false
    const sessionsPayload = (): ResumableSession[] => [
      {
        id: 'sess-old',
        source: 'workflow',
        provider: 'claudeCode',
        model: 'claude-sonnet-5-5',
        effort: 'medium',
        role: 'code',
        workflowStep: 'plan',
        cliSessionId: 'cli-old',
        startedAt: now - 7_200_000,
        endedAt: now - 7_000_000,
        lastLine: 'Old plan step',
        resume: { state: 'transcript_missing', reason: 'The CLI no longer has this conversation' },
      },
      {
        id: 'term-busy',
        source: 'terminal',
        provider: 'codex',
        model: 'gpt-6.3-astra',
        effort: 'high',
        role: 'code',
        workflowStep: null,
        cliSessionId: 'codex-busy',
        startedAt: now - 1_200_000,
        endedAt: now - 600_000,
        lastLine: 'Edited DatasourceClient.cs',
        resume: { state: 'busy', reason: 'Another terminal is open', activeTerminalId: 'term-open-1' },
      },
      {
        id: 'term-signed-out',
        source: 'terminal',
        provider: 'claudeCode',
        model: 'claude-opus-5-5',
        effort: 'high',
        role: 'code',
        workflowStep: null,
        cliSessionId: 'claude-auth-1',
        startedAt: now - 300_000,
        endedAt: now - 120_000,
        lastLine: 'Latest session line',
        resume: signedIn
          ? { state: 'ready', reason: null }
          : { state: 'signed_out', reason: 'Sign in to Claude Code from Settings -> Providers to resume.' },
      },
      {
        id: 'term-missing-wt',
        source: 'terminal',
        provider: 'codex',
        model: null,
        effort: null,
        role: 'review',
        workflowStep: null,
        cliSessionId: 'codex-wt',
        startedAt: now - 9_000_000,
        endedAt: now - 8_800_000,
        lastLine: 'Old review',
        resume: { state: 'workspace_missing', reason: 'The workspace folder does not exist: C:\\wt\\DSDR-2468' },
      },
    ]

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/tickets/t1/resumable-sessions') {
          return Promise.resolve(Response.json(sessionsPayload()))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    const { realtime, emit } = fakeRealtime()
    const onResumeSession = vi.fn(async () => undefined)
    const onFocusTerminal = vi.fn()
    const onSignIn = vi.fn(async () => undefined)
    const onNewSession = vi.fn()

    render(
      <SessionsMenu
        ticketId="t1"
        ticketKey="DSDR-2468"
        projectId="p1"
        realtime={realtime}
        onResumeSession={onResumeSession}
        onFocusTerminal={onFocusTerminal}
        onSignIn={onSignIn}
        onNewSession={onNewSession}
      />,
    )

    fireEvent.click(screen.getByRole('button', { name: 'Sessions for DSDR-2468' }))
    const dialog = await screen.findByRole('dialog', { name: 'Resumable sessions' })
    await waitFor(() => expect(within(dialog).getByText('Latest session line')).toBeInTheDocument())

    // Verify newest-first ordering (Latest session line appears before Edited DatasourceClient.cs before Old plan step).
    const text = dialog.textContent ?? ''
    expect(text.indexOf('Latest session line')).toBeLessThan(text.indexOf('Edited DatasourceClient.cs'))
    expect(text.indexOf('Edited DatasourceClient.cs')).toBeLessThan(text.indexOf('Old plan step'))

    // Blocked sessions show exact server resume.reason and disabled Resume button.
    expect(within(dialog).getByText('The CLI no longer has this conversation')).toBeInTheDocument()
    expect(within(dialog).getByText('The workspace folder does not exist: C:\\wt\\DSDR-2468')).toBeInTheDocument()
    const disabledResumeButtons = within(dialog)
      .getAllByRole('button', { name: 'Resume' })
      .filter((btn) => (btn as HTMLButtonElement).disabled)
    expect(disabledResumeButtons).toHaveLength(2)

    // Signed-out session renders Sign in -> live ProviderChanged flips it to Resume.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Sign in' }))
    await waitFor(() => expect(onSignIn).toHaveBeenCalledWith('claudeCode'))

    signedIn = true
    emit([{ id: 'evt-p1', type: 'ProviderChanged', at: Date.now(), payload: { provider: 'claudeCode' } }])
    await waitFor(() => expect(within(dialog).queryByRole('button', { name: 'Sign in' })).not.toBeInTheDocument())

    // Busy session opens conflict dialog with Go to open terminal and Stop it and resume this one.
    const enabledResumes = within(dialog)
      .getAllByRole('button', { name: 'Resume' })
      .filter((btn) => !(btn as HTMLButtonElement).disabled)
    // Order: [0] = term-signed-out (now ready), [1] = term-busy (busy)
    fireEvent.click(enabledResumes[1]!)
    const conflictDialog = screen.getByRole('alertdialog')
    fireEvent.click(within(conflictDialog).getByRole('button', { name: 'Stop it and resume this one' }))

    await waitFor(() =>
      expect(onResumeSession).toHaveBeenCalledWith('t1', {
        provider: 'codex',
        model: 'gpt-6.3-astra',
        effort: 'high',
        role: 'code',
        permissionMode: undefined,
        resumeSessionId: undefined,
        cliSessionId: 'codex-busy',
        replaceTerminalId: 'term-open-1',
      }),
    )
  })
})
