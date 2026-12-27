import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../providers/providerApi'
import { StartTicketForm } from './StartTicketForm'
import { StartTicketModal } from './StartTicketModal'
import { TicketAgentsDialog } from './TicketAgentsDialog'
import type { Team, Workflow } from './workflowApi'

const json = (body: unknown, status = 200) =>
  new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const codex = {
  kind: 'codex',
  displayName: 'Codex',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'gpt-5.2-codex', displayName: 'GPT-5.2-Codex', isDefault: true, efforts: ['low', 'medium', 'high', 'xhigh'], defaultEffort: 'medium' },
  ],
  profiles: [],
} as unknown as ProviderStatus

const claude = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'claude-opus', displayName: 'Claude Opus', isDefault: true, efforts: ['low', 'medium', 'high', 'max'], defaultEffort: 'high' },
    { id: 'claude-sonnet', displayName: 'Claude Sonnet', isDefault: false, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
  ],
  profiles: [],
} as unknown as ProviderStatus

const preview = {
  branch: 'PROJ-10-team',
  path: 'C:/repo/.worktrees/PROJ-10-team',
  mode: 'worktree',
  baseBranch: 'main',
  branchExists: false,
  pathExists: false,
  branchCheckedOutAt: null,
  canReuse: false,
  mainTreeDirty: false,
  commands: [],
  problems: [],
}

function makeWorkflow(over: Partial<Workflow> = {}): Workflow {
  return {
    ticketId: 't1',
    projectId: 'p1',
    column: 'plan',
    substate: 'idle',
    reason: null,
    detail: null,
    revision: 1,
    budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
    workspacePath: 'C:/wt/PROJ-10',
    workspaceMode: 'worktree',
    branch: 'PROJ-10-team',
    codeProvider: 'codex',
    reviewProvider: 'claudeCode',
    codeModel: 'gpt-5.2-codex',
    codeEffort: 'medium',
    reviewModel: 'claude-opus',
    reviewEffort: 'medium',
    steps: [],
    acceptanceCriteria: null,
    plan: null,
    reviews: [],
    tests: [],
    allowedActions: [],
    ...over,
  }
}

