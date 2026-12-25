import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { ProviderStatus } from '../providers/providerApi'
import type { Delivery, Workflow } from './workflowApi'
import { Board } from '../board/Board'
import { resolvePrimaryAction } from './primaryAction'
import { StartTicketForm } from './StartTicketForm'
import { StepProgressBar } from './StepProgressBar'

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

const claude = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'sonnet', displayName: 'Claude Sonnet 4.6 (claude-sonnet-4-6)', isDefault: true, efforts: ['low', 'medium', 'high'], defaultEffort: 'medium' },
    { id: 'opus', displayName: 'Claude Opus 4.6 (claude-opus-4-6)', isDefault: false, efforts: ['low', 'medium', 'high', 'max'], defaultEffort: 'high' },
  ],
  profiles: [],
} as unknown as ProviderStatus

const codex = {
  kind: 'codex',
  displayName: 'Codex',
  installed: true,
  auth: { state: 'loggedIn' },
  models: [
    { id: 'gpt-6.2-sol', displayName: 'GPT-6.2 Sol (gpt-6.2-sol)', isDefault: true, efforts: ['low', 'medium', 'high', 'xhigh'], defaultEffort: 'high' },
  ],
  profiles: [],
} as unknown as ProviderStatus

const workflow = (over: Partial<Workflow> = {}): Workflow => ({
  ticketId: 't1',
  projectId: 'p1',
  column: 'backlog',
  substate: 'idle',
  reason: null,
  detail: null,
  revision: 1,
  budget: { testingUsed: 0, codeReviewUsed: 0, implementationUsed: 0, limits: { testing: 3, codeReview: 3, implementation: 5 } },
  workspacePath: null,
  workspaceMode: null,
  branch: null,
  codeProvider: null,
  reviewProvider: null,
  steps: [],
  acceptanceCriteria: null,
  plan: null,
  reviews: [],
  tests: [],
  allowedActions: ['start'],
  ...over,
})

const startPreview = (problems: string[] = []) => ({
  branch: 'PROJ-1-sign-in',
  path: 'C:/repo/.worktrees/PROJ-1-sign-in',
  mode: 'worktree',
  baseBranch: 'main',
  branchExists: false,
  pathExists: false,
  branchCheckedOutAt: null,
  canReuse: false,
  mainTreeDirty: false,
  commands: ['git worktree add -b PROJ-1-sign-in C:/repo/.worktrees/PROJ-1-sign-in main'],
  problems,
})

const delivery = (over: Partial<Delivery> = {}): Delivery => ({
  status: 'uncommitted',
  workspacePath: 'C:/wt/PROJ-1',
  branch: 'PROJ-1-sign-in',
  files: [],
  upstream: null,
  commitsToPush: 0,
  pushCommand: 'git push -u origin PROJ-1-sign-in',
  secretWarnings: [],
  pushProblem: null,
  stepRunning: false,
  commitMessage: 'PROJ-1: Sign in',
  prDescription: '## PROJ-1',
  ...over,
})

const startForm = () => screen.getByRole('form', { name: 'Start ticket' })
const startButton = () => within(startForm()).getByRole('button', { name: 'Start Explain' })

describe('resolvePrimaryAction', () => {
  const base = { workflow: null, delivery: null, startFormVisible: false }

  it('picks one contextual action per state', () => {
    expect(resolvePrimaryAction({ ...base, column: 'backlog', substate: 'idle' })?.label).toBe('Start')
    expect(resolvePrimaryAction({ ...base, column: 'backlog', substate: 'idle', startFormVisible: true })).toBeNull()

    const awaiting = (actions: Workflow['allowedActions']) =>
      resolvePrimaryAction({ ...base, column: 'plan', substate: 'awaitingUser', workflow: workflow({ allowedActions: actions }) })?.label
    expect(awaiting(['confirmAc'])).toBe('Confirm AC')
    expect(awaiting(['approveImplementation', 'changeScope'])).toBe('Approve')
    expect(awaiting(['answer', 'runTests'])).toBe('Go to questions')
    expect(awaiting(['continue'])).toBe('Continue')
    expect(awaiting(['runTests', 'changeCode'])).toBe('Run tests')

    const blocked = workflow({ allowedActions: ['retry'] })
    expect(resolvePrimaryAction({ ...base, column: 'implement', substate: 'blocked', workflow: blocked })?.label).toBe('Retry')
    expect(resolvePrimaryAction({ ...base, column: 'testing', substate: 'idle', workflow: workflow({ allowedActions: ['runTests'] }) })?.label).toBe('Run tests')
    expect(resolvePrimaryAction({ ...base, column: 'implement', substate: 'running', workflow: workflow({ allowedActions: ['cancel'] }) })).toBeNull()
  })

  it('offers Commit only with files, Push only with commits ahead, and nothing when there is nothing to deliver', () => {
    const done = { ...base, column: 'done' as const, substate: 'idle' as const }
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [{ path: 'a.ts', kind: 'unstaged' }] }) })?.label).toBe('Commit')
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [], commitsToPush: 2 }) })?.label).toBe('Push')
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [], commitsToPush: 0 }) })).toBeNull()
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [], commitsToPush: 2, pushProblem: 'No remote.' }) })).toBeNull()
    expect(resolvePrimaryAction({ ...done, delivery: delivery({ files: [{ path: 'a.ts', kind: 'unstaged' }], stepRunning: true }) })).toBeNull()
  })

  it('does not offer to run the same tests again while failed or changed tests need a decision', () => {
    const awaiting = (reason: Workflow['reason']) =>
      resolvePrimaryAction({ ...base, column: 'testing', substate: 'awaitingUser', workflow: workflow({ column: 'testing', reason, allowedActions: ['runTests', 'fixTests'] }) })
    expect(awaiting('testProtection')).toBeNull()
    expect(awaiting('testOutdated')).toBeNull()
    expect(awaiting('testCauseUnknown')).toBeNull()
    expect(awaiting('manualChanges')?.id).toBe('runTests')
  })
})

