import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { api } from '../../lib/api'
import type { TicketWorkflow } from '../workflow/useTicketWorkflow'
import { BrowserQaPanel } from './BrowserQaPanel'
import type { BrowserQa, QaApplication, QaBug, QaRun, QaSetup } from './browserQaApi'
import { qaResult } from './QaRunReport'
import { loadTicks } from './qaSelection'

vi.mock('../../lib/api', async (original) => ({
  ...(await original<typeof import('../../lib/api')>()),
  api: vi.fn(),
}))

const apiMock = vi.mocked(api)
const openSettings = vi.fn()

const setup: QaSetup = {
  cliFound: true,
  cliVersion: '0.1.27',
  cliPackage: '@playwright/cli@0.1.27',
  nodeFound: true,
  browser: 'msedge',
  providers: [
    { kind: 'claudeCode', name: 'Claude Code', available: true },
    { kind: 'codex', name: 'Codex', available: true },
    { kind: 'geminiCli', name: 'Gemini', available: false, reason: 'Not installed.' },
  ],
}

const account = (id: string, name: string) => ({ id, name, username: `${id}@test.com`, role: name, hasPassword: true })
const application = (id: string, name: string, accounts: ReturnType<typeof account>[]): QaApplication => ({
  id,
  name,
  workingDirectory: '',
  startCommand: 'npm run dev',
  url: 'http://localhost:5173/',
  timeLimitMinutes: 20,
  approvedAt: 1,
  accounts,
  parameters: [],
})
const applications = [
  application('a1', 'Customer Portal', [account('u1', 'Default User'), account('u2', 'Premium User')]),
  application('a2', 'Admin Portal', [account('u3', 'Administrator')]),
]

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
  apiMock.mockImplementation((path) => Promise.resolve(/\/qa(\/run)?$/.test(path) ? qa : {}) as never)
  render(<BrowserQaPanel projectId="p1" ticketId="t1" ticket={props} realtime={null} onOpenSettings={openSettings} />)
}

describe('BrowserQaPanel', () => {
  beforeEach(() => {
    apiMock.mockReset()
    openSettings.mockReset()
    localStorage.clear()
  })

  it('installs the CLI with the first run, but needs Node.js for that', async () => {
    show({ setup: { ...setup, cliFound: false, nodeFound: false }, applications })
    expect(await screen.findByText(/QA needs Node.js/)).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Run QA' })).toBeDisabled()
  })

  it('opens the settings when the project has no application', async () => {
    show({ setup, applications: [] })
    fireEvent.click(await screen.findByRole('button', { name: 'Set up Browser QA' }))
    expect(openSettings).toHaveBeenCalled()
    expect(screen.queryByRole('button', { name: 'Run QA' })).not.toBeInTheDocument()
  })

  it('runs the ticked accounts with the instructions, and remembers the choice', async () => {
    show({ setup, applications })
    const customer = await screen.findByRole('group', { name: 'Customer Portal' })
    const admin = screen.getByRole('group', { name: 'Admin Portal' })
    expect(within(customer).getByLabelText(/Premium User/)).toBeChecked()
    expect(within(admin).getByLabelText('Admin Portal')).not.toBeChecked()
    expect(screen.getByText('2 test combinations')).toBeInTheDocument()

    fireEvent.click(within(customer).getByLabelText(/Default User/))
    fireEvent.click(within(customer).getByLabelText(/Guest/))
    fireEvent.click(within(admin).getByLabelText('Admin Portal'))
    expect(screen.getByText('3 test combinations')).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Additional instructions (optional)'), { target: { value: 'Check export.' } })
    fireEvent.click(screen.getByRole('button', { name: 'Run QA' }))
    await waitFor(() =>
      expect(apiMock).toHaveBeenCalledWith('/api/tickets/t1/qa/run', {
        method: 'POST',
        body: {
          applications: [
            { id: 'a1', accountIds: ['u2'], guest: true },
            { id: 'a2', accountIds: ['u3'], guest: false },
          ],
          instructions: 'Check export.',
          provider: 'claudeCode',
        },
      }),
    )
    expect([...loadTicks('p1', applications)].sort()).toEqual(['a1/guest', 'a1/u2', 'a2/u3'])

    fireEvent.click(within(customer).getByLabelText('Customer Portal'))
    fireEvent.click(within(admin).getByLabelText('Admin Portal'))
    expect(screen.getByText('Choose at least one account or Guest.')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Run QA' })).toBeDisabled()
  })

  it('runs and cancels QA', async () => {
    show({ setup, applications })
    apiMock.mockImplementation(
      (path) => Promise.resolve(path.endsWith('/run') ? { setup, applications, run: qaRun({ status: 'running', phase: 'testing' }) } : { setup, applications }) as never,
    )
    fireEvent.click(await screen.findByRole('button', { name: 'Run QA' }))
    expect(await screen.findByText(/The workspace is locked until QA ends/)).toBeInTheDocument()
    expect(qaResult(qaRun({ status: 'running', phase: 'testing' }))).toMatchObject({ label: 'Testing', tone: 'running' })
    expect(screen.queryByRole('button', { name: 'Run QA' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith('/api/tickets/t1/qa/cancel', { method: 'POST' }))
  })

  it('shows a bug with its steps, criterion and screenshot, and sends it to the agent once', async () => {
    const files = [{ id: 'f1', kind: 'screenshot' as const, name: 'screenshot-01.png', label: 'Wrong password', sizeBytes: 10, deleted: false }]
    show({ setup, applications, run: qaRun({ bugs: [bug], files }) })
    expect(await screen.findByText(`1. ${bug.title}`)).toBeInTheDocument()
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
    show({ setup, applications, run: qaRun({ bugs: [bug] }) }, blocked)
    expect(await screen.findByRole('button', { name: 'Send to agent' })).toBeDisabled()
    expect(screen.getByText('The screenshot was deleted.')).toBeInTheDocument()
  })

  it('lets the user choose the agent, and names what an unavailable one needs', async () => {
    show({ setup, applications })
    const agent = (await screen.findByLabelText('Agent')) as HTMLSelectElement
    expect(agent.value).toBe('claudeCode')
    expect(screen.getByRole('option', { name: 'Gemini · Not installed.' })).toBeDisabled()

    fireEvent.change(agent, { target: { value: 'codex' } })
    fireEvent.click(screen.getByRole('button', { name: 'Run QA' }))
    await waitFor(() => expect(apiMock).toHaveBeenCalledWith('/api/tickets/t1/qa/run', expect.objectContaining({ body: expect.objectContaining({ provider: 'codex' }) })))
  })

  it('says "No bugs found" only for a complete run on unchanged code', () => {
    expect(qaResult(qaRun()).label).toBe('No bugs found')
    expect(qaResult(qaRun({ criteria: [{ key: 'AC-1', text: '', result: 'notTested' }] })).label).toBe('Partly tested')
    expect(qaResult(qaRun({ workspaceChanged: true })).label).toBe('Code changed during QA')
    expect(qaResult(qaRun({ status: 'failed' }))).toMatchObject({ label: 'Could not be checked', tone: 'warning' })
    expect(qaResult(qaRun({ status: 'cancelled' })).label).toBe('Cancelled')
    expect(qaResult(qaRun({ status: 'failed', bugs: [bug] })).label).toBe('1 bug found')
  })
})
