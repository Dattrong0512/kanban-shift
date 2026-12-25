import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Column, Workflow } from '../workflow/workflowApi'
import {
  isEvidenceSetupDismissed,
  isEvidenceSetupSkipped,
  resetEvidenceSetupSession,
} from './EvidenceSetupDialog'
import { TestWorkspace } from './TestWorkspace'

function stubWorkspace(column: Column, applications: unknown[] = []) {
  let currentApps = [...applications]
  const savedBodies: unknown[] = []

  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request, init?: RequestInit) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
      const method = (init?.method ?? 'GET').toUpperCase()

      if (url.endsWith('/qa/applications') && method === 'POST') {
        const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>
        savedBodies.push(body)
        const created = {
          id: 'app-1',
          name: body.name,
          workingDirectory: body.workingDirectory,
          startCommand: body.startCommand,
          url: body.url,
          loginPath: body.loginPath,
          timeLimitMinutes: body.timeLimitMinutes,
          approvedAt: 1,
          accounts: [],
          parameters: [],
        }
        currentApps = [created]
        return Promise.resolve(Response.json(created))
      }

      if (url.endsWith('/qa')) {
        return Promise.resolve(
          Response.json({
            setup: { cliFound: true, cliVersion: '0.1.27', cliPackage: '@playwright/cli', nodeFound: true, browser: 'msedge', providers: [] },
            applications: currentApps,
            run: null,
          }),
        )
      }

      if (url.endsWith('/formal')) {
        return Promise.resolve(Response.json({ solverFound: true, solverVersion: '5.5.0', automatic: false, run: null }))
      }

      if (url.endsWith('/test-changes')) {
        return Promise.resolve(Response.json({ status: 'clean', baseSha: 'abc', hash: null, files: [], approvedSource: null }))
      }

      if (url.includes('/acceptance')) {
        return Promise.resolve(Response.json({ fingerprint: 'tree1', ticketVersion: 1, confirmations: [] }))
      }

      const wf: Workflow = {
        ticketId: 't1',
        projectId: 'p1',
        column,
        substate: 'idle',
        reason: null,
        detail: null,
        revision: 1,
        budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } } as Workflow['budget'],
        workspacePath: 'C:/wt/PROJ-1',
        workspaceMode: 'worktree',
        branch: 'PROJ-1',
        codeProvider: 'claudeCode',
        reviewProvider: null,
        steps: [],
        acceptanceCriteria: null,
        plan: null,
        reviews: [],
        tests: [],
        allowedActions: ['runTests'],
      }
      return Promise.resolve(Response.json(wf))
    }),
  )

  return savedBodies
}

describe('EvidenceSetupDialog', () => {
  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
    resetEvidenceSetupSession()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('opens in Testing when the project has no Browser QA application and supports Skip for now', async () => {
    stubWorkspace('testing', [])
    const { unmount } = render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)

    const dialog = await screen.findByRole('dialog', { name: 'Set up Evidence Verification' })
    expect(within(dialog).getByRole('button', { name: 'Set up now' })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Skip for now' })).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: "Don't ask again" })).toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('button', { name: 'Skip for now' }))
    expect(screen.queryByRole('dialog', { name: 'Set up Evidence Verification' })).not.toBeInTheDocument()
    expect(isEvidenceSetupSkipped('p1')).toBe(true)
    expect(isEvidenceSetupDismissed('p1')).toBe(false)

    // Stays skipped for this session when re-opened.
    unmount()
    render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)
    await screen.findByRole('heading', { name: 'Verification' })
    expect(screen.queryByRole('dialog', { name: 'Set up Evidence Verification' })).not.toBeInTheDocument()
  })

  it('opens in Code Review and persists Don\'t ask again per project', async () => {
    stubWorkspace('codeReview', [])
    const { unmount } = render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)

    const dialog = await screen.findByRole('dialog', { name: 'Set up Evidence Verification' })
    fireEvent.click(within(dialog).getByRole('button', { name: "Don't ask again" }))
    expect(screen.queryByRole('dialog', { name: 'Set up Evidence Verification' })).not.toBeInTheDocument()
    expect(isEvidenceSetupDismissed('p1')).toBe(true)
    expect(isEvidenceSetupDismissed('p2')).toBe(false)

    // Another project still gets the prompt.
    unmount()
    render(<TestWorkspace projectId="p2" ticketId="t1" realtime={null} />)
    expect(await screen.findByRole('dialog', { name: 'Set up Evidence Verification' })).toBeInTheDocument()
  })

  it('does not open before Testing or when an application already exists', async () => {
    stubWorkspace('implement', [])
    const { unmount } = render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)
    await screen.findByRole('heading', { name: 'Verification' })
    expect(screen.queryByRole('dialog', { name: 'Set up Evidence Verification' })).not.toBeInTheDocument()
    unmount()

    stubWorkspace('testing', [
      {
        id: 'a1',
        name: 'Web',
        workingDirectory: '',
        startCommand: 'npm run dev',
        url: 'http://localhost:5173',
        timeLimitMinutes: 20,
        approvedAt: 1,
        accounts: [],
        parameters: [],
      },
    ])
    render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)
    await screen.findByRole('heading', { name: 'Verification' })
    expect(screen.queryByRole('dialog', { name: 'Set up Evidence Verification' })).not.toBeInTheDocument()
  })

  it('opens the existing QaApplicationForm when Set up now is clicked and reloads applications on save', async () => {
    const saved = stubWorkspace('testing', [])
    render(<TestWorkspace projectId="p1" ticketId="t1" realtime={null} />)

    const dialog = await screen.findByRole('dialog', { name: 'Set up Evidence Verification' })
    fireEvent.click(within(dialog).getByRole('button', { name: 'Set up now' }))

    const form = await screen.findByRole('form', { name: 'Application' })
    fireEvent.change(within(form).getByLabelText('Name'), { target: { value: 'Customer Portal' } })
    fireEvent.change(within(form).getByLabelText('Start command'), { target: { value: 'npm run dev' } })
    fireEvent.change(within(form).getByLabelText('Base URL'), { target: { value: 'http://localhost:5173' } })
    fireEvent.click(within(form).getByRole('checkbox', { name: /may run this start command/ }))
    fireEvent.click(within(form).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(saved).toHaveLength(1))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())
    await waitFor(() => expect(screen.queryByText('Setup required')).not.toBeInTheDocument())
  })
})
