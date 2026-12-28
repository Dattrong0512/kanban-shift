import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { AppShell } from '../../app/AppShell'
import { BoardScreen, DockScreen } from '../../app/ticketScreens'
import { Field } from '../../shared/ui'
import type { WorkingTreeStatus } from '../git/gitApi'
import type { JiraConnection } from '../jira/jiraApi'
import type { ProviderStatus } from '../providers/providerApi'
import type { OnboardingState, Project } from '../../lib/types'
import { CalmError } from '../../shared/ui/CalmError'
import { ChangesPanel } from '../git/ChangesPanel'
import type { GitStatusState } from '../git/useGitStatus'
import { Onboarding } from '../onboarding/Onboarding'
import { SetupNotice } from '../onboarding/SetupNotice'
import { ProvidersSettings } from '../providers/ProvidersSettings'
import { GlobalAgentSettings } from './GlobalAgentSettings'
import { ProjectSettings } from './ProjectSettings'
import { SettingsView } from './SettingsView'
import {
  mcpToolFromJson,
  sameAutomationRule,
  serializeMcpTool,
  validateHooksJson,
  validateMcpToolsList,
} from './agent/automationApi'

const sampleProject: Project = {
  id: 'p1',
  name: 'abc-service',
  repoPath: 'C:\\src\\abc-service',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

const sampleSystem = {
  version: '0.2.0',
  startedAt: 1_765_700_000_000,
  workingSetMb: 68.0,
  activeAgents: 0,
  queueLength: 0,
}

const uncheckedProvider: ProviderStatus = {
  kind: 'claudeCode',
  displayName: 'Claude Code',
  installed: false,
  executablePath: null,
  pathOverridden: false,
  version: null,
  verifiedVersion: '2.1.346',
  versionVerified: false,
  auth: { state: 'unknown', method: null, plan: null, account: null, detail: null, checkedAt: null },
  models: [],
  profiles: [
    {
      id: 'pr1',
      provider: 'claudeCode',
      name: 'Subscription',
      authMode: 'subscription',
      hasKey: false,
      defaultModel: null,
      isDefault: true,
    },
  ],
  loginCommand: 'claude auth login',
  installHint: 'npm install -g @anthropic-ai/claude-code',
  sandboxStatus: null,
  detectedAt: null,
}

const disconnectedJira: JiraConnection = {
  status: 'disconnected',
  authKind: null,
  accountEmail: null,
  cloudId: null,
  siteUrl: null,
  sites: [],
  authorizeUrl: null,
  error: null,
  lastTestedAt: null,
}

const connectedJira: JiraConnection = {
  status: 'connected',
  authKind: 'oauth',
  accountEmail: 'dev@example.com',
  cloudId: 'cloud-1',
  siteUrl: 'https://your-site.atlassian.net',
  sites: [{ cloudId: 'cloud-1', name: 'your-site', url: 'https://your-site.atlassian.net' }],
  authorizeUrl: null,
  error: null,
  lastTestedAt: 1,
}

describe('v0.2.0 Web UI review findings regressions (B1-B10)', () => {
  beforeAll(async () => {
    await Promise.all([
      BoardScreen.preload(),
      DockScreen.preload(),
      import('../../app/TicketWorkspaceOverlay'),
      import('../jira/JiraView'),
      import('../tickets/TicketPanel'),
    ])
  }, 15000)

  beforeEach(() => {
    localStorage.clear()
    sessionStorage.clear()
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.restoreAllMocks()
  })

  it('B1: renders Checking… (never Not detected / Install with / Not set up) across ProvidersSettings, Onboarding, and SetupNotice when detectedAt is null', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url === '/api/providers') {
          return Promise.resolve(Response.json([uncheckedProvider]))
        }

        if (url === '/api/providers/additional') {
          return Promise.resolve(Response.json([]))
        }

        if (url === '/api/projects') {
          return Promise.resolve(Response.json(sampleProject, { status: 201 }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    const { unmount: unmountProviders } = render(<ProvidersSettings />)
    const claudeCard = await screen.findByRole('region', { name: 'Claude Code' })
    expect(within(claudeCard).getByText('Checking…')).toBeInTheDocument()
    expect(within(claudeCard).queryByText(/Not detected/i)).not.toBeInTheDocument()
    expect(within(claudeCard).queryByText(/Install with/i)).not.toBeInTheDocument()
    unmountProviders()

    const onboardingState: OnboardingState = {
      healthy: true,
      projectCount: 0,
      checks: [{ id: 'git', label: 'Git', state: 'ok', summary: 'Detected', detail: '2.50.1' }],
      pendingProject: {
        path: 'C:\\src\\abc-service',
        repoRoot: 'C:\\src\\abc-service',
        branch: 'main',
        alreadyAdded: false,
        existingProjectId: null,
      },
    }

    const { unmount: unmountOnboarding } = render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(onboardingState)}
        loadProviders={() => Promise.resolve([uncheckedProvider])}
        loadAdditionalProviders={() => Promise.resolve([])}
        loadJira={() => Promise.resolve(connectedJira)}
        onProjectAdded={vi.fn()}
        onLaunch={vi.fn()}
      />,
    )
    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))
    await screen.findByRole('heading', { name: 'Connect your tools' })
    expect(screen.getByText('Checking…')).toBeInTheDocument()
    expect(screen.queryByText('Not set up')).not.toBeInTheDocument()
    unmountOnboarding()

    render(
      <SetupNotice
        onOpenProviders={vi.fn()}
        onOpenJira={vi.fn()}
        loadProviders={() => Promise.resolve([uncheckedProvider])}
        loadAdditionalProviders={() => Promise.resolve([])}
        jiraStatus={connectedJira.status}
      />,
    )
    await waitFor(() => expect(screen.queryByRole('region', { name: 'Setup notice' })).not.toBeInTheDocument())
  })

  it('B2: starts right panel collapsed on first launch, persists choice, previews a ticket on click and opens TicketWorkspaceOverlay on double-click with clean Board, and hides panel on Jira and Settings', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/jira/connection')) {
          return Promise.resolve(Response.json(connectedJira))
        }

        if (url.includes('/jira/board-source')) {
          return Promise.resolve(Response.json(null))
        }

        if (url.endsWith('/jira')) {
          return Promise.resolve(
            Response.json({
              jiraProjectKey: null,
              acSource: { kind: 'heading', headings: ['Acceptance Criteria'] },
              requirementAuthors: [],
            }),
          )
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            Response.json({
              branch: 'main',
              detached: false,
              headSha: 'abc1234',
              upstream: 'origin/main',
              ahead: 0,
              behind: 0,
              hasCommits: true,
              hasRemote: true,
              lastFetchedAt: null,
              hasTrackedChanges: false,
              isClean: true,
              files: [],
            }),
          )
        }

        if (url.includes('/tickets/t1') && !url.includes('/workflow')) {
          return Promise.resolve(
            Response.json({
              id: 't1',
              projectId: 'p1',
              issueKey: 'ABC-1',
              title: 'Validate input',
              description: 'Check fields',
              type: 'Task',
              priority: 'Medium',
              labels: [],
              jiraStatus: 'To Do',
              jiraUrl: 'https://your-site.atlassian.net/browse/ABC-1',
              column: 'backlog',
              substate: null,
              version: 1,
              versions: [],
              comments: [],
              linkedIssues: [],
              confluencePages: [],
              acceptanceCriteria: [],
              links: [],
              commentCount: 0,
            }),
          )
        }

        if (url.includes('/tickets') && !url.includes('/workflows')) {
          return Promise.resolve(
            Response.json([
              {
                id: 't1',
                issueKey: 'ABC-1',
                title: 'Validate input',
                type: 'Task',
                priority: 'Medium',
                labels: [],
                jiraStatus: 'To Do',
                column: 'backlog',
                substate: null,
                version: 1,
                acCount: 0,
                acFound: false,
                lastActivityAt: 0,
              },
            ]),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <AppShell
        connection="connected"
        system={sampleSystem}
        initialView="board"
        projects={[sampleProject]}
        currentProject={sampleProject}
      />,
    )

    // Collapsed on first launch on Board, while repository-level Changes remains reachable via top-bar toggle.
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    const openBtn = screen.getByRole('button', { name: 'Open right panel' })
    fireEvent.click(openBtn)
    expect(screen.getByRole('complementary', { name: 'Ticket panel' })).toBeInTheDocument()
    expect(localStorage.getItem('kanbanshift.rightPanelOpen')).toBe('1')

    // Preview temporarily without changing the saved panel preference, then open the full workspace.
    fireEvent.click(screen.getByRole('button', { name: 'Close right panel' }))
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(localStorage.getItem('kanbanshift.rightPanelOpen')).toBe('0')

    const cardBtn = await screen.findByRole('button', { name: /^ABC-1 Validate input/ })
    fireEvent.click(cardBtn)
    await waitFor(() => expect(screen.getByRole('complementary', { name: 'Ticket panel' })).toHaveTextContent('Validate input'))
    expect(screen.queryByRole('dialog', { name: 'Validate input' })).not.toBeInTheDocument()
    fireEvent.doubleClick(cardBtn)
    const workspace = await screen.findByRole('dialog', { name: 'Validate input' })
    expect(workspace).toBeInTheDocument()
    expect(screen.getAllByRole('complementary', { name: 'Ticket panel' })).toHaveLength(1)
    expect(within(workspace).getByRole('complementary', { name: 'Ticket panel' })).toBeInTheDocument()

    fireEvent.click(within(workspace).getByRole('button', { name: 'Back to board' }))
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Validate input' })).not.toBeInTheDocument())
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()

    // Switching to Jira or Settings hides both the right panel and its top-bar toggle.
    const mainNav = screen.getByRole('navigation', { name: 'Main' })
    fireEvent.click(within(mainNav).getByRole('button', { name: 'Settings' }))
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Close right panel|Open right panel/ })).not.toBeInTheDocument()

    fireEvent.click(within(mainNav).getByRole('button', { name: 'Jira' }))
    expect(await screen.findByRole('heading', { name: 'Board source' })).toBeInTheDocument()
    expect(screen.queryByRole('complementary', { name: 'Ticket panel' })).not.toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Close right panel|Open right panel/ })).not.toBeInTheDocument()
  })

  it('B3: scopes ProjectSettingsSplit to its own container so AI agent tabs stack below a wide threshold instead of squeezing forms at 1280px', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: [], runs: [] }))
        }

        if (url.includes('/verification')) {
          return Promise.resolve(Response.json({ commands: [] }))
        }

        if (url.includes('/permission-rules')) {
          return Promise.resolve(Response.json({ builtIn: { alwaysDenied: [], alwaysAllowed: [] }, rules: [] }))
        }

        if (url.includes('/embeddings')) {
          return Promise.resolve(Response.json({ provider: 'none', endpoint: '', model: '' }))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    const sections = ['skills', 'hooks', 'tools', 'verification'] as const

    for (const sec of sections) {
      const { container, unmount } = render(
        <SettingsView
          connection="connected"
          system={sampleSystem}
          theme="light"
          onThemeChange={vi.fn()}
          projects={[sampleProject]}
          currentProject={sampleProject}
          section={sec}
          onSectionChange={vi.fn()}
        />,
      )

      const splitWrapper = container.querySelector('[data-settings-split]')
      expect(splitWrapper).not.toBeNull()
      expect(splitWrapper?.className).toContain('@container')
      unmount()
    }
  })

  it('B4: refreshes Skills JSON editor immediately after trusting a repository skill even after prior JSON edits', async () => {
    let trusted = false
    let rules: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules, runs: [] }))
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/agent-config/suggestions')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              manifestRoot: '.kanbanshift',
              skills: [
                {
                  category: 'skills',
                  name: 'my-skill',
                  sourcePath: '.kanbanshift/skills/my-skill.md',
                  sourceHash: 'hash-repo-1',
                  content: {
                    name: 'my-skill',
                    description: 'Follow ABC error conventions.',
                    steps: ['implement'],
                    providers: ['*'],
                    body: 'Return structured errors.',
                    rawMarkdown: '---\ndescription: Follow ABC error conventions.\n---\nReturn structured errors.\n',
                  },
                  currentContent: null,
                  status: trusted ? 'matching' : 'new',
                  validationError: null,
                },
              ],
              hooks: [
                {
                  id: 'hk-ui',
                  name: 'ui-root-hook',
                  version: 1,
                  scope: 'project',
                  event: 'BeforeStepStart',
                  step: 'plan',
                  order: 10,
                  timeout: 60,
                  blocking: false,
                  repoRoot: true,
                  enabled: true,
                  trusted: true,
                  active: true,
                  overridesGlobal: false,
                },
                {
                  id: 'hk-repo',
                  name: 'repo-manifest-hook',
                  version: 1,
                  scope: 'project',
                  event: 'BeforeStepStart',
                  step: 'plan',
                  order: 20,
                  timeout: 60,
                  blocking: false,
                  repoRoot: false,
                  enabled: true,
                  trusted: true,
                  active: true,
                  overridesGlobal: false,
                },
              ],
              mcp: [],
              verification: [],
              permissions: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/suggestions/trust')) {
          trusted = true
          rules = [
            {
              id: 's-repo',
              version: 1,
              hash: 'h-repo',
              enabled: true,
              trusted: true,
              rule: {
                sourceHash: 'hash-repo-1',
                kind: 'skill',
                name: 'my-skill',
                description: 'Follow ABC error conventions.',
                body: 'Return structured errors.',
                event: 'BeforeStepStart',
                step: 'implement',
                steps: ['implement'],
                provider: '*',
                providers: ['*'],
                order: 10,
                timeout: 60,
                blocking: false,
                global: false,
                repoRoot: false,
              },
            },
          ]
          return Promise.resolve(
            Response.json({
              category: 'skills',
              name: 'my-skill',
              sourcePath: '.kanbanshift/skills/my-skill.md',
              sourceHash: 'hash-repo-1',
              trusted: true,
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="skills" />)

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const editor = (await screen.findByRole('textbox', { name: 'Skills JSON' })) as HTMLTextAreaElement
    fireEvent.change(editor, { target: { value: '{\n  "skills": []\n} ' } })

    const fromRepo = await screen.findByRole('region', { name: 'From repository' })
    fireEvent.click(within(fromRepo).getByRole('button', { name: 'Review' }))
    fireEvent.click(within(fromRepo).getByRole('button', { name: 'Trust and enable' }))

    await waitFor(() => expect(editor.value).toContain('"my-skill"'))
    expect(editor.value).toContain('Return structured errors.')
    expect(editor.value).toContain('Follow ABC error conventions.')
  })

  it(
    'B5: renders A4 and A5 save errors directly inside the submitted form adjacent to submit button and moves focus to the alert',
    async () => {
      vi.stubGlobal(
        'fetch',
        vi.fn((input: string | URL | Request, init?: RequestInit) => {
          const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
          const method = (init?.method ?? 'GET').toUpperCase()

          if (method === 'GET' && url.endsWith('/api/agent-config/global')) {
            return Promise.resolve(Response.json({ projects: [], events: ['BeforeStepStart'], skills: [], hooks: [] }))
          }

          if (method === 'PUT' && url.endsWith('/api/agent-config/global')) {
            return Promise.resolve(
              Response.json(
                {
                  code: 'disallowed_hook_command',
                  error:
                    "Hook command 'npm test' is not allowed. Allowed inline commands: echo, dir, ver, git status, git diff, git log, git rev-parse, dotnet build, dotnet test, dotnet format.",
                },
                { status: 400 },
              ),
            )
          }

          if (method === 'GET' && url.endsWith('/api/projects/p1/permission-rules')) {
            return Promise.resolve(Response.json({ builtIn: { alwaysDenied: ['git push'], alwaysAllowed: [] }, rules: [] }))
          }

          if (method === 'POST' && url.endsWith('/api/projects/p1/permission-rules')) {
            return Promise.resolve(
              Response.json(
                {
                  code: 'forbidden_rule',
                  error: "Rule 'git push *' is always denied by KanbanShift's built-in D15 policy and cannot be allowed.",
                },
                { status: 400 },
              ),
            )
          }

          if (url.includes('/automation')) {
            return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: [], runs: [] }))
          }

          return Promise.resolve(Response.json({}))
        }),
      )

      const { unmount } = render(<GlobalAgentSettings />)
      const hookForm = await screen.findByRole('form', { name: 'Global hook form' }, { timeout: 5000 })
      fireEvent.change(within(hookForm).getByLabelText('Name'), { target: { value: 'bad-hook' } })
      fireEvent.change(within(hookForm).getByLabelText('Command / script'), { target: { value: 'npm test' } })
      fireEvent.click(within(hookForm).getByRole('button', { name: 'Save for review' }))

      const hookAlert = await within(hookForm).findByRole('alert', {}, { timeout: 5000 })
      expect(hookAlert).toHaveTextContent("Hook command 'npm test' is not allowed.")
      await waitFor(() => expect(document.activeElement).toBe(hookAlert))
      const summaryCard = screen.getByRole('region', { name: 'Global defaults' })
      expect(within(summaryCard).queryByRole('alert')).not.toBeInTheDocument()
      unmount()

      render(<ProjectSettings project={sampleProject} section="tools" />)
      const permForm = await screen.findByRole('form', { name: 'Add permission rule' }, { timeout: 5000 })
      fireEvent.change(within(permForm).getByLabelText('Pattern'), { target: { value: 'git push *' } })
      fireEvent.click(within(permForm).getByRole('button', { name: 'Add rule' }))

      const permAlert = await within(permForm).findByRole('alert', {}, { timeout: 5000 })
      expect(permAlert).toHaveTextContent("always denied by KanbanShift's built-in D15 policy")
      await waitFor(() => expect(document.activeElement).toBe(permAlert))

      const mcpForm = screen.getByRole('form', { name: 'MCP read tool form' })
      expect(within(mcpForm).queryByRole('alert')).not.toBeInTheDocument()
    },
    15000,
  )

  it('B6: formats step and provider labels in canonical workflow order across dropdowns and multi-scope item rows', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(
            Response.json({
              events: ['BeforeStepStart'],
              suggestions: [],
              rules: [
                {
                  id: 's-multi',
                  version: 1,
                  hash: 'h-multi',
                  enabled: true,
                  trusted: true,
                  rule: {
                    sourceHash: null,
                    kind: 'skill',
                    name: 'my-skill',
                    body: '# Guide',
                    event: 'BeforeStepStart',
                    step: 'codeReview,implement,plan',
                    steps: ['codeReview', 'implement', 'plan'],
                    provider: 'claudeCode,geminiCli',
                    providers: ['geminiCli', 'claudeCode'],
                    order: 10,
                    timeout: 60,
                    blocking: false,
                    global: false,
                    repoRoot: false,
                  },
                },
              ],
              runs: [],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="skills" />)

    const form = await screen.findByRole('form', { name: 'Skill form' })
    const stepOptions = within(within(form).getByLabelText('Step')).getAllByRole('option').map((o) => o.textContent)
    expect(stepOptions).toContain('Plan')
    expect(stepOptions).toContain('Code Review')
    expect(stepOptions).not.toContain('Plan Review')
    expect(stepOptions).not.toContain('planReview')
    expect(stepOptions).not.toContain('codeReview')

    const providerOptions = within(within(form).getByLabelText('Provider')).getAllByRole('option').map((o) => o.textContent)
    expect(providerOptions).toEqual(['All providers', 'Claude Code', 'Codex', 'Gemini CLI'])

    const row = await screen.findByRole('article', { name: 'my-skill (Project)' })
    expect(within(row).getByText('Step: Plan, Implement, Code Review · Provider: Claude Code, Gemini CLI')).toBeInTheDocument()

    fireEvent.click(within(row).getByRole('button', { name: 'Copy to projects…' }))
    const copyDialog = await screen.findByRole('dialog', { name: 'Copy to projects' })
    expect(within(copyDialog).getByText('Step: Plan, Implement, Code Review · Provider: Claude Code, Gemini CLI')).toBeInTheDocument()
  })

  it('B7: drops Backlog and Done from Overview steps, excludes disconnected Jira MCP tools from available count with Unavailable badge, and shows Repository scope badge', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(
            Response.json({
              events: ['BeforeStepStart'],
              suggestions: [],
              rules: [
                {
                  id: 'sk-repo',
                  version: 1,
                  hash: 'h-sk-repo',
                  enabled: true,
                  trusted: true,
                  rule: {
                    sourceHash: 'sha256-repo',
                    kind: 'skill',
                    name: 'my-skill',
                    body: 'Check handlers.',
                    event: 'BeforeStepStart',
                    step: '*',
                    provider: '*',
                    order: 10,
                    timeout: 60,
                    blocking: false,
                    global: false,
                    repoRoot: false,
                  },
                },
                {
                  id: 'hk-ui',
                  version: 1,
                  hash: 'h-hk-ui',
                  enabled: true,
                  trusted: true,
                  rule: {
                    sourceHash: null,
                    kind: 'hook',
                    name: 'ui-root-hook',
                    body: 'git status --short',
                    event: 'BeforeStepStart',
                    step: 'plan',
                    provider: '*',
                    order: 10,
                    timeout: 60,
                    blocking: false,
                    global: false,
                    repoRoot: true,
                  },
                },
                {
                  id: 'hk-repo',
                  version: 1,
                  hash: 'h-hk-repo',
                  enabled: true,
                  trusted: true,
                  rule: {
                    sourceHash: 'sha256-hook-repo',
                    kind: 'hook',
                    name: 'repo-manifest-hook',
                    body: 'dotnet test',
                    event: 'BeforeStepStart',
                    step: 'plan',
                    provider: '*',
                    order: 20,
                    timeout: 60,
                    blocking: false,
                    global: false,
                    repoRoot: false,
                  },
                },
              ],
              runs: [],
            }),
          )
        }

        if (url.includes('/agent-config/preview')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              step: 'plan',
              provider: 'codex',
              skills: {
                entries: [
                  {
                    id: 'sk-repo',
                    name: 'my-skill',
                    version: 1,
                    scope: 'project',
                    description: 'Check handlers.',
                    line: '- my-skill (v1): Check handlers.',
                    overridesGlobal: false,
                  },
                ],
                usedChars: 34,
                budgetChars: 1500,
                omittedCount: 0,
                totalMatchingCount: 1,
              },
              hooks: [
                {
                  id: 'hk-ui',
                  name: 'ui-root-hook',
                  version: 1,
                  scope: 'project',
                  event: 'BeforeStepStart',
                  step: 'plan',
                  order: 10,
                  timeout: 60,
                  blocking: false,
                  repoRoot: true,
                  enabled: true,
                  trusted: true,
                  active: true,
                  overridesGlobal: false,
                },
                {
                  id: 'hk-repo',
                  name: 'repo-manifest-hook',
                  version: 1,
                  scope: 'project',
                  event: 'BeforeStepStart',
                  step: 'plan',
                  order: 20,
                  timeout: 60,
                  blocking: false,
                  repoRoot: false,
                  enabled: true,
                  trusted: true,
                  active: true,
                  overridesGlobal: false,
                },
              ],
              permissions: {
                projectDefaultApprovalMode: 'ask',
                effectiveApprovalMode: 'readOnly',
                readOnlyStep: true,
                builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only'] },
                projectRules: [],
              },
              mcpTools: {
                jiraConnected: false,
                kanbanshift: [
                  { name: 'kanbanshift_get_ticket_context', description: 'Ticket context' },
                  { name: 'kanbanshift_get_plan', description: 'Plan' },
                ],
                jira: [
                  { name: 'getJiraIssue', description: 'Issue' },
                  { name: 'searchJiraIssuesUsingJql', description: 'Search' },
                ],
                project: [{ name: 'project_status', description: 'Status' }],
              },
              memory: { verifiedCount: 0, wouldInject: false },
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="agent" />)

    const stepSelect = await screen.findByLabelText('Workflow step')
    const stepLabels = within(stepSelect).getAllByRole('option').map((o) => o.textContent)
    expect(stepLabels).toEqual(['Explain', 'Plan', 'Implement', 'Testing', 'Code Review'])

    const skillSection = await screen.findByRole('region', { name: 'Skill catalog' })
    expect(within(skillSection).getByText('Repository')).toBeInTheDocument()
    expect(within(skillSection).queryByText('Project')).not.toBeInTheDocument()

    // A UI-created project hook with repoRoot=true (working dir flag) renders "Project", while sourceHash !== null renders "Repository".
    const hooksSection = screen.getByRole('region', { name: 'Hooks' })
    const hookItems = within(hooksSection).getAllByRole('listitem')
    const uiHookItem = hookItems.find((el) => el.textContent?.includes('ui-root-hook'))!
    const repoHookItem = hookItems.find((el) => el.textContent?.includes('repo-manifest-hook'))!
    expect(within(uiHookItem).getByText('Project')).toBeInTheDocument()
    expect(within(uiHookItem).queryByText('Repository')).not.toBeInTheDocument()
    expect(within(repoHookItem).getByText('Repository')).toBeInTheDocument()
    expect(within(repoHookItem).queryByText('Project')).not.toBeInTheDocument()

    const mcpSection = screen.getByRole('region', { name: 'MCP tools' })
    expect(mcpSection).toHaveTextContent('3 read-only tools')
    const jiraGroup = within(mcpSection).getByRole('region', { name: 'Jira tools' })
    expect(within(jiraGroup).getByText('Unavailable')).toBeInTheDocument()
    expect(jiraGroup.querySelector('svg')).not.toBeNull()
  })

  it('B8: replaces inaccurate custom-rules-first permission copy with accurate built-in-denials-first precedence copy', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/permission-rules')) {
          return Promise.resolve(Response.json({ builtIn: { alwaysDenied: ['git push'], alwaysAllowed: [] }, rules: [] }))
        }

        if (url.includes('/automation')) {
          return Promise.resolve(Response.json({ events: [], suggestions: [], rules: [], runs: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="tools" />)
    expect(await screen.findByText(/Built-in denials always win, then custom deny rules, then allow rules/i)).toBeInTheDocument()
    expect(screen.queryByText(/Custom rules apply first/i)).not.toBeInTheDocument()
  })

  it('B9: disables Publish with an inline hint when hasRemote is false and renders backtick commands as real <code> elements', async () => {
    const noRemoteStatus = {
      branch: 'feature/abc',
      detached: false,
      headSha: 'abc1234',
      upstream: null,
      ahead: 0,
      behind: 0,
      hasCommits: true,
      hasRemote: false,
      lastFetchedAt: null,
      hasTrackedChanges: false,
      isClean: true,
      files: [],
    } as WorkingTreeStatus

    const gitState: GitStatusState = {
      status: noRemoteStatus,
      error: null,
      version: 1,
      refresh: vi.fn(),
      setStatus: vi.fn(),
    }

    const { unmount: unmountChanges } = render(<ChangesPanel projectId="p1" git={gitState} />)
    const publishButton = screen.getByRole('button', { name: 'Publish' })
    expect(publishButton).toBeDisabled()
    expect(screen.getByText(/no remote/i)).toBeInTheDocument()
    unmountChanges()

    render(
      <CalmError message="This repository has no remote. Add one with `git remote add origin <url>`." />,
    )
    const codeEl = screen.getByText('git remote add origin <url>')
    expect(codeEl.tagName).toBe('CODE')
    expect(screen.getByRole('alert').textContent).not.toContain('`')
  })

  it('B9b: renders backtick commands as <code> in Field, Onboarding, ProvidersSettings, and Tools & permissions and validates Hooks/MCP JSON cleanly', async () => {
    expect(validateHooksJson({ hooks: [{ name: 'preflight', body: 'git status --short' }] })).toBeNull()
    expect(
      validateMcpToolsList(
        [{ name: 'getOrders', description: 'x'.repeat(201), body: 'https://example.invalid/mcp' }],
        'mcpTools',
      ),
    ).toBe('mcpTools[0].description must be a string up to 200 characters.')

    const toolRule = mcpToolFromJson({
      name: 'getOrders',
      description: 'Read order summaries.',
      body: 'https://example.invalid/mcp',
    })
    expect(serializeMcpTool(toolRule)).toEqual({
      name: 'getOrders',
      description: 'Read order summaries.',
      body: 'https://example.invalid/mcp',
    })
    expect(sameAutomationRule(toolRule, { ...toolRule, description: 'Changed summary.' })).toBe(false)
    expect(sameAutomationRule(toolRule, { ...toolRule })).toBe(true)

    const { unmount: unmountField } = render(
      <Field label="Repository folder" error="This folder is not inside a Git repository. Run `git init` first or pick the repository folder.">
        <input />
      </Field>,
    )
    expect(screen.getByText('git init').tagName).toBe('CODE')
    expect(screen.getByRole('alert').textContent).not.toContain('`')
    unmountField()

    const onboardingState: OnboardingState = {
      healthy: true,
      projectCount: 0,
      checks: [{ id: 'git', label: 'Git', state: 'ok', summary: 'Detected', detail: '2.50.1' }],
      pendingProject: null,
    }
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (url.includes('/api/onboarding') || url.endsWith('/api/launch')) {
          return Promise.resolve(Response.json(onboardingState))
        }

        if (method === 'POST' && url.endsWith('/api/projects')) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                code: 'not_git',
                error: 'This folder is not inside a Git repository. Run `git init` first or pick the repository folder.',
              }),
              { status: 400, headers: { 'Content-Type': 'application/json' } },
            ),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    const { unmount: unmountOnboarding } = render(<Onboarding projects={[]} onProjectAdded={vi.fn()} onLaunch={vi.fn()} />)
    const folderInput = await screen.findByLabelText(/Repository folder/i)
    fireEvent.change(folderInput, { target: { value: 'C:\\src\\not-a-repo' } })
    fireEvent.click(screen.getByRole('button', { name: /Add project/i }))
    const onboardingAlert = await screen.findByRole('alert')
    expect(within(onboardingAlert).getByText('git init').tagName).toBe('CODE')
    expect(onboardingAlert.textContent).not.toContain('`')
    unmountOnboarding()

    const codexSignedOut: ProviderStatus = {
      ...uncheckedProvider,
      kind: 'codex',
      displayName: 'Codex',
      installed: true,
      version: '0.45.0',
      executablePath: 'C:\\tools\\codex.exe',
      auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: 'Sign in required.', checkedAt: 1_700_000_000_000 },
      detectedAt: 1_700_000_000_000,
      installHint: 'npm install -g @openai/codex',
      loginCommand: 'codex login',
      profiles: [],
    }
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'POST' && url.includes('/login')) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                code: 'unsupported',
                error: "Codex uses its own login. Sign in with an API key via `codex login --with-api-key` in KanbanShift's Codex home.",
              }),
              { status: 400, headers: { 'Content-Type': 'application/json' } },
            ),
          )
        }

        if (url.includes('/api/providers/additional')) {
          return Promise.resolve(Response.json([]))
        }

        if (url.includes('/api/providers')) {
          return Promise.resolve(Response.json([codexSignedOut]))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    const { unmount: unmountProviders } = render(<ProvidersSettings embedded />)
    const signInBtn = await screen.findByRole('button', { name: 'Sign in' })
    fireEvent.click(signInBtn)
    const providerAlert = await screen.findByRole('alert')
    expect(within(providerAlert).getByText('codex login --with-api-key').tagName).toBe('CODE')
    expect(providerAlert.textContent).not.toContain('`')
    unmountProviders()

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'POST' && url.includes('/permission-rules')) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                code: 'forbidden_rule',
                error: 'Cannot allow `git push` because built-in D15 policy always denies it.',
              }),
              { status: 400, headers: { 'Content-Type': 'application/json' } },
            ),
          )
        }

        if (url.includes('/permission-rules')) {
          return Promise.resolve(Response.json({ builtIn: { alwaysDenied: ['git push'], alwaysAllowed: [] }, rules: [] }))
        }

        if (url.includes('/automation')) {
          return Promise.resolve(Response.json({ events: [], suggestions: [], rules: [], runs: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="tools" />)
    const permForm = await screen.findByRole('form', { name: 'Add permission rule' })
    fireEvent.change(within(permForm).getByLabelText('Pattern'), { target: { value: 'git push *' } })
    fireEvent.click(within(permForm).getByRole('button', { name: /Add rule/i }))
    const permAlert = await within(permForm).findByRole('alert')
    expect(within(permAlert).getByText('git push').tagName).toBe('CODE')
    expect(permAlert.textContent).not.toContain('`')
  })

  it('B10: shows Connect Jira CTA and hint in an empty Backlog when Jira is disconnected and opens Settings -> Jira', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.includes('/jira/connection')) {
          return Promise.resolve(Response.json(disconnectedJira))
        }

        if (url.endsWith('/jira')) {
          return Promise.resolve(
            Response.json({
              jiraProjectKey: null,
              acSource: { kind: 'heading', headings: ['Acceptance Criteria'] },
              requirementAuthors: [],
            }),
          )
        }

        if (url.includes('/git/status')) {
          return Promise.resolve(
            Response.json({
              branch: 'main',
              detached: false,
              headSha: 'abc1234',
              upstream: 'origin/main',
              ahead: 0,
              behind: 0,
              hasCommits: true,
              hasRemote: true,
              lastFetchedAt: null,
              hasTrackedChanges: false,
              isClean: true,
              files: [],
            }),
          )
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(
      <AppShell
        connection="connected"
        system={sampleSystem}
        initialView="board"
        projects={[sampleProject]}
        currentProject={sampleProject}
      />,
    )

    const backlog = screen.getByRole('region', { name: 'Backlog' })
    const connectBtn = await within(backlog).findByRole('button', { name: 'Connect Jira' })
    expect(within(backlog).getByText(/Connect Jira to import/i)).toBeInTheDocument()

    // Other empty columns stay clean ("No tickets" only).
    const explain = screen.getByRole('region', { name: 'Explain' })
    expect(within(explain).queryByRole('button', { name: 'Connect Jira' })).not.toBeInTheDocument()

    fireEvent.click(connectBtn)
    const settingsNav = await screen.findByRole('navigation', { name: 'Settings sections' })
    expect(within(settingsNav).getByRole('button', { name: 'Jira' })).toHaveAttribute('aria-current', 'location')
  })
})
