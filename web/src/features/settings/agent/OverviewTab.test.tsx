import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { AgentConfigPreview } from './OverviewPreviewApi'
import { OverviewTab } from './OverviewTab'

function makePreview(overrides: Partial<AgentConfigPreview> = {}): AgentConfigPreview {
  return {
    projectId: 'p1',
    step: 'plan',
    provider: 'codex',
    skills: {
      entries: [
        {
          id: 'sk-global',
          name: 'api-style',
          version: 1,
          scope: 'global',
          description: 'Follow REST pagination and error envelope rules.',
          line: '- api-style (v1): Follow REST pagination and error envelope rules.',
          overridesGlobal: false,
        },
        {
          id: 'sk-project',
          name: 'my-skill',
          version: 3,
          scope: 'project',
          description: 'Use project-specific SQLite migrations for ABC.',
          line: '- my-skill (v3): Use project-specific SQLite migrations for ABC.',
          overridesGlobal: true,
        },
      ],
      usedChars: 420,
      budgetChars: 1500,
      omittedCount: 0,
      totalMatchingCount: 2,
    },
    hooks: [
      {
        id: 'hk-1',
        name: 'guard-branch',
        event: 'BeforeStepStart',
        step: 'plan',
        blocking: true,
        scope: 'project',
        trusted: true,
        enabled: true,
        active: true,
        overridesGlobal: true,
      },
      {
        id: 'hk-2',
        name: 'global-audit',
        event: 'AfterStepComplete',
        step: '*',
        blocking: false,
        scope: 'global',
        trusted: true,
        enabled: false,
        active: false,
        overridesGlobal: false,
      },
      {
        id: 'hk-3',
        name: 'pending-check',
        event: 'BeforeAgentStart',
        step: 'plan',
        blocking: false,
        scope: 'project',
        trusted: false,
        enabled: false,
        active: false,
        overridesGlobal: false,
      },
    ],
    permissions: {
      projectDefaultApprovalMode: 'fullAccess',
      effectiveApprovalMode: 'readOnly',
      readOnlyStep: true,
      builtIn: {
        alwaysDenied: ['git push, git commit', 'credential folders'],
        alwaysAllowed: ['reading files inside the ticket workspace', 'read-only commands'],
      },
      projectRules: [
        {
          id: 'pr-1',
          projectId: 'p1',
          ticketId: null,
          kind: 'command',
          pattern: 'npm run lint',
          decision: 'allow',
          source: 'settings',
          createdAt: 100,
        },
        {
          id: 'pr-2',
          projectId: 'p1',
          ticketId: null,
          kind: 'tool',
          pattern: 'WebFetch',
          decision: 'deny',
          source: 'settings',
          createdAt: 200,
        },
      ],
    },
    mcpTools: {
      jiraConnected: true,
      kanbanshift: [
        { name: 'kanbanshift_get_ticket_context', description: 'Read the imported Jira ticket and acceptance criteria.' },
        { name: 'kanbanshift_get_skill', description: 'Read the full body of a trusted skill by name.' },
      ],
      jira: [{ name: 'getJiraIssue', description: 'Read issue fields from Atlassian.' }],
      project: [{ name: 'project_getBuildStatus', description: 'Check latest build status.' }],
    },
    memory: {
      verifiedCount: 4,
      wouldInject: true,
    },
    ...overrides,
  }
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('OverviewTab', () => {
  it('fetches preview for Plan + Codex by default and re-fetches with exact query params on step, provider, and refresh changes', async () => {
    const requestedUrls: string[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        requestedUrls.push(url)

        const parsed = new URL(url, 'http://127.0.0.1')
        const step = parsed.searchParams.get('step') as AgentConfigPreview['step']
        const provider = parsed.searchParams.get('provider') as AgentConfigPreview['provider']

        if (step === 'implement') {
          return Promise.resolve(
            Response.json(
              makePreview({
                step,
                provider,
                permissions: {
                  projectDefaultApprovalMode: 'autoEdits',
                  effectiveApprovalMode: 'autoEdits',
                  readOnlyStep: false,
                  builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only commands'] },
                  projectRules: [],
                },
              }),
            ),
          )
        }

        return Promise.resolve(Response.json(makePreview({ step, provider })))
      }),
    )

    render(<OverviewTab projectId="p1" projectName="shop-api" onSelectTab={vi.fn()} />)

    const stepSelect = screen.getByLabelText('Workflow step') as HTMLSelectElement
    const providerSelect = screen.getByLabelText('Provider') as HTMLSelectElement

    expect(stepSelect.value).toBe('plan')
    expect(providerSelect.value).toBe('codex')
    expect(within(stepSelect).getAllByRole('option').map((o) => (o as HTMLOptionElement).value)).toEqual([
      'explain',
      'plan',
      'planReview',
      'implement',
      'testing',
      'codeReview',
      'backlog',
      'done',
    ])
    expect(within(providerSelect).getAllByRole('option').map((o) => (o as HTMLOptionElement).value)).toEqual([
      'claudeCode',
      'codex',
      'geminiCli',
    ])

    expect(await screen.findByText('my-skill')).toBeInTheDocument()
    expect(requestedUrls).toEqual(['/api/projects/p1/agent-config/preview?step=plan&provider=codex'])

    fireEvent.change(stepSelect, { target: { value: 'implement' } })
    await waitFor(() =>
      expect(requestedUrls).toContain('/api/projects/p1/agent-config/preview?step=implement&provider=codex'),
    )
    const permissionsSection = screen.getByRole('region', { name: 'Permissions & approval' })
    expect(await within(permissionsSection).findAllByText('Auto-approve edits')).toHaveLength(2)
    expect(within(permissionsSection).queryByText('Read-only step')).not.toBeInTheDocument()

    fireEvent.change(providerSelect, { target: { value: 'claudeCode' } })
    await waitFor(() =>
      expect(requestedUrls).toContain('/api/projects/p1/agent-config/preview?step=implement&provider=claudeCode'),
    )

    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }))
    await waitFor(() => expect(requestedUrls).toHaveLength(4))
    expect(requestedUrls[3]).toBe('/api/projects/p1/agent-config/preview?step=implement&provider=claudeCode')
  })

  it('renders skill catalog entries, budget meter, near-limit warning, and omitted warning when over budget', async () => {
    let payload = makePreview({
      skills: {
        entries: [
          {
            id: 'sk-1',
            name: 'my-skill',
            version: 2,
            scope: 'project',
            description: 'Keep service handlers deterministic.',
            line: '- my-skill (v2): Keep service handlers deterministic.',
            overridesGlobal: true,
          },
        ],
        usedChars: 1460,
        budgetChars: 1500,
        omittedCount: 2,
        totalMatchingCount: 3,
      },
    })

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(Response.json(payload))),
    )

    render(<OverviewTab projectId="p1" projectName="shop-api" onSelectTab={vi.fn()} />)

    const skillSection = await screen.findByRole('region', { name: 'Skill catalog' })
    const meter = within(skillSection).getByRole('progressbar', { name: 'Skill catalog budget' })
    expect(meter).toHaveAttribute('aria-valuenow', '1460')
    expect(meter).toHaveAttribute('aria-valuemax', '1500')
    expect(within(skillSection).getByText('1460 / 1500 chars')).toBeInTheDocument()
    expect(within(skillSection).getByText('Over budget')).toBeInTheDocument()
    expect(within(skillSection).getByText('2 omitted')).toBeInTheDocument()
    expect(within(skillSection).getByText('my-skill')).toBeInTheDocument()
    expect(within(skillSection).getByText('v2')).toBeInTheDocument()
    expect(within(skillSection).getByText('Project')).toBeInTheDocument()
    expect(within(skillSection).getByText('overrides Global')).toBeInTheDocument()
    expect(within(skillSection).getByText('Keep service handlers deterministic.')).toBeInTheDocument()

    // Over 85% full without omitted skills shows "Near limit".
    payload = makePreview({
      skills: {
        entries: [],
        usedChars: 1350,
        budgetChars: 1500,
        omittedCount: 0,
        totalMatchingCount: 0,
      },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Refresh' }))
    expect(await within(skillSection).findByText('Near limit')).toBeInTheDocument()
    expect(within(skillSection).getByText('1350 / 1500 chars')).toBeInTheDocument()
    expect(within(skillSection).getByText('No active skills match this step and provider.')).toBeInTheDocument()
  })

  it('renders hooks, permissions with read-only step note, MCP tool groups, and memory count without rendering memory content', async () => {
    const leakedSecret = 'SHOULD_NEVER_RENDER_MEMORY_BODY'
    const previewWithUnexpectedMemoryBody = {
      ...makePreview({
        mcpTools: {
          jiraConnected: false,
          kanbanshift: [{ name: 'kanbanshift_get_ticket_context', description: 'Read ticket context.' }],
          jira: [],
          project: [{ name: 'project_getOrders', description: 'Read orders.' }],
        },
      }),
      memory: {
        verifiedCount: 3,
        wouldInject: true,
        body: leakedSecret,
        entries: [{ body: leakedSecret }],
      },
    }

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(Response.json(previewWithUnexpectedMemoryBody))),
    )

    render(<OverviewTab projectId="p1" projectName="shop-api" onSelectTab={vi.fn()} />)

    // Hooks section
    const hooksSection = await screen.findByRole('region', { name: 'Hooks' })
    expect(within(hooksSection).getByText('guard-branch')).toBeInTheDocument()
    expect(within(hooksSection).getByText('BeforeStepStart')).toBeInTheDocument()
    expect(within(hooksSection).getByText('Blocking')).toBeInTheDocument()
    expect(within(hooksSection).getByText('Active')).toBeInTheDocument()
    expect(within(hooksSection).getByText('overrides Global')).toBeInTheDocument()
    expect(within(hooksSection).getByText('global-audit')).toBeInTheDocument()
    expect(within(hooksSection).getByText('Disabled')).toBeInTheDocument()
    expect(within(hooksSection).getByText('Global')).toBeInTheDocument()
    expect(within(hooksSection).getByText('pending-check')).toBeInTheDocument()
    expect(within(hooksSection).getByText('Needs review')).toBeInTheDocument()

    // Permissions section
    const permissionsSection = screen.getByRole('region', { name: 'Permissions & approval' })
    expect(within(permissionsSection).getByText('Read only')).toBeInTheDocument()
    expect(within(permissionsSection).getByText('Read-only step')).toBeInTheDocument()
    expect(within(permissionsSection).getByText(/Project default for Codex:/)).toBeInTheDocument()
    expect(within(permissionsSection).getByText('Full access')).toBeInTheDocument()
    expect(within(permissionsSection).getByText('git push, git commit')).toBeInTheDocument()
    expect(within(permissionsSection).getByText('read-only commands')).toBeInTheDocument()
    expect(within(permissionsSection).getByText('npm run lint')).toBeInTheDocument()
    expect(within(permissionsSection).getByText('WebFetch')).toBeInTheDocument()
    expect(within(permissionsSection).getByText(/Ticket-only rules are excluded/i)).toBeInTheDocument()

    // MCP tools section
    const mcpSection = screen.getByRole('region', { name: 'MCP tools' })
    expect(within(mcpSection).getByRole('region', { name: 'KanbanShift tools' })).toHaveTextContent('kanbanshift_get_ticket_context')
    const jiraGroup = within(mcpSection).getByRole('region', { name: 'Jira tools' })
    expect(within(jiraGroup).getByText('Not connected')).toBeInTheDocument()
    expect(within(mcpSection).getByRole('region', { name: 'Project read tools' })).toHaveTextContent('project_getOrders')

    // Memory section — count and injection state only, never body text
    const memorySection = screen.getByRole('region', { name: 'Memory' })
    expect(within(memorySection).getByText('3 verified notes')).toBeInTheDocument()
    expect(within(memorySection).getByText('Injected in this step')).toBeInTheDocument()
    expect(screen.queryByText(leakedSecret)).not.toBeInTheDocument()
  })

  it('shows Connected Jira status and Not injected / No verified notes memory states', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const step = new URL(url, 'http://127.0.0.1').searchParams.get('step')

        if (step === 'testing') {
          return Promise.resolve(
            Response.json(
              makePreview({
                step: 'testing',
                memory: { verifiedCount: 2, wouldInject: false },
              }),
            ),
          )
        }

        return Promise.resolve(
          Response.json(
            makePreview({
              step: 'plan',
              memory: { verifiedCount: 0, wouldInject: false },
            }),
          ),
        )
      }),
    )

    render(<OverviewTab projectId="p1" projectName="shop-api" onSelectTab={vi.fn()} />)

    const mcpSection = await screen.findByRole('region', { name: 'MCP tools' })
    expect(within(mcpSection).getByText('Connected')).toBeInTheDocument()
    expect(within(mcpSection).getByText('getJiraIssue')).toBeInTheDocument()

    const memorySection = screen.getByRole('region', { name: 'Memory' })
    expect(within(memorySection).getByText('0 verified notes')).toBeInTheDocument()
    expect(within(memorySection).getByText('No verified notes')).toBeInTheDocument()

    fireEvent.change(screen.getByLabelText('Workflow step'), { target: { value: 'testing' } })
    expect(await within(memorySection).findByText('2 verified notes')).toBeInTheDocument()
    expect(within(memorySection).getByText('Not injected')).toBeInTheDocument()
    expect(screen.getByText('Runs in Testing')).toBeInTheDocument()
  })

  it('calls onSelectTab with the exact target tab id from every section link', async () => {
    const onSelectTab = vi.fn()

    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(Response.json(makePreview()))),
    )

    render(<OverviewTab projectId="p1" projectName="shop-api" onSelectTab={onSelectTab} />)

    fireEvent.click(await screen.findByRole('button', { name: 'Manage skills' }))
    fireEvent.click(screen.getByRole('button', { name: 'Manage hooks' }))
    fireEvent.click(screen.getByRole('button', { name: 'Manage tools & permissions' }))
    fireEvent.click(screen.getByRole('button', { name: 'Manage MCP tools' }))
    fireEvent.click(screen.getByRole('button', { name: 'Manage memory' }))
    fireEvent.click(screen.getByRole('button', { name: 'Manage verification' }))

    expect(onSelectTab.mock.calls.map((args) => args[0])).toEqual(['skills', 'hooks', 'tools', 'tools', 'memory', 'verification'])
  })

  it('renders error alert with Retry button and aborts/ignores stale responses when switching quickly', async () => {
    let attempt = 0
    const resolvers: Array<{ resolve: (res: Response) => void; signal?: AbortSignal | null }> = []

    vi.stubGlobal(
      'fetch',
      vi.fn((_input: string | URL | Request, init?: RequestInit) => {
        attempt += 1

        if (attempt === 1) {
          return Promise.resolve(new Response(JSON.stringify({ error: 'Preview temporarily unavailable.' }), { status: 500 }))
        }

        return new Promise<Response>((resolve) => {
          resolvers.push({ resolve, signal: init?.signal })
        })
      }),
    )

    render(<OverviewTab projectId="p1" projectName="shop-api" onSelectTab={vi.fn()} />)

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Preview temporarily unavailable.')

    // Retry starts request #2 (plan + codex), then switching immediately starts request #3 (implement + codex).
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(resolvers).toHaveLength(1))

    fireEvent.change(screen.getByLabelText('Workflow step'), { target: { value: 'implement' } })
    await waitFor(() => expect(resolvers).toHaveLength(2))

    // Previous request was aborted.
    expect(resolvers[0]!.signal?.aborted).toBe(true)
    expect(resolvers[1]!.signal?.aborted).toBe(false)

    // Newer request (#3) resolves first with implement skill.
    resolvers[1]!.resolve(
      Response.json(
        makePreview({
          step: 'implement',
          skills: {
            entries: [
              {
                id: 'sk-impl',
                name: 'implement-only-skill',
                version: 1,
                scope: 'project',
                description: 'Fresh implement preview.',
                line: '- implement-only-skill (v1): Fresh implement preview.',
                overridesGlobal: false,
              },
            ],
            usedChars: 64,
            budgetChars: 1500,
            omittedCount: 0,
            totalMatchingCount: 1,
          },
        }),
      ),
    )

    expect(await screen.findByText('implement-only-skill')).toBeInTheDocument()

    // Stale request (#2) resolves late with outdated skill — must be ignored.
    resolvers[0]!.resolve(
      Response.json(
        makePreview({
          step: 'plan',
          skills: {
            entries: [
              {
                id: 'sk-stale',
                name: 'stale-plan-skill',
                version: 1,
                scope: 'project',
                description: 'Stale response.',
                line: '- stale-plan-skill (v1): Stale response.',
                overridesGlobal: false,
              },
            ],
            usedChars: 40,
            budgetChars: 1500,
            omittedCount: 0,
            totalMatchingCount: 1,
          },
        }),
      ),
    )

    await waitFor(() => expect(screen.getByText('implement-only-skill')).toBeInTheDocument())
    expect(screen.queryByText('stale-plan-skill')).not.toBeInTheDocument()
  })
})
