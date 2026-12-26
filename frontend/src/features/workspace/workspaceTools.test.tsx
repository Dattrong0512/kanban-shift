import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { BringToLocalDialog } from './BringToLocalDialog'
import { WriterBar } from './WriterBar'

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}

afterEach(() => {
  vi.restoreAllMocks()
})

describe('WriterBar', () => {
  it('renders takeover decision card and sends choices', async () => {
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({
          holder: 'workflow',
          phase: 'idle',
          waitingFor: null,
          request: { id: 'req-1', text: 'Please update the copy', createdAt: 1 },
          queued: [],
        }),
      )
      .mockResolvedValueOnce(
        jsonResponse({
          holder: 'workflow',
          phase: 'pausing',
          waitingFor: 'npm test',
          request: null,
          queued: [],
        }),
      )

    render(<WriterBar projectId="p1" ticketId="t1" />)
    expect(await screen.findByText(/Please update the copy/)).toBeVisible()
    expect(screen.getByRole('button', { name: 'Run after workflow' })).toBeVisible()
    expect(screen.getByRole('button', { name: 'Pause & take over' })).toBeVisible()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeVisible()

    fireEvent.click(screen.getByRole('button', { name: 'Pause & take over' }))
    expect(await screen.findByText('Pausing… waiting for npm test')).toBeVisible()
    // Waiting goes on by itself, so the only choice is to stop it.
    expect(screen.queryByRole('button', { name: 'Run after workflow' })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Cancel takeover' })).toBeVisible()

    const body = JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))
    expect(body).toEqual({ requestId: 'req-1', choice: 'takeOver' })
  })

  it('says why a message is back and lets the running agent have it instead', async () => {
    const state = { holder: 'workflow', phase: 'idle', waitingFor: null, request: null, queued: [] }
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({ ...state, request: { id: 'req-1', text: 'Rename it', createdAt: 1, problem: 'The checkpoint could not be saved.' } }),
      )
      .mockResolvedValueOnce(jsonResponse(state))
    const onSendToStep = vi.fn().mockResolvedValue(true)

    render(<WriterBar projectId="p1" ticketId="t1" onSendToStep={onSendToStep} />)
    expect(await screen.findByText('The checkpoint could not be saved.')).toBeVisible()
    fireEvent.click(screen.getByRole('button', { name: 'Tell the running agent' }))

    await waitFor(() => expect(screen.queryByText('Rename it')).not.toBeInTheDocument())
    expect(onSendToStep).toHaveBeenCalledWith('Rename it')
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({ requestId: 'req-1', choice: 'cancel' })
  })

  it('renders Paused with Resume workflow and Waiting for chat with Cancel', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      jsonResponse({
        holder: 'chat',
        phase: 'paused',
        waitingFor: null,
        request: null,
        queued: [],
      }),
    )

    const { unmount } = render(<WriterBar projectId="p1" ticketId="t1" />)
    expect(await screen.findByText(/Workflow paused/)).toBeVisible()
    expect(screen.getByRole('button', { name: 'Resume workflow' })).toBeVisible()
    unmount()

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      jsonResponse({
        holder: 'chat',
        phase: 'waitingForChat',
        waitingFor: null,
        request: null,
        queued: [],
      }),
    )

    render(<WriterBar projectId="p1" ticketId="t2" />)
    expect(await screen.findByText('Waiting for chat')).toBeVisible()
    expect(screen.getByRole('button', { name: 'Cancel' })).toBeVisible()
  })
})

describe('BringToLocalDialog', () => {
  it('shows options with disabled reasons and submits selected mode', async () => {
    const onDone = vi.fn()
    const fetchMock = vi
      .spyOn(globalThis, 'fetch')
      .mockResolvedValueOnce(
        jsonResponse({
          target: { path: 'C:/repo', branch: 'main', clean: true },
          ticketBranch: 'feature/ks-1',
          ahead: 2,
          behind: 0,
          hasUncommitted: false,
          token: 'tok-1',
          conflicts: [],
          options: {
            checkout: { enabled: true, reason: null, fix: null },
            merge: { enabled: true, reason: null, fix: null },
            apply: { enabled: false, reason: 'No uncommitted changes.', fix: null },
          },
        }),
      )
      .mockResolvedValueOnce(jsonResponse({ path: 'C:/repo', branch: 'main' }))

    render(<BringToLocalDialog ticketId="t1" onDone={onDone} onClose={vi.fn()} />)
    expect(await screen.findByText('No uncommitted changes.')).toBeVisible()
    expect(screen.getByRole('radio', { name: /Apply changes/ })).toBeDisabled()

    fireEvent.click(screen.getByRole('radio', { name: /Merge into local/ }))
    fireEvent.click(screen.getByRole('button', { name: 'Bring to local' }))

    await waitFor(() => expect(onDone).toHaveBeenCalledWith({ path: 'C:/repo', branch: 'main' }))
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({ mode: 'merge', token: 'tok-1' })
  })
})