describe('StartTicketForm Agent & options team editor', () => {
  it('configures both verification checks before starting a branch without a base commit', async () => {
    const formalSettings: unknown[] = []
    const starts: unknown[] = []
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      if (url === '/api/providers') return json([codex, claude])
      if (url === '/api/providers/additional') return json([])
      if (url.endsWith('/git/branches')) return json({ current: 'trunk', defaultBase: null, local: [], remote: [] })
      if (url.endsWith('/start/preview')) return json({ ...preview, baseBranch: null, unborn: true })
      if (url.endsWith('/formal/settings')) {
        formalSettings.push(JSON.parse(String(init?.body)))
        return json({ automatic: true })
      }
      if (url.endsWith('/formal')) return json({ automatic: false, run: null })
      if (url.endsWith('/qa')) return json({ setup: { cliFound: true, nodeFound: true }, applications: [] })
      if (url.endsWith('/approval-modes')) return json({ projectId: 'p1', fullAccessConfirmed: true, providers: [] })
      if (url.endsWith('/workflow/start')) {
        starts.push(JSON.parse(String(init?.body)))
        return json(makeWorkflow({ column: 'explain' }))
      }
      return json({})
    }))

    const onClose = vi.fn()
    render(<StartTicketModal open projectId="p1" ticketId="t1" ticketKey="PROJ-10" onClose={onClose} />)
    const start = screen.getByRole('dialog', { name: 'Start PROJ-10' })
    const formalButton = within(start).getByRole('button', { name: 'Formal Verification Required' })
    formalButton.focus()
    fireEvent.click(formalButton)
    const formal = screen.getByRole('dialog', { name: 'Formal Verification settings' })
    const automatic = await within(formal).findByRole('checkbox', { name: /Run formal verification/ })
    fireEvent.click(automatic)
    await waitFor(() => expect(automatic).toBeChecked())
    expect(formalSettings).toEqual([{ automatic: true }])
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(formal).not.toBeInTheDocument()
    expect(formalButton).toHaveFocus()
    expect(onClose).not.toHaveBeenCalled()

    fireEvent.click(within(start).getByRole('button', { name: 'Evidence Verification Optional' }))
    const evidence = screen.getByRole('dialog', { name: 'Evidence Verification settings' })
    fireEvent.click(await within(evidence).findByRole('button', { name: 'Add application' }))
    const application = within(evidence).getByRole('form', { name: 'Application' })
    expect(application).toBeVisible()
    expect(application.parentElement?.closest('form')).toBeNull()
    fireEvent.click(within(evidence).getByRole('button', { name: 'Close settings' }))
    expect(evidence).not.toBeInTheDocument()
    expect(starts).toEqual([])

    expect(await within(start).findByText(/Your first commit will establish its history/)).toBeVisible()
    const startButton = within(start).getByRole('button', { name: 'Start Explain' })
    await waitFor(() => expect(startButton).toBeEnabled())
    fireEvent.click(startButton)
    await waitFor(() => expect(starts).toHaveLength(1))
    expect(starts[0]).toMatchObject({ workspaceMode: 'worktree', reuseExisting: false })
    expect(starts[0]).not.toHaveProperty('baseBranch')
    expect(onClose).toHaveBeenCalledTimes(1)
  })

  it('loads project team default, supports Auto/Manual workers, preserves values on toggle, and sends team without overwriting project default', async () => {
    const projectDefaultTeam: Team = {
      implementation: { mode: 'multi', selection: 'auto', maxWorkers: 2, workers: [] },
      codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
    }
    const calls: string[] = []
    let startedBody: unknown = null

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        calls.push(`${(init?.method ?? 'GET').toUpperCase()} ${url}`)

        if (url === '/api/providers') {
          return Promise.resolve(json([codex, claude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([]))
        }

        if (url.endsWith('/workflow-defaults')) {
          return Promise.resolve(json({ codeProvider: 'codex', reviewProvider: 'claudeCode', reviewModel: 'claude-sonnet', reviewEffort: 'high' }))
        }

        if (url.endsWith('/workflow-team')) {
          return Promise.resolve(json(projectDefaultTeam))
        }

        if (url.endsWith('/start/preview')) {
          return Promise.resolve(json(preview))
        }

        if (url.endsWith('/approval-modes')) {
          return Promise.resolve(json({ projectId: 'p1', fullAccessConfirmed: true, fullAccessConfirmedAt: 1, providers: [] }))
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ local: [{ name: 'main', isCurrent: true }], remote: [], defaultBase: 'main' }))
        }

        return Promise.resolve(json({}))
      }),
    )

    render(
      <StartTicketForm
        projectId="p1"
        ticketId="t1"
        busy={false}
        onStart={async (body) => {
          startedBody = body
          return true
        }}
      />,
    )

    const form = await screen.findByRole('form', { name: 'Start ticket' })
    fireEvent.click(within(form).getByRole('button', { name: /Agent & options/ }))

    const impl = within(form).getByRole('region', { name: 'Implementation' })
    const review = within(form).getByRole('region', { name: 'Code Review' })

    // Loaded project team default: Implementation starts in Multi-agent Auto (max 2), Code Review in Single agent.
    await waitFor(() => expect(within(impl).getByRole('radio', { name: 'Multi-agent' })).toBeChecked())
    expect(within(impl).getByText('Lead agent')).toBeInTheDocument()
    expect(within(impl).getByText('Primary')).toBeInTheDocument()
    expect(within(impl).getByText('Up to 2')).toBeInTheDocument()
    expect(within(impl).getByText('Lead automatically selects providers, models, reasoning and task assignments.')).toBeInTheDocument()
    expect(within(impl).getByText('Parallel execution · Separate worktrees · Shared context')).toBeInTheDocument()

    // xhigh is labeled Extra High and Medium is preselected.
    const implReasoning = within(impl).getByRole('radiogroup', { name: 'Lead agent reasoning' })
    expect(within(implReasoning).getByRole('radio', { name: 'Medium' })).toBeChecked()
    expect(within(implReasoning).getByRole('radio', { name: 'Extra High' })).toBeInTheDocument()

    // Code Review has Read-only badge and Reviewer label in single mode.
    expect(within(review).getByText('Read-only')).toBeInTheDocument()
    expect(within(review).getByText('Reviewer')).toBeInTheDocument()

    // Verification rows and footer summary.
    const verification = within(form).getByRole('region', { name: 'Verification' })
    expect(within(verification).getByText('Formal Verification')).toBeInTheDocument()
    expect(within(verification).getByText('Required')).toBeInTheDocument()
    expect(within(verification).getByText('Evidence Verification')).toBeInTheDocument()
    expect(within(verification).getByText('Optional')).toBeInTheDocument()
    expect(within(form).getByLabelText('Agent team summary')).toHaveTextContent('Up to 3 code agents1 reviewer')

    // Change max workers to 4, then switch Code Review to Multi-agent Manual with 2 duplicate-model workers.
    fireEvent.change(within(impl).getByLabelText('Workers maximum workers'), { target: { value: '4' } })
    expect(within(impl).getByText('Up to 4')).toBeInTheDocument()

    fireEvent.click(within(review).getByRole('radio', { name: 'Multi-agent' }))
    expect(within(review).getByText('Lead reviewer')).toBeInTheDocument()
    expect(within(review).getByText('Parallel review · Fresh sessions · Shared workspace')).toBeInTheDocument()
    fireEvent.click(within(review).getByRole('radio', { name: 'Manual' }))
    expect(within(review).getByText('1/10')).toBeInTheDocument()
    expect(within(review).getByRole('button', { name: 'Remove reviewer worker 1' })).toBeDisabled()

    fireEvent.click(within(review).getByRole('button', { name: 'Add' }))
    expect(within(review).getByText('2/10')).toBeInTheDocument()
    expect(within(review).getByRole('button', { name: 'Remove reviewer worker 1' })).toBeEnabled()
    expect(within(form).getByLabelText('Agent team summary')).toHaveTextContent('Up to 5 code agentsUp to 3 reviewers')

    // Toggling Auto <-> Manual and Single <-> Multi preserves every entered value.
    fireEvent.click(within(review).getByRole('radio', { name: 'Auto' }))
    fireEvent.click(within(review).getByRole('radio', { name: 'Single agent' }))
    fireEvent.click(within(review).getByRole('radio', { name: 'Multi-agent' }))
    fireEvent.click(within(review).getByRole('radio', { name: 'Manual' }))
    expect(within(review).getByText('2/10')).toBeInTheDocument()

    fireEvent.click(within(impl).getByRole('radio', { name: 'Single agent' }))
    fireEvent.click(within(impl).getByRole('radio', { name: 'Multi-agent' }))
    expect((within(impl).getByLabelText('Workers maximum workers') as HTMLSelectElement).value).toBe('4')

    await waitFor(() => expect(within(form).getByRole('button', { name: 'Start Explain' })).toBeEnabled())
    fireEvent.click(within(form).getByRole('button', { name: 'Start Explain' }))

    await waitFor(() => expect(startedBody).not.toBeNull())
    expect(startedBody).toMatchObject({
      codeProvider: 'codex',
      codeEffort: 'medium',
      reviewProvider: 'claudeCode',
      reviewModel: 'claude-sonnet',
      reviewEffort: 'high',
      team: {
        implementation: { mode: 'multi', selection: 'auto', maxWorkers: 4, workers: [] },
        codeReview: {
          mode: 'multi',
          selection: 'manual',
          maxWorkers: 2,
          workers: [
            { provider: 'claudeCode', model: 'claude-sonnet', effort: 'high' },
            { provider: 'claudeCode', model: 'claude-sonnet', effort: 'high' },
          ],
        },
      },
    })
    expect(calls.some((entry) => entry.startsWith('PUT ') && entry.includes('/workflow-team'))).toBe(false)
  })
})

