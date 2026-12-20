import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { BuiltInPermissionRule } from '../../workflow/permissionsApi'
import { ToolsPermissionsTab } from './ToolsPermissionsTab'

function makeBuiltInRules(overrides: Record<string, boolean> = {}): BuiltInPermissionRule[] {
  const rules: BuiltInPermissionRule[] = [
    {
      id: 'deny.git_history_mutations',
      tier: 'deny',
      title: 'Block Git commit, push, merge, rebase, and reset',
      description: 'git push, git commit, git merge, git rebase, git cherry-pick, git reset --hard, git clean, git update-ref, git filter-branch',
      riskWarning: 'Structured agents could commit, rewrite history, or push unreviewed changes directly to your repository or remote.',
      enabled: true,
    },
    {
      id: 'deny.credentials',
      tier: 'deny',
      title: 'Block credential folders and token stores',
      description: '~/.ssh, ~/.aws, ~/.azure, ~/.kube, ~/.gnupg, .git-credentials, cmdkey, vaultcmd',
      riskWarning: 'Structured agents could read private keys, cloud credentials, or Windows credential stores.',
      enabled: true,
    },
    {
      id: 'allow.default_build_test',
      tier: 'allow',
      title: 'Allow standard build, test, and lint commands',
      description: 'dotnet build/test, npm test/run build/lint, pytest, cargo test, go test, gradle, maven',
      riskWarning: null,
      enabled: true,
    },
  ]

  return rules.map((r) => (r.id in overrides ? { ...r, enabled: overrides[r.id]! } : r))
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('Phase 5 Tools & permissions: switchable built-in D15 rules & MCP tools catalog', () => {
  it('toggles built-in rules per project and requires a risk confirmation dialog before disabling any denial rule', async () => {
    const enabledState: Record<string, boolean> = {
      'deny.git_history_mutations': true,
      'deny.credentials': true,
      'allow.default_build_test': true,
    }
    const builtInPuts: Array<{ id: string; body: unknown }> = []

    const permissionsPayload = () => {
      const rules = makeBuiltInRules(enabledState)
      return {
        builtIn: {
          alwaysDenied: rules.filter((r) => r.tier === 'deny' && r.enabled).map((r) => r.description),
          alwaysAllowed: rules.filter((r) => r.tier === 'allow' && r.enabled).map((r) => r.description),
          rules,
        },
        rules: [],
      }
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (url === '/api/projects/p1/permission-rules' && method === 'GET') {
          return Promise.resolve(Response.json(permissionsPayload()))
        }

        const match = url.match(/^\/api\/projects\/p1\/permission-rules\/built-in\/(.+)$/)
        if (match && method === 'PUT') {
          const ruleId = decodeURIComponent(match[1]!)
          builtInPuts.push({ id: ruleId, body })
          enabledState[ruleId] = Boolean(body.enabled)
          return Promise.resolve(Response.json(permissionsPayload()))
        }

        if (url === '/api/projects/p1/automation') {
          return Promise.resolve(Response.json({ events: [], suggestions: [], rules: [], runs: [] }))
        }

        if (url === '/api/projects/p1/approval-modes') {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, fullAccessConfirmedAt: null, providers: [] }))
        }

        if (url === '/api/projects/p1/mcp-tools') {
          return Promise.resolve(Response.json({ jiraConnected: false, kanbanshift: [], jira: [], project: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ToolsPermissionsTab projectId="p1" projectName="shop-api" />)

    // All built-in rules start ON by default.
    const gitSwitch = await screen.findByRole('switch', { name: 'Block Git commit, push, merge, rebase, and reset' })
    const buildSwitch = screen.getByRole('switch', { name: 'Allow standard build, test, and lint commands' })
    expect(gitSwitch).toHaveAttribute('aria-checked', 'true')
    expect(buildSwitch).toHaveAttribute('aria-checked', 'true')

    // Turning OFF an auto-allow rule takes effect immediately with no confirmation dialog.
    fireEvent.click(buildSwitch)
    await waitFor(() =>
      expect(builtInPuts).toContainEqual({
        id: 'allow.default_build_test',
        body: { enabled: false, confirmDisableDenial: false },
      }),
    )
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    await waitFor(() => expect(buildSwitch).toHaveAttribute('aria-checked', 'false'))

    // Turning OFF a built-in denial rule MUST open the risk confirmation dialog first.
    fireEvent.click(gitSwitch)
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Disable built-in denial rule?')
    expect(dialog).toHaveTextContent('Block Git commit, push, merge, rebase, and reset')
    expect(dialog).toHaveTextContent('Structured agents could commit, rewrite history, or push unreviewed changes directly to your repository or remote.')

    // Canceling leaves the rule ON and makes no PUT call for it.
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    expect(builtInPuts).toHaveLength(1)
    expect(gitSwitch).toHaveAttribute('aria-checked', 'true')

    // Confirming sends confirmDisableDenial: true and flips the switch OFF.
    fireEvent.click(gitSwitch)
    const confirmDialog = await screen.findByRole('alertdialog')
    fireEvent.click(within(confirmDialog).getByRole('button', { name: 'Disable rule' }))
    await waitFor(() =>
      expect(builtInPuts).toContainEqual({
        id: 'deny.git_history_mutations',
        body: { enabled: false, confirmDisableDenial: true },
      }),
    )
    await waitFor(() => expect(gitSwitch).toHaveAttribute('aria-checked', 'false'))

    // Turning the denial rule back ON needs no confirmation dialog.
    fireEvent.click(gitSwitch)
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    await waitFor(() =>
      expect(builtInPuts).toContainEqual({
        id: 'deny.git_history_mutations',
        body: { enabled: true, confirmDisableDenial: false },
      }),
    )
    await waitFor(() => expect(gitSwitch).toHaveAttribute('aria-checked', 'true'))
  })

  it('lists all MCP tools with availability status and reveals a plain-English explanation when a tool is clicked', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url === '/api/projects/p1/mcp-tools') {
          return Promise.resolve(
            Response.json({
              jiraConnected: false,
              kanbanshift: [
                {
                  name: 'kanbanshift_get_ticket_context',
                  description: 'Read the imported Jira ticket description and numbered acceptance criteria.',
                  readsData: 'Ticket key, title, description, numbered acceptance criteria (AC-1, AC-2, ...), and comments.',
                  scope: 'Bound strictly to the current ticket and project.',
                  whenUsed: 'Agents call this in Explain, Plan, Implement, and Review to verify requirements.',
                  parameters: [],
                  source: 'kanbanshift',
                  available: true,
                  availabilityNote: null,
                },
                {
                  name: 'kanbanshift_get_skill',
                  description: 'Read the full body of one trusted project or global skill by name.',
                  readsData: 'The full markdown instructions of one enabled, trusted skill.',
                  scope: 'Only skills that are trusted, enabled, and match the current project.',
                  whenUsed: 'Agents call this when a skill in the catalog summary applies to the current task.',
                  parameters: [{ name: 'name', type: 'string', required: true, description: 'Exact skill name from the catalog.' }],
                  source: 'kanbanshift',
                  available: true,
                  availabilityNote: null,
                },
              ],
              jira: [
                {
                  name: 'getJiraIssue',
                  description: 'Read one Jira issue by key.',
                  readsData: 'Issue summary, description, status, comments, and linked items from Jira.',
                  scope: 'Read-only on your connected Atlassian site; responses are redacted.',
                  whenUsed: 'Agents call this to inspect a referenced parent or linked Jira issue.',
                  parameters: [{ name: 'issueIdOrKey', type: 'string', required: true, description: 'Jira issue key such as PROJ-123.' }],
                  source: 'jira',
                  available: false,
                  availabilityNote: 'Jira is not connected yet. Connect Atlassian in Settings to enable this tool.',
                },
              ],
              project: [
                {
                  name: 'project_getOrders',
                  description: 'Read order summaries for shop-api.',
                  readsData: 'Read-only response from trusted project MCP tool getOrders.',
                  scope: 'Project-scoped read-only tool trusted in Settings.',
                  whenUsed: 'Agents call this when they need project-specific read data.',
                  parameters: [{ name: 'inputs', type: 'object', required: false, description: 'JSON object forwarded to the tool.' }],
                  source: 'project',
                  available: true,
                  availabilityNote: null,
                },
              ],
            }),
          )
        }

        if (url === '/api/projects/p1/permission-rules') {
          return Promise.resolve(Response.json({ builtIn: { alwaysDenied: [], alwaysAllowed: [], rules: [] }, rules: [] }))
        }

        if (url === '/api/projects/p1/automation') {
          return Promise.resolve(Response.json({ events: [], suggestions: [], rules: [], runs: [] }))
        }

        if (url === '/api/projects/p1/approval-modes') {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, fullAccessConfirmedAt: null, providers: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ToolsPermissionsTab projectId="p1" projectName="shop-api" />)

    const catalog = await screen.findByRole('region', { name: 'Available MCP tools catalog' })
    expect(within(catalog).getByText('kanbanshift_get_ticket_context')).toBeInTheDocument()
    expect(within(catalog).getByText('getJiraIssue')).toBeInTheDocument()
    expect(within(catalog).getByText('project_getOrders')).toBeInTheDocument()

    // Jira group clearly shows Unavailable status when disconnected.
    const jiraGroup = within(catalog).getByRole('region', { name: 'Jira tools' })
    expect(within(jiraGroup).getByText('Unavailable')).toBeInTheDocument()

    // Clicking a tool expands its plain-English explanation (What it reads, Parameters, Scope, When agents use it).
    const skillBtn = within(catalog).getByRole('button', { name: /kanbanshift_get_skill/ })
    expect(skillBtn).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(skillBtn)
    expect(skillBtn).toHaveAttribute('aria-expanded', 'true')

    const skillDetail = within(catalog).getByRole('region', { name: 'Explanation for kanbanshift_get_skill' })
    expect(within(skillDetail).getByText('The full markdown instructions of one enabled, trusted skill.')).toBeInTheDocument()
    expect(within(skillDetail).getByText(/Exact skill name from the catalog\./)).toBeInTheDocument()
    expect(within(skillDetail).getByText('Only skills that are trusted, enabled, and match the current project.')).toBeInTheDocument()
    expect(within(skillDetail).getByText('Agents call this when a skill in the catalog summary applies to the current task.')).toBeInTheDocument()

    // Clicking a Jira tool switches focus to its explanation and shows the availability note.
    fireEvent.click(within(jiraGroup).getByRole('button', { name: /getJiraIssue/ }))
    expect(screen.queryByRole('region', { name: 'Explanation for kanbanshift_get_skill' })).not.toBeInTheDocument()
    const jiraDetail = within(jiraGroup).getByRole('region', { name: 'Explanation for getJiraIssue' })
    expect(within(jiraDetail).getByText('Issue summary, description, status, comments, and linked items from Jira.')).toBeInTheDocument()
    expect(within(jiraDetail).getByText('Jira is not connected yet. Connect Atlassian in Settings to enable this tool.')).toBeInTheDocument()

    // Clicking again collapses it.
    fireEvent.click(within(jiraGroup).getByRole('button', { name: /getJiraIssue/ }))
    expect(within(jiraGroup).queryByRole('region', { name: 'Explanation for getJiraIssue' })).not.toBeInTheDocument()
  })
})