describe('StepProgressBar', () => {
  it('lists the six workflow steps and marks the current one', () => {
    render(<StepProgressBar column="implement" substate="running" />)
    const nav = screen.getByRole('navigation', { name: 'Workflow progress' })
    expect(within(nav).getAllByRole('listitem').map((li) => li.textContent)).toEqual([
      'Explain',
      'Plan',
      'Implement',
      'Testing',
      'Code Review',
      'Done',
    ])
    expect(nav.querySelector('[aria-current="step"]')).toHaveTextContent('Implement')
  })
})

describe('Board', () => {
  it('places cards in their workflow column and maps legacy planReview to Plan', () => {
    render(
      <Board
        tickets={[
          {
            id: 't1',
            issueKey: 'PROJ-1',
            title: 'Sign in',
            type: null,
            priority: null,
            labels: [],
            jiraStatus: null,
            column: 'planReview',
            substate: 'blocked',
            version: 1,
            acCount: 2,
            acFound: true,
            lastActivityAt: 1,
          },
        ]}
      />,
    )
    const column = screen.getByRole('region', { name: 'Plan' })
    expect(column).toHaveTextContent('PROJ-1')
    expect(column).toHaveTextContent('Blocked')
  })

  it('includes ACP-enabled Gemini CLI as a selectable Code and Review agent in StartTicketForm', async () => {
    const bodies: Record<string, unknown> = {}
    const current = workflow()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(String(init.body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(
            json([
              {
                kind: 'geminiCli',
                name: 'Gemini CLI',
                version: '0.74.0',
                verifiedVersion: '0.74.0',
                versionVerified: true,
                installed: true,
                jsonEvents: true,
                planMode: true,
                readyForAsk: true,
                allowedModes: ['ask', 'write'],
                blockedReason: null,
                writeBlockedReason: null,
                capabilities: {
                  streaming: true,
                  resume: true,
                  liveSteering: 'none',
                  interrupt: true,
                  readOnly: true,
                  approvalRequests: true,
                  strictMcp: true,
                  nativeStructuredOutput: false,
                },
                supportedApprovalModes: ['ask', 'autoEdits', 'fullAccess'],
                models: [
                  {
                    id: 'gemini-2.5-pro',
                    displayName: 'Gemini 2.5 Pro',
                    description: 'Best for complex tasks',
                    isDefault: true,
                    efforts: [],
                  },
                ],
              },
            ]),
          )
        }

        if (url.endsWith('/start/preview')) {
          return Promise.resolve(json(startPreview()))
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ local: [{ name: 'main' }], remote: [] }))
        }

        return Promise.resolve(json(current))
      }),
    )

    render(
      <StartTicketForm
        projectId="p1"
        ticketId="t1"
        busy={false}
        onStart={async (body) => {
          bodies['/api/tickets/t1/workflow/start'] = body
          return true
        }}
      />,
    )

    const form = await screen.findByRole('form', { name: 'Start ticket' })
    fireEvent.click(within(form).getByRole('button', { name: /Agent & options/ }))
    const codeSelect = within(form).getByLabelText('Code agent provider')
    const reviewSelect = within(form).getByLabelText('Reviewer provider')
    await waitFor(() => expect(within(codeSelect).getByRole('option', { name: 'Gemini CLI' })).toBeInTheDocument())
    expect(within(reviewSelect).getByRole('option', { name: 'Gemini CLI' })).toBeInTheDocument()

    fireEvent.change(codeSelect, { target: { value: 'geminiCli' } })
    fireEvent.change(reviewSelect, { target: { value: 'geminiCli' } })
    const codeReasoning = within(form).getByRole('radiogroup', { name: 'Code agent reasoning' })
    expect(within(codeReasoning).getByRole('radio', { name: 'Default' })).toBeChecked()
    await waitFor(() => expect(startButton()).not.toBeDisabled())
    fireEvent.click(startButton())

    await waitFor(() => expect(bodies['/api/tickets/t1/workflow/start']).toMatchObject({ codeProvider: 'geminiCli', reviewProvider: 'geminiCli' }))
  })

  it('supports independent Review model/effort, Medium preselection, Full access default in Advanced options, and sends team', async () => {
    const bodies: Record<string, unknown> = {}
    const current = workflow()
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string, init?: RequestInit) => {
        if (init?.body) {
          bodies[url] = JSON.parse(String(init.body))
        }

        if (url === '/api/providers') {
          return Promise.resolve(json([claude, codex]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(json([]))
        }

        if (url.endsWith('/workflow-team')) {
          return Promise.resolve(
            json({
              implementation: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
              codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
            }),
          )
        }

        if (url.endsWith('/start/preview')) {
          return Promise.resolve(json(startPreview()))
        }

        if (url.endsWith('/approval-modes')) {
          const supportedModes = ['ask', 'autoEdits', 'fullAccess']
          return Promise.resolve(
            json({
              projectId: 'p1',
              fullAccessConfirmed: true,
              fullAccessConfirmedAt: 1,
              providers: [
                { provider: 'claudeCode', approvalMode: 'ask', supportedModes, updatedAt: null },
                { provider: 'codex', approvalMode: 'ask', supportedModes, updatedAt: 1 },
              ],
            }),
          )
        }

        if (url.includes('/git/branches')) {
          return Promise.resolve(json({ local: [{ name: 'main', isCurrent: true }], remote: [], defaultBase: 'main' }))
        }

        return Promise.resolve(json(current))
      }),
    )

    render(
      <StartTicketForm
        projectId="p1"
        ticketId="t1"
        busy={false}
        onStart={async (body) => {
          bodies['/api/tickets/t1/workflow/start'] = body
          return true
        }}
      />,
    )

    const form = await screen.findByRole('form', { name: 'Start ticket' })
    fireEvent.click(within(form).getByRole('button', { name: /Agent & options/ }))
    const codeSelect = within(form).getByLabelText('Code agent provider') as HTMLSelectElement
    const reviewSelect = within(form).getByLabelText('Reviewer provider') as HTMLSelectElement
    await waitFor(() => expect(codeSelect.value).toBe('claudeCode'))
    expect(reviewSelect.value).toBe('claudeCode')

    // Collapsed Advanced options holds the permissions of Implementation: Full access, or what the project saved for the provider.
    expect(within(form).queryByLabelText('Implementation permissions')).not.toBeInTheDocument()
    fireEvent.click(within(form).getByRole('button', { name: 'Advanced options' }))
    const permissionSelect = within(form).getByLabelText('Implementation permissions') as HTMLSelectElement
    expect(permissionSelect.value).toBe('fullAccess')

    fireEvent.change(codeSelect, { target: { value: 'codex' } })
    expect(permissionSelect.value).toBe('ask')

    fireEvent.change(codeSelect, { target: { value: 'claudeCode' } })
    expect(permissionSelect.value).toBe('fullAccess')

    const codeModelSelect = within(form).getByLabelText('Code agent model') as HTMLSelectElement
    const reviewModelSelect = within(form).getByLabelText('Reviewer model') as HTMLSelectElement
    const codeReasoning = within(form).getByRole('radiogroup', { name: 'Code agent reasoning' })
    expect(within(codeReasoning).getByRole('radio', { name: 'Medium' })).toBeChecked()
    expect(within(codeReasoning).queryByRole('radio', { name: 'Default' })).not.toBeInTheDocument()

    fireEvent.change(codeModelSelect, { target: { value: 'sonnet' } })
    fireEvent.click(within(codeReasoning).getByRole('radio', { name: 'Low' }))

    fireEvent.change(reviewModelSelect, { target: { value: 'opus' } })
    const reviewReasoning = within(form).getByRole('radiogroup', { name: 'Reviewer reasoning' })
    fireEvent.click(within(reviewReasoning).getByRole('radio', { name: 'Max' }))

    await waitFor(() => expect(startButton()).toBeEnabled())
    fireEvent.click(startButton())

    await waitFor(() =>
      expect(bodies['/api/tickets/t1/workflow/start']).toMatchObject({
        codeProvider: 'claudeCode',
        codeModel: 'sonnet',
        codeEffort: 'low',
        reviewModel: 'opus',
        reviewEffort: 'max',
        permissionMode: 'bypassPermissions',
        approvalMode: 'fullAccess',
        team: {
          implementation: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
          codeReview: { mode: 'single', selection: 'auto', maxWorkers: 2, workers: [] },
        },
      }),
    )
    expect((bodies['/api/tickets/t1/workflow/start'] as Record<string, unknown>).reviewProvider).toBeUndefined()
  })
})
