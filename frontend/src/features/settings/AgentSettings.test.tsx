import { useState } from 'react'
import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { Project } from '../../lib/types'
import { ProjectSettings, type ProjectSubSection } from './ProjectSettings'
import { SettingsView, type SettingsSection } from './SettingsView'

const sampleProject: Project = {
  id: 'p1',
  name: 'shop-api',
  repoPath: 'C:\\src\\shop-api',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

const sampleSystem = { version: '0.1.0', startedAt: 1_765_700_000_000, workingSetMb: 74.2, activeAgents: 1, queueLength: 0 }

function createFakeRealtime() {
  const listeners = new Set<(events: EventEnvelope[]) => void>()
  const realtime = {
    subscribe(listener: (events: EventEnvelope[]) => void) {
      listeners.add(listener)
      return () => {
        listeners.delete(listener)
      }
    },
    subscribeProject() {
      return () => undefined
    },
  } as unknown as Realtime

  const emit = (...events: EventEnvelope[]) => {
    act(() => {
      for (const listener of listeners) {
        listener(events)
      }
    })
  }

  return { realtime, emit }
}

function stubEmptyAgentEndpoints() {
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request) => {
      const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

      if (url.includes('/agent-config/preview')) {
        return Promise.resolve(
          Response.json({
            projectId: 'p1',
            step: 'plan',
            provider: 'codex',
            skills: { entries: [], usedChars: 0, budgetChars: 1500, omittedCount: 0, totalMatchingCount: 0 },
            hooks: [],
            permissions: {
              projectDefaultApprovalMode: 'ask',
              effectiveApprovalMode: 'readOnly',
              readOnlyStep: true,
              builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only'] },
              projectRules: [],
            },
            mcpTools: { jiraConnected: false, kanbanshift: [], jira: [], project: [] },
            memory: { verifiedCount: 0, wouldInject: false },
          }),
        )
      }

      if (url.includes('/automation')) {
        return Promise.resolve(Response.json({ events: ['BeforeStepStart', 'AfterStepComplete'], suggestions: [], rules: [], runs: [] }))
      }

      if (url.includes('/permission-rules')) {
        return Promise.resolve(Response.json({ builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only'] }, rules: [] }))
      }

      if (url.includes('/approval-modes')) {
        return Promise.resolve(
          Response.json({
            projectId: 'p1',
            fullAccessConfirmed: false,
            fullAccessConfirmedAt: null,
            providers: [
              { provider: 'claudeCode', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
              { provider: 'codex', approvalMode: 'ask', supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
              { provider: 'geminiCli', approvalMode: 'readOnly', supportedModes: ['readOnly'], updatedAt: null },
            ],
          }),
        )
      }

      if (url.includes('/verification')) {
        return Promise.resolve(Response.json({ commands: [] }))
      }

      if (url.includes('/embeddings')) {
        return Promise.resolve(Response.json({ provider: 'none', endpoint: '', model: '' }))
      }

      return Promise.resolve(Response.json([]))
    }),
  )
}

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('AI agent settings tabs & deep links', () => {
  it('renders all 6 AI agent tabs, supports click and keyboard navigation, and jumps from Overview quick links', async () => {
    stubEmptyAgentEndpoints()

    function Harness() {
      const [section, setSection] = useState<SettingsSection>('agent')
      return (
        <SettingsView
          connection="connected"
          system={sampleSystem}
          theme="light"
          onThemeChange={vi.fn()}
          projects={[sampleProject]}
          currentProject={sampleProject}
          section={section}
          onSectionChange={setSection}
        />
      )
    }

    render(<Harness />)

    const tablist = screen.getByRole('tablist', { name: 'AI agent sections' })
    const tabs = within(tablist).getAllByRole('tab')
    expect(tabs.map((t) => t.textContent)).toEqual(['Overview', 'Skills', 'Hooks', 'Tools & permissions', 'Verification', 'Browser QA', 'Memory'])
    expect(tabs[0]).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByRole('heading', { name: 'Overview' })).toBeInTheDocument()
    expect(screen.getByText(/Effective configuration preview/i)).toBeInTheDocument()

    // Roving keyboard navigation through tabs.
    fireEvent.keyDown(tabs[0]!, { key: 'ArrowRight' })
    expect(within(tablist).getByRole('tab', { name: 'Skills' })).toHaveAttribute('aria-selected', 'true')
    expect(await screen.findByText('No skills configured yet.')).toBeInTheDocument()

    fireEvent.keyDown(within(tablist).getByRole('tab', { name: 'Skills' }), { key: 'End' })
    expect(within(tablist).getByRole('tab', { name: 'Memory' })).toHaveAttribute('aria-selected', 'true')
    expect(await screen.findByRole('heading', { name: 'Memory' })).toBeInTheDocument()

    fireEvent.keyDown(within(tablist).getByRole('tab', { name: 'Memory' }), { key: 'Home' })
    expect(within(tablist).getByRole('tab', { name: 'Overview' })).toHaveAttribute('aria-selected', 'true')

    // Overview section action opens Hooks tab.
    fireEvent.click(await screen.findByRole('button', { name: /Manage hooks/ }))
    expect(within(tablist).getByRole('tab', { name: 'Hooks' })).toHaveAttribute('aria-selected', 'true')
    expect(await screen.findByText('No hooks configured yet.')).toBeInTheDocument()
  })

  it.each<[ProjectSubSection, string]>([
    ['agent', 'Overview'],
    ['skills', 'Skills'],
    ['automation', 'Skills'],
    ['hooks', 'Hooks'],
    ['tools', 'Tools & permissions'],
    ['permissions', 'Tools & permissions'],
    ['verification', 'Verification'],
    ['memory', 'Memory'],
  ])('maps deep-link section "%s" to AI agent tab "%s"', async (section, expectedTab) => {
    stubEmptyAgentEndpoints()

    render(
      <SettingsView
        connection="connected"
        system={sampleSystem}
        theme="light"
        onThemeChange={vi.fn()}
        projects={[sampleProject]}
        currentProject={sampleProject}
        section={section}
        onSectionChange={vi.fn()}
      />,
    )

    const tablist = screen.getByRole('tablist', { name: 'AI agent sections' })
    expect(within(tablist).getByRole('tab', { name: expectedTab })).toHaveAttribute('aria-selected', 'true')
    expect(screen.getByRole('heading', { name: expectedTab })).toBeInTheDocument()
    await act(async () => {
      await Promise.resolve()
    })
  })
})

describe('Skills tab & uniform item row', () => {
  it('shows only skill fields (no Kind select), displays scope/trust badges and global override indicator, and handles actions', async () => {
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const actions: Array<{ url: string; method: string; body?: unknown }> = []

    let rules = [
      {
        id: 's-proj',
        version: 2,
        hash: 'hash-proj',
        enabled: false,
        trusted: false,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'my-skill',
          body: '# Project override',
          event: 'BeforeStepStart',
          step: 'implement',
          provider: 'claudeCode',
          order: 10,
          timeout: 60,
          blocking: false,
          global: false,
          repoRoot: false,
        },
      },
      {
        id: 's-global',
        version: 1,
        hash: 'hash-global',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'my-skill',
          body: '# Global default',
          event: 'BeforeStepStart',
          step: '*',
          provider: '*',
          order: 10,
          timeout: 60,
          blocking: false,
          global: true,
          repoRoot: false,
        },
      },
      {
        id: 's-disabled',
        version: 3,
        hash: 'hash-disabled',
        enabled: false,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'disabled-skill',
          body: '# Trusted but disabled',
          event: 'BeforeStepStart',
          step: 'plan',
          provider: 'geminiCli',
          order: 10,
          timeout: 60,
          blocking: false,
          global: false,
          repoRoot: false,
        },
      },
      {
        id: 'h-other',
        version: 1,
        hash: 'hash-hook',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'hook',
          name: 'disabled-skill',
          body: 'git status --short',
          event: 'BeforeStepStart',
          step: '*',
          provider: '*',
          order: 10,
          timeout: 60,
          blocking: false,
          global: true,
          repoRoot: false,
        },
      },
    ]

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        actions.push({ url, method, body })

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules, runs: [] }))
        }

        if (method === 'GET' && url.endsWith('/api/agent-config/global')) {
          return Promise.resolve(
            Response.json({
              projects: [
                { id: 'p1', name: 'shop-api' },
                { id: 'p2', name: 'docs-site' },
              ],
              events: ['BeforeStepStart'],
              skills: [],
              hooks: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/agent-config/s-proj/copy')) {
          return Promise.resolve(
            Response.json({
              copied: [
                { projectId: 'p2', ruleId: 's-copy', kind: 'skill', name: 'my-skill', version: 1, hash: 'h-copy', enabled: false, trusted: false },
              ],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/agent-config/s-proj/promote')) {
          return Promise.resolve(
            Response.json({
              id: 's-global',
              version: 2,
              hash: 'hash-promoted',
              enabled: false,
              trusted: false,
              rule: {
                sourceHash: null,
                kind: 'skill',
                name: 'my-skill',
                body: '# Project override',
                event: 'BeforeStepStart',
                step: 'implement',
                provider: 'claudeCode',
                order: 10,
                timeout: 60,
                blocking: false,
                global: true,
                repoRoot: false,
              },
              usedBy: [],
              overriddenBy: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/automation/s-proj')) {
          if (body.action === 'trust') {
            rules = rules.map((r) => (r.id === 's-proj' ? { ...r, enabled: true, trusted: true } : r))
          } else if (body.action === 'disable') {
            rules = rules.map((r) => (r.id === 's-proj' ? { ...r, enabled: false, trusted: false } : r))
          } else if (body.action === 'delete') {
            rules = rules.filter((r) => r.id !== 's-proj')
          }
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'PUT' && url.endsWith('/api/projects/p1/automation')) {
          rules = [
            ...rules,
            {
              id: 's-new',
              version: 1,
              hash: 'hash-new',
              enabled: false,
              trusted: false,
              rule: body,
            },
          ]
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="skills" />)

    // Form contains only project skill fields — no Kind select, no hook fields, and no All projects / Global checkbox.
    const form = screen.getByRole('form', { name: 'Skill form' })
    expect(within(form).getByLabelText('Name')).toBeInTheDocument()
    expect(within(form).getByLabelText('Step')).toBeInTheDocument()
    expect(within(form).getByLabelText('Provider')).toBeInTheDocument()
    expect(within(form).queryByLabelText(/All projects|Global/i)).not.toBeInTheDocument()
    expect(within(form).getByLabelText('Skill instructions / SKILL.md')).toBeInTheDocument()
    expect(within(form).queryByLabelText(/Entry type|Kind/i)).not.toBeInTheDocument()
    expect(within(form).queryByLabelText(/Event|Order|Timeout|Blocking|Repository root/i)).not.toBeInTheDocument()

    // Uniform item rows render only skills (hook is excluded).
    const projectSkillRow = await screen.findByRole('article', { name: 'my-skill (Project)' })
    expect(within(projectSkillRow).getByText('Project')).toBeInTheDocument()
    expect(within(projectSkillRow).getByText('Needs review')).toBeInTheDocument()
    expect(within(projectSkillRow).getByText('v2')).toBeInTheDocument()
    expect(within(projectSkillRow).getByText('Step: Implement · Provider: Claude Code')).toBeInTheDocument()
    expect(within(projectSkillRow).getByText('overrides Global my-skill')).toBeInTheDocument()
    expect(within(projectSkillRow).getByRole('button', { name: 'Copy to projects…' })).toBeInTheDocument()
    expect(within(projectSkillRow).getByRole('button', { name: 'Promote to global' })).toBeInTheDocument()

    const globalSkillRow = screen.getByRole('article', { name: 'my-skill (Global)' })
    expect(within(globalSkillRow).getByText('Global')).toBeInTheDocument()
    expect(within(globalSkillRow).getByText('Enabled')).toBeInTheDocument()
    expect(within(globalSkillRow).getByText('v1')).toBeInTheDocument()
    expect(within(globalSkillRow).queryByText(/overrides Global/)).not.toBeInTheDocument()
    expect(within(globalSkillRow).getByText('Inherited from Settings → Global defaults.')).toBeInTheDocument()
    expect(within(globalSkillRow).queryByRole('button', { name: 'Promote to global' })).not.toBeInTheDocument()
    expect(within(globalSkillRow).getByRole('button', { name: 'Copy to projects…' })).toBeInTheDocument()

    // Different kind (global hook named "disabled-skill") does NOT trigger an override indicator on the skill.
    const disabledSkillRow = screen.getByRole('article', { name: 'disabled-skill (Project)' })
    expect(within(disabledSkillRow).getByText('Disabled')).toBeInTheDocument()
    expect(within(disabledSkillRow).getByText('Step: Plan · Provider: Gemini CLI')).toBeInTheDocument()
    expect(within(disabledSkillRow).queryByText(/overrides Global/)).not.toBeInTheDocument()
    expect(screen.queryByText('git status --short')).not.toBeInTheDocument()

    // Copy project skill to another project (excludes current project shop-api).
    fireEvent.click(within(projectSkillRow).getByRole('button', { name: 'Copy to projects…' }))
    const copyDialog = await screen.findByRole('dialog', { name: 'Copy to projects' })
    expect(await within(copyDialog).findByRole('checkbox', { name: 'docs-site' })).toBeInTheDocument()
    expect(within(copyDialog).queryByRole('checkbox', { name: 'shop-api' })).not.toBeInTheDocument()
    fireEvent.click(within(copyDialog).getByRole('checkbox', { name: 'docs-site' }))
    fireEvent.click(within(copyDialog).getByRole('button', { name: 'Copy' }))
    await waitFor(() =>
      expect(actions).toContainEqual({
        url: '/api/agent-config/s-proj/copy',
        method: 'POST',
        body: { targetProjectIds: ['p2'] },
      }),
    )
    expect(await screen.findByRole('status')).toHaveTextContent('Copied to 1 project as disabled and untrusted.')

    // Promote project skill to global defaults.
    fireEvent.click(within(projectSkillRow).getByRole('button', { name: 'Promote to global' }))
    await waitFor(() =>
      expect(actions).toContainEqual({
        url: '/api/agent-config/s-proj/promote',
        method: 'POST',
        body: undefined,
      }),
    )
    expect(await screen.findByRole('status')).toHaveTextContent('Promoted to Global defaults (disabled until reviewed and trusted).')

    // Trust and enable -> Disable -> Delete on project skill.
    fireEvent.click(within(projectSkillRow).getByRole('button', { name: 'Trust and enable' }))
    expect(await within(projectSkillRow).findByText('Enabled')).toBeInTheDocument()

    fireEvent.click(within(projectSkillRow).getByRole('button', { name: 'Disable' }))
    expect(await within(projectSkillRow).findByText('Needs review')).toBeInTheDocument()

    fireEvent.click(within(projectSkillRow).getByRole('button', { name: 'Delete' }))
    expect(confirmSpy).toHaveBeenCalled()
    await waitFor(() => expect(screen.queryByRole('article', { name: 'my-skill (Project)' })).not.toBeInTheDocument())

    // Save a new project-scoped skill from the dedicated form (always global: false).
    fireEvent.change(within(form).getByLabelText('Name'), { target: { value: 'review-checklist' } })
    fireEvent.change(within(form).getByLabelText('Step'), { target: { value: 'codeReview' } })
    fireEvent.change(within(form).getByLabelText('Provider'), { target: { value: 'codex' } })
    fireEvent.change(within(form).getByLabelText('Skill instructions / SKILL.md'), { target: { value: 'Check error handling.' } })
    fireEvent.click(within(form).getByRole('button', { name: 'Save for review' }))

    expect(await screen.findByRole('article', { name: 'review-checklist (Project)' })).toBeInTheDocument()
    expect(
      actions.some(
        (call) =>
          call.method === 'PUT' &&
          (call.body as { kind?: string; name?: string; provider?: string; global?: boolean })?.kind === 'skill' &&
          (call.body as { name?: string })?.name === 'review-checklist' &&
          (call.body as { provider?: string })?.provider === 'codex' &&
          (call.body as { global?: boolean })?.global === false,
      ),
    ).toBe(true)
  })
})

describe('Hooks tab', () => {
  it('shows only hook fields (no Kind/Provider), repository suggestions, Repository scope badge, override indicator, and recent hook runs', async () => {
    const repoSuggestion = {
      sourceHash: 'abc123def456',
      kind: 'hook',
      name: 'repo-check',
      body: 'git status --short',
      event: 'BeforeTesting',
      step: '*',
      provider: '*',
      order: 5,
      timeout: 30,
      blocking: true,
      global: false,
      repoRoot: true,
    }

    const rules = [
      {
        id: 'h-repo',
        version: 1,
        hash: 'hash-repo',
        enabled: true,
        trusted: true,
        rule: repoSuggestion,
      },
      {
        id: 'h-global',
        version: 1,
        hash: 'hash-global',
        enabled: true,
        trusted: true,
        rule: {
          ...repoSuggestion,
          sourceHash: null,
          global: true,
        },
      },
      {
        id: 's-ignored',
        version: 1,
        hash: 'hash-skill',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'ignored-skill',
          body: 'Should not appear on Hooks tab',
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
    ]

    const hookCalls: Array<{ url: string; method: string; body?: unknown }> = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        hookCalls.push({ url, method, body })

        if (url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(
            Response.json({
              events: ['BeforeStepStart', 'BeforeTesting', 'AfterStepComplete'],
              suggestions: [repoSuggestion],
              rules,
              runs: [{ name: 'repo-check', event: 'BeforeTesting', status: 'passed', output: 'clean tree', at: 1_765_700_000_000 }],
            }),
          )
        }

        if (method === 'GET' && url.endsWith('/api/agent-config/global')) {
          return Promise.resolve(
            Response.json({
              projects: [
                { id: 'p1', name: 'shop-api' },
                { id: 'p2', name: 'docs-site' },
              ],
              events: ['BeforeStepStart', 'BeforeTesting', 'AfterStepComplete'],
              skills: [],
              hooks: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/agent-config/h-repo/copy')) {
          return Promise.resolve(
            Response.json({
              copied: [
                { projectId: 'p2', ruleId: 'h-copy', kind: 'hook', name: 'repo-check', version: 1, hash: 'h-copy', enabled: false, trusted: false },
              ],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/agent-config/h-repo/promote')) {
          return Promise.resolve(
            Response.json({
              id: 'h-global',
              version: 2,
              hash: 'hash-promoted-hook',
              enabled: false,
              trusted: false,
              rule: { ...repoSuggestion, sourceHash: null, global: true },
              usedBy: [],
              overriddenBy: [],
            }),
          )
        }

        if (url.endsWith('/api/projects/p1/agent-config/suggestions')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              manifestRoot: '.kanbanshift',
              skills: [],
              hooks: [
                {
                  category: 'hooks',
                  name: 'repo-check',
                  sourcePath: '.kanbanshift/hooks.json',
                  sourceHash: 'abc123def456',
                  content: {
                    name: 'repo-check',
                    event: 'BeforeTesting',
                    step: '*',
                    command: 'git status --short',
                    script: false,
                    scriptPath: null,
                    timeout: 30,
                    order: 5,
                    blocking: true,
                    repoRoot: true,
                  },
                  currentContent: {
                    name: 'repo-check',
                    event: 'BeforeTesting',
                    step: '*',
                    command: 'git status --short',
                    script: false,
                    scriptPath: null,
                    timeout: 30,
                    order: 5,
                    blocking: true,
                    repoRoot: true,
                  },
                  status: 'matching',
                  validationError: null,
                },
              ],
              mcp: [],
              verification: [],
              permissions: [],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="hooks" />)

    // Form contains only project hook fields — no Kind, Provider, or All projects / Global checkbox.
    const form = screen.getByRole('form', { name: 'Hook form' })
    expect(within(form).getByLabelText('Name')).toBeInTheDocument()
    expect(within(form).getByLabelText('Event')).toBeInTheDocument()
    expect(within(form).getByLabelText('Step')).toBeInTheDocument()
    expect(within(form).getByLabelText('Order')).toBeInTheDocument()
    expect(within(form).getByLabelText('Timeout (s)')).toBeInTheDocument()
    expect(within(form).getByLabelText('Blocking')).toBeInTheDocument()
    expect(within(form).getByLabelText('Run from repository root')).toBeInTheDocument()
    expect(within(form).queryByLabelText(/All projects|Global/i)).not.toBeInTheDocument()
    expect(within(form).getByLabelText('Command / script')).toBeInTheDocument()
    expect(within(form).queryByLabelText(/Entry type|Kind|Provider/i)).not.toBeInTheDocument()

    // Blocking disables on non-Before events.
    const blockingCheckbox = within(form).getByLabelText('Blocking') as HTMLInputElement
    expect(blockingCheckbox).toBeEnabled()
    fireEvent.click(blockingCheckbox)
    expect(blockingCheckbox).toBeChecked()
    fireEvent.change(within(form).getByLabelText('Event'), { target: { value: 'AfterStepComplete' } })
    expect(blockingCheckbox).toBeDisabled()
    expect(blockingCheckbox).not.toBeChecked()

    // Repository scope badge, SHA-256, no Edit button, Copy/Promote buttons, and overrides Global indicator.
    const repoHookRow = await screen.findByRole('article', { name: 'repo-check (Repository)' })
    expect(within(repoHookRow).getByText('Repository')).toBeInTheDocument()
    expect(within(repoHookRow).getByText('Enabled')).toBeInTheDocument()
    expect(within(repoHookRow).getByText('overrides Global repo-check')).toBeInTheDocument()
    expect(within(repoHookRow).getByText(/Repository SHA-256 abc123def456/)).toBeInTheDocument()
    expect(within(repoHookRow).queryByRole('button', { name: 'Edit' })).not.toBeInTheDocument()
    expect(within(repoHookRow).getByRole('button', { name: 'Copy to projects…' })).toBeInTheDocument()
    expect(within(repoHookRow).getByRole('button', { name: 'Promote to global' })).toBeInTheDocument()
    expect(screen.queryByText('ignored-skill')).not.toBeInTheDocument()

    // Inherited global hook is read-only and never shows Promote to global.
    const globalHookRow = screen.getByRole('article', { name: 'repo-check (Global)' })
    expect(within(globalHookRow).getByText('Inherited from Settings → Global defaults.')).toBeInTheDocument()
    expect(within(globalHookRow).queryByRole('button', { name: 'Promote to global' })).not.toBeInTheDocument()

    // Copy & Promote actions on project hook row call backend copy/promote endpoints.
    fireEvent.click(within(repoHookRow).getByRole('button', { name: 'Copy to projects…' }))
    const copyDialog = await screen.findByRole('dialog', { name: 'Copy to projects' })
    fireEvent.click(await within(copyDialog).findByRole('checkbox', { name: 'docs-site' }))
    fireEvent.click(within(copyDialog).getByRole('button', { name: 'Copy' }))
    await waitFor(() =>
      expect(hookCalls).toContainEqual({
        url: '/api/agent-config/h-repo/copy',
        method: 'POST',
        body: { targetProjectIds: ['p2'] },
      }),
    )
    expect(await screen.findByRole('status')).toHaveTextContent('Copied to 1 project as disabled and untrusted.')

    fireEvent.click(within(repoHookRow).getByRole('button', { name: 'Promote to global' }))
    await waitFor(() =>
      expect(hookCalls).toContainEqual({
        url: '/api/agent-config/h-repo/promote',
        method: 'POST',
        body: undefined,
      }),
    )
    expect(await screen.findByRole('status')).toHaveTextContent('Promoted to Global defaults (disabled until reviewed and trusted).')

    // Repository suggestions section & recent hook runs remain available.
    const fromRepoSection = await screen.findByRole('region', { name: 'From repository' })
    expect(within(fromRepoSection).getByText('.kanbanshift/hooks.json')).toBeInTheDocument()
    const reviewBtn = within(fromRepoSection).getByRole('button', { name: 'Review' })
    expect(reviewBtn).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(reviewBtn)
    expect(reviewBtn).toHaveAttribute('aria-expanded', 'true')
    expect(within(fromRepoSection).getByLabelText('Proposed manifest for repo-check')).toHaveTextContent('git status --short')

    const runsSection = screen.getByRole('region', { name: 'Hook runs' })
    expect(within(runsSection).getByText(/repo-check · BeforeTesting · passed/)).toBeInTheDocument()
  })
})

describe('Tools & permissions tab', () => {
  it('manages per-project approval defaults (with once-per-project Full access confirmation and realtime sync), MCP read tools, and permission rules', async () => {
    const { realtime, emit } = createFakeRealtime()
    const puts: Array<{ url: string; body: unknown }> = []
    let confirmed = false
    let claudeMode = 'ask'
    let codexMode = 'ask'
    let geminiSupported = ['readOnly']
    let geminiMode = 'readOnly'

    const approvalPayload = () => ({
      projectId: 'p1',
      fullAccessConfirmed: confirmed,
      fullAccessConfirmedAt: confirmed ? 1234 : null,
      providers: [
        { provider: 'claudeCode', approvalMode: claudeMode, supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: 1234 },
        { provider: 'codex', approvalMode: codexMode, supportedModes: ['ask', 'autoEdits', 'fullAccess'], updatedAt: null },
        { provider: 'geminiCli', approvalMode: geminiMode, supportedModes: geminiSupported, updatedAt: null },
      ],
    })

    let automationRules = [
      {
        id: 'm1',
        version: 1,
        hash: 'hash-mcp',
        enabled: false,
        trusted: false,
        rule: {
          sourceHash: null,
          kind: 'mcp',
          name: 'get_build_status',
          body: 'https://127.0.0.1:8080/mcp',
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
        id: 's1',
        version: 1,
        hash: 'hash-skill',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'hidden-skill',
          body: 'Do not list in MCP tools',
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
    ]

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (url === '/api/projects/p1/approval-modes') {
          return Promise.resolve(Response.json(approvalPayload()))
        }

        if (url.startsWith('/api/projects/p1/approval-modes/') && method === 'PUT') {
          puts.push({ url, body })

          if (url.endsWith('/claudeCode')) {
            claudeMode = body.approvalMode
          } else if (url.endsWith('/codex')) {
            codexMode = body.approvalMode
          } else if (url.endsWith('/geminiCli')) {
            geminiMode = body.approvalMode
          }

          if (body.confirmFullAccess) {
            confirmed = true
          }

          return Promise.resolve(Response.json(approvalPayload()))
        }

        if (url === '/api/projects/p1/permission-rules') {
          return Promise.resolve(
            Response.json({
              builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only workspace tools'] },
              rules: [],
            }),
          )
        }

        if (url === '/api/projects/p1/automation' && method === 'GET') {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: automationRules, runs: [] }))
        }

        if (url === '/api/projects/p1/automation' && method === 'PUT') {
          automationRules = [
            ...automationRules,
            {
              id: 'm2',
              version: 1,
              hash: 'hash-mcp-2',
              enabled: false,
              trusted: false,
              rule: body,
            },
          ]
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="tools" realtime={realtime} />)

    // 1. Per-project approval defaults.
    const claudeSelect = await screen.findByRole('combobox', { name: 'Default approval level for Claude Code' })
    expect(within(claudeSelect).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Ask every time',
      'Auto-approve edits',
      'Full access',
    ])

    const geminiSelect = screen.getByRole('combobox', { name: 'Default approval level for Gemini CLI' })
    expect(within(geminiSelect).getAllByRole('option').map((o) => o.textContent)).toEqual(['Read only'])
    expect(geminiSelect).toBeDisabled()

    // First Full access selection prompts once per project.
    fireEvent.change(claudeSelect, { target: { value: 'fullAccess' } })
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Enable Full access for shop-api?')
    fireEvent.click(screen.getByRole('button', { name: 'Enable Full access' }))

    await waitFor(() =>
      expect(puts).toContainEqual({
        url: '/api/projects/p1/approval-modes/claudeCode',
        body: { approvalMode: 'fullAccess', confirmFullAccess: true },
      }),
    )
    await waitFor(() => expect(claudeSelect).toHaveValue('fullAccess'))

    // Second provider skips confirmation dialog on the confirmed project.
    const codexSelect = screen.getByRole('combobox', { name: 'Default approval level for Codex' })
    fireEvent.change(codexSelect, { target: { value: 'fullAccess' } })
    expect(screen.queryByRole('alertdialog')).not.toBeInTheDocument()
    await waitFor(() =>
      expect(puts).toContainEqual({
        url: '/api/projects/p1/approval-modes/codex',
        body: { approvalMode: 'fullAccess', confirmFullAccess: false },
      }),
    )

    // Realtime ProviderChanged updates Gemini CLI to ACP write modes.
    geminiSupported = ['ask', 'autoEdits', 'fullAccess']
    geminiMode = 'ask'
    emit({ id: 'evt-1', type: 'ProviderChanged', at: 100, payload: { kind: 'geminiCli' } })
    await waitFor(() => expect(geminiSelect).not.toBeDisabled())
    expect(within(geminiSelect).getAllByRole('option').map((o) => o.textContent)).toEqual([
      'Ask every time',
      'Auto-approve edits',
      'Full access',
    ])

    // 2. Dedicated MCP read tool form shows ONLY Exact tool name + Description / configuration.
    const mcpForm = screen.getByRole('form', { name: 'MCP read tool form' })
    expect(within(mcpForm).getByLabelText('Exact tool name')).toBeInTheDocument()
    expect(within(mcpForm).getByLabelText('Description / configuration')).toBeInTheDocument()
    expect(within(mcpForm).queryByLabelText(/Entry type|Kind|Event|Step|Provider|All projects/i)).not.toBeInTheDocument()

    // Lists only MCP read tools via uniform AgentItemRow.
    const mcpRow = await screen.findByRole('article', { name: 'get_build_status (Project)' })
    expect(within(mcpRow).getByText('Project')).toBeInTheDocument()
    expect(within(mcpRow).getByText('Needs review')).toBeInTheDocument()
    expect(screen.queryByText('hidden-skill')).not.toBeInTheDocument()

    fireEvent.change(within(mcpForm).getByLabelText('Exact tool name'), { target: { value: 'list_deployments' } })
    fireEvent.change(within(mcpForm).getByLabelText('Description / configuration'), { target: { value: 'https://127.0.0.1:9090/mcp' } })
    fireEvent.click(within(mcpForm).getByRole('button', { name: 'Save for review' }))
    expect(await screen.findByRole('article', { name: 'list_deployments (Project)' })).toBeInTheDocument()

    // 3. Permission rules built-ins & on-demand JSON editor toggle are present.
    expect(screen.getByText('git push')).toBeInTheDocument()
    expect(screen.getByText('read-only workspace tools')).toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: 'Tools & permissions JSON' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    expect(screen.getByRole('textbox', { name: 'Tools & permissions JSON' })).toBeInTheDocument()
  })
})

function importFile(label: string, fileName: string, content: string) {
  const file = new File([content], fileName)
  Object.defineProperty(file, 'arrayBuffer', { value: async () => new TextEncoder().encode(content).buffer })
  fireEvent.change(screen.getByLabelText(label), { target: { files: [file] } })
}

describe('Project automation imports', () => {
  it('loads a named Markdown skill for review with all providers selected', async () => {
    vi.stubGlobal('fetch', vi.fn(async () => Response.json({ rules: [], events: [], skills: [], hooks: [], permissions: [], verification: [] })))
    render(<ProjectSettings project={sampleProject} section="skills" />)

    const body = '---\nname: build-check\ndescription: Check the build\n---\n# Build check'
    importFile('Import SKILL.md', 'SKILL.md', body)

    await waitFor(() => expect(screen.getByLabelText('Skill instructions / SKILL.md')).toHaveValue(body))
    expect(screen.getByLabelText('Name', { exact: true })).toHaveValue('build-check')
    expect(screen.getByLabelText('Provider', { exact: true })).toHaveValue('*')
    expect(screen.getByRole('button', { name: 'Save for review' })).toBeEnabled()
  })

  it('imports a hook manifest as a project rule for review', async () => {
    const writes: unknown[] = []
    vi.stubGlobal('fetch', vi.fn(async (url: string, init?: RequestInit) => {
      if (url.endsWith('/automation') && init?.method === 'PUT') {
        writes.push(JSON.parse(String(init.body)))
        return new Response(null, { status: 204 })
      }
      return Response.json({ rules: [], events: [], skills: [], hooks: [], permissions: [], verification: [] })
    }))
    render(<ProjectSettings project={sampleProject} section="hooks" />)

    await waitFor(() => expect(screen.getByRole('button', { name: 'Import hooks.json' })).toBeEnabled())
    importFile('Import hooks.json', 'hooks.json', JSON.stringify([
      { name: 'show-status', event: 'BeforeAgentStart', command: 'git status --short', steps: ['implement'] },
    ]))

    expect(await screen.findByText(/Imported 1 of 1 hooks for review/)).toBeInTheDocument()
    expect(writes).toEqual([expect.objectContaining({
      name: 'show-status',
      event: 'BeforeAgentStart',
      body: 'git status --short',
      step: 'implement',
      global: false,
    })])
  })
})
