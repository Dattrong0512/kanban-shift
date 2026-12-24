import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { api } from '../../lib/api'
import type { QaApplication, QaProject } from './browserQaApi'
import { QaApplicationsCard } from './QaApplicationsCard'

vi.mock('../../lib/api', async (original) => ({
  ...(await original<typeof import('../../lib/api')>()),
  api: vi.fn(),
}))

const apiMock = vi.mocked(api)
const setup = { cliFound: true, cliVersion: '0.1.27', cliPackage: '@playwright/cli@0.1.27', nodeFound: true, browser: 'msedge', providers: [] }
const portal: QaApplication = {
  id: 'a1',
  name: 'Customer Portal',
  workingDirectory: 'customer',
  startCommand: 'npm run dev',
  url: 'http://localhost:5173/',
  loginPath: '/login',
  timeLimitMinutes: 20,
  approvedAt: 1,
  accounts: [{ id: 'u1', name: 'Premium User', username: 'premium@test.com', role: 'Premium', hasPassword: true }],
  parameters: [
    { id: 'p1', key: 'TENANT_ID', value: 'tenant-01', secret: false },
    { id: 'p2', key: 'API_KEY', value: null, secret: true },
  ],
}

function show(project: QaProject, answers: Record<string, unknown> = {}) {
  apiMock.mockImplementation((path, init) => {
    const key = `${init?.method ?? 'GET'} ${path}`
    return Promise.resolve(key in answers ? answers[key] : project) as never
  })
  render(<QaApplicationsCard projectId="p1" />)
}

const callOf = (method: string, path: string) => apiMock.mock.calls.find(([p, init]) => p === path && init?.method === method)

describe('QaApplicationsCard', () => {
  beforeEach(() => {
    apiMock.mockReset()
  })

  it('installs the Playwright CLI by itself on the first visit', async () => {
    show({ setup: { ...setup, cliFound: false }, applications: [] }, { 'POST /api/qa/setup': setup })
    expect(await screen.findByText('Playwright CLI 0.1.27 is ready')).toBeInTheDocument()
    expect(apiMock.mock.calls.filter(([path]) => path === '/api/qa/setup')).toHaveLength(1)
  })

  it('keeps stored passwords and secrets when they are not typed again', async () => {
    show({ setup, applications: [portal] }, { 'PUT /api/qa/applications/a1': portal })
    expect(await screen.findByRole('cell', { name: '1' })).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit Customer Portal' }))
    const form = screen.getByRole('form', { name: 'Application' })
    const password = within(form).getByLabelText('Password of Premium User')
    expect(password).toHaveValue('')
    expect(password).toHaveAttribute('type', 'password')
    expect(password).toHaveAttribute('placeholder', '••••••••')
    expect(within(form).getByRole('button', { name: 'Save' })).toBeDisabled()

    // Accounts change without a new approval, because the command is the same.
    fireEvent.change(within(form).getByLabelText('Role of Premium User'), { target: { value: 'VIP' } })
    expect(within(form).getByRole('button', { name: 'Test connection' })).toBeDisabled()
    fireEvent.click(within(form).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(callOf('PUT', '/api/qa/applications/a1')).toBeDefined())
    expect(callOf('PUT', '/api/qa/applications/a1')?.[1]?.body).toMatchObject({
      approved: false,
      accounts: [{ id: 'u1', password: null, role: 'VIP' }],
      parameters: [
        { id: 'p1', value: 'tenant-01', secret: false },
        { id: 'p2', value: null, secret: true },
      ],
    })
  })

  it('fills the form from what the AI found, and saves only after the user approves the command', async () => {
    const found = { name: 'Admin Portal', workingDirectory: 'admin', startCommand: 'npm run dev', url: 'http://localhost:5174/', loginPath: null, reason: 'admin/package.json' }
    show(
      { setup, applications: [portal] },
      {
        'POST /api/projects/p1/qa/detect': [found, { ...found, name: 'Known', workingDirectory: 'customer', url: 'http://localhost:5173/' }],
        'POST /api/projects/p1/qa/applications': { ...portal, id: 'a2', name: 'Admin Portal' },
      },
    )
    fireEvent.click(await screen.findByRole('button', { name: 'Detect with AI' }))
    const list = await screen.findByRole('region', { name: 'Found applications' })
    expect(within(list).queryByText('Known')).not.toBeInTheDocument()
    fireEvent.click(within(list).getByRole('button', { name: 'Review and add' }))
    const form = screen.getByRole('form', { name: 'Application' })
    expect(within(form).getByLabelText('Working directory')).toHaveValue('admin')
    const approve = within(form).getByRole('checkbox', { name: /may run this start command/ })
    fireEvent.click(approve)
    fireEvent.change(within(form).getByLabelText('Start command'), { target: { value: 'npm start' } })
    expect(approve).not.toBeChecked()
    expect(within(form).getByRole('button', { name: 'Save' })).toBeDisabled()
    fireEvent.click(approve)
    fireEvent.click(within(form).getByRole('button', { name: 'Save' }))
    await waitFor(() => expect(callOf('POST', '/api/projects/p1/qa/applications')?.[1]?.body).toMatchObject({ name: 'Admin Portal', startCommand: 'npm start', approved: true }))
  })

  it('tests a saved application and shows why it failed', async () => {
    show({ setup, applications: [portal] }, { 'POST /api/qa/applications/a1/test': { ok: false, message: 'The start command ended with an error.', output: 'missing script: dev' } })
    fireEvent.click(await screen.findByRole('button', { name: 'Edit Customer Portal' }))
    fireEvent.click(screen.getByRole('button', { name: 'Test connection' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('ended with an error')
    expect(screen.getByText('missing script: dev')).toBeInTheDocument()
  })

  it('asks before it deletes an application', async () => {
    show({ setup, applications: [portal] }, { 'DELETE /api/qa/applications/a1': {} })
    fireEvent.click(await screen.findByRole('button', { name: 'Delete Customer Portal' }))
    expect(callOf('DELETE', '/api/qa/applications/a1')).toBeUndefined()
    fireEvent.click(within(screen.getByRole('alertdialog')).getByRole('button', { name: 'Delete' }))
    await waitFor(() => expect(callOf('DELETE', '/api/qa/applications/a1')).toBeDefined())
  })
})