describe('TicketAgentsDialog', () => {
  it('saves team changes via PUT /team and shows 409 step_running message inline when a step is running', async () => {
    let failRunning = true
    const savedBodies: unknown[] = []
    const onClose = vi.fn()
    const onSaved = vi.fn()

    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url === '/api/providers') {
          return Promise.resolve(json([codex, claude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([]))
        }

        if (method === 'GET' && url === '/api/tickets/t1/workflow') {
          return Promise.resolve(json(makeWorkflow()))
        }

        if (method === 'PUT' && url === '/api/tickets/t1/workflow/team') {
          const body = JSON.parse(String(init?.body ?? '{}'))
          savedBodies.push(body)

          if (failRunning) {
            return Promise.resolve(
              json({ code: 'step_running', error: 'This step is running. Change its agents when it has finished, or stop it first.' }, 409),
            )
          }

          return Promise.resolve(json(makeWorkflow({ team: body as Team })))
        }

        return Promise.resolve(json({}))
      }),
    )

    render(<TicketAgentsDialog open={true} ticketId="t1" onClose={onClose} onSaved={onSaved} />)

    const dialog = await screen.findByRole('dialog', { name: 'Agents' })
    const impl = await within(dialog).findByRole('region', { name: 'Implementation' })
    fireEvent.click(within(impl).getByRole('radio', { name: 'Multi-agent' }))
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }))

    expect(await within(dialog).findByRole('alert')).toHaveTextContent(
      'This step is running. Change its agents when it has finished, or stop it first.',
    )
    expect(onClose).not.toHaveBeenCalled()

    failRunning = false
    fireEvent.click(within(dialog).getByRole('button', { name: 'Save' }))

    await waitFor(() => expect(onSaved).toHaveBeenCalledTimes(1))
    expect(onClose).toHaveBeenCalledTimes(1)
    expect(savedBodies.at(-1)).toMatchObject({
      implementation: { mode: 'multi', selection: 'auto', maxWorkers: 2, workers: [] },
      codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
    })
  })
})
