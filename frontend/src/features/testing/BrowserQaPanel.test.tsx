import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { api } from '../../lib/api'
import type { TicketWorkflow } from '../workflow/useTicketWorkflow'
import { BrowserQaPanel } from './BrowserQaPanel'
import type { BrowserQa, QaBug, QaRun } from './browserQaApi'
import { qaResult } from './QaRunReport'

vi.mock('../../lib/api', async (original) => ({
  ...(await original<typeof import('../../lib/api')>()),
  api: vi.fn(),
}))

const apiMock = vi.mocked(api)

const setup = {
  cliFound: true,
  cliVersion: '0.1.27',
  installCommand: 'npm install -g @playwright/cli@0.1.27',
  browser: 'msedge',
  providers: [
    { name: 'Claude Code', available: true },
    { name: 'Codex', available: false, reason: 'Codex can run commands without asking.' },
  ],
}

const settings = { startCommand: 'npm run dev', url: 'http://localhost:5173/', timeLimitMinutes: 20, approvedAt: 1 }

const bug: QaBug = {
  id: 'b1',
  number: 1,
  title: 'No message for a wrong password',
  severity: 'high',
  criterion: 'AC-2',
  steps: ['Open the sign-in page', 'Enter a wrong password'],
  expected: 'An error message',
  actual: 'Nothing happens',
  screenshotId: 'f1',
}

function qaRun(over: Partial<QaRun> = {}): QaRun {
  return {
    id: 'r1',
    number: 1,
    status: 'completed',
    phase: 'finishing',
    criteria: [{ key: 'AC-1', text: 'User can sign in', result: 'passed' }],
    bugs: [],
    files: [],
    actions: 12,
    workspaceChanged: false,
    revision: 1,
    startedAt: 1,
    endedAt: 2,
    ...over,
  }
}

function ticket(over: Partial<TicketWorkflow> = {}): TicketWorkflow {
  return {
    workflow: { workspacePath: 'C:\\work', allowedActions: ['changeCode'] } as unknown as TicketWorkflow['workflow'],
    loadError: null,
    busy: false,
    error: null,
    run: vi.fn(async (action) => {
      await action()
      return true
    }),
    ...over,
  }
}

function show(qa: BrowserQa, props: TicketWorkflow = ticket()) {
  apiMock.mockImplementation((path) => Promise.resolve(path.endsWith('/qa') ? qa : {}) as never)
  render(<BrowserQaPanel projectId="p1" ticketId="t1" ticket={props} realtime={null} />)
}

describe('BrowserQaPanel', () => {
  beforeEach(() => {
    apiMock.mockReset()
  })

  it('shows how to install the CLI and keeps Run QA disabled', async () => {
    show({ setup: { ...setup, cliFound: false }, settings })
    expect(await screen.findByText('npm install -g @playwright/cli@0.1.27')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Run QA' })).toBeDisabled()
  })

  it('saves the start command only after the user approves it, and asks again when it changes', async () => {
    show({ setup })
    const form = await screen.findByRole('form', { name: 'QA settings' })
    const save = within(form).getByRole('button', { name: 'Save' })
    const approve = within(form).getByRole('checkbox')
    fireEvent.change(within(form).getByLabelText('Start command'), { target: { value: 'npm start' } })
    fireEvent.change(within(form).getByLabelText('Address of the app'), { target: { value: 'http://localhost:5173' } })
    expect(save).toBeDisabled()
    fireEvent.click(approve)
    expect(save).toBeEnabled()
    fireEvent.change(within(form).getByLabelText('Start command'), { target: { value: 'npm run dev' } })
    expect(save).toBeDisabled()
    fireEvent.click(approve)
    fireEvent.click(save)
    await waitFor(() =>
      expect(apiMock).toHaveBeenCalledWith('/api/projects/p1/qa/settings', {
        method: 'PUT',
        body: { startCommand: 'npm run dev', url: 'http://localhost:5173', timeLimitMinutes: 20, approved: true },
      }),
    )
  })

  it('runs and cancels QA', async () => {
    show({ setup, settings })
    apiMock.mockImplementation(
      (path) => Promise.resolve(path.endsWith('/run') ? { setup, settings, run: qaRun({ status: 'running', phase: 'testing' }) } : { setup, settings }) as never,
    )
    fireEvent.click(await screen.findByRole('button', { name: 'Run QA' }))
    expect(await screen.findByText('Testing')).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: 'Run QA' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith('/api/tickets/t1/qa/cancel', { method: 'POST' }))
  })

  it('shows a bug with its steps, criterion and screenshot, and sends it to the agent once', async () => {
    const files = [{ id: 'f1', kind: 'screenshot' as const, name: 'screenshot-01.png', label: 'Wrong password', sizeBytes: 10, deleted: false }]
    show({ setup, settings, run: qaRun({ bugs: [bug], files }) })
    expect(await screen.findByText('1 bug found')).toBeInTheDocument()
    expect(screen.getByText('Enter a wrong password')).toBeInTheDocument()
    expect(screen.getByText('AC-2')).toBeInTheDocument()
    expect(screen.getByRole('img', { name: /Screenshot of bug 1/ })).toHaveAttribute('src', '/api/qa/files/f1')
    fireEvent.click(screen.getByRole('button', { name: 'Send to agent' }))
    expect(await screen.findByRole('button', { name: 'Sent' })).toBeDisabled()
    const call = apiMock.mock.calls.find(([path]) => path.includes('changeCode'))
    expect(JSON.stringify(call?.[1])).toContain('2. Enter a wrong password')
  })

  it('does not send a bug while the ticket cannot take a change, and says when the screenshot was deleted', async () => {
    const blocked = ticket({ workflow: { workspacePath: 'C:\\work', allowedActions: [] } as unknown as TicketWorkflow['workflow'] })
    show({ setup, settings, run: qaRun({ bugs: [bug] }) }, blocked)
    expect(await screen.findByRole('button', { name: 'Send to agent' })).toBeDisabled()
    expect(screen.getByText('The screenshot was deleted.')).toBeInTheDocument()
  })

  it('explains why the other agents are not offered', async () => {
    show({ setup, settings })
    expect(await screen.findByText(/QA runs with Claude Code/)).toBeInTheDocument()
    expect(screen.getByText('Codex can run commands without asking.')).toBeInTheDocument()
  })

  it('says "No bugs found" only for a complete run on unchanged code', () => {
    expect(qaResult(qaRun()).label).toBe('No bugs found')
    expect(qaResult(qaRun({ criteria: [{ key: 'AC-1', text: '', result: 'notTested' }] })).label).toBe('Partly tested')
    expect(qaResult(qaRun({ workspaceChanged: true })).label).toBe('Code changed during QA')
    expect(qaResult(qaRun({ status: 'failed' })).label).toBe('QA did not finish')
    expect(qaResult(qaRun({ status: 'cancelled' })).label).toBe('Cancelled')
    expect(qaResult(qaRun({ status: 'failed', bugs: [bug] })).label).toBe('1 bug found')
  })
})
