import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { GlobalAgentSettings } from './GlobalAgentSettings'
import type { GlobalAgentConfigResponse, GlobalRuleEntry } from './agent/automationApi'

afterEach(() => {
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

function makeGlobalSkill(overrides: Partial<GlobalRuleEntry> = {}): GlobalRuleEntry {
  return {
    id: 'gs-1',
    version: 1,
    hash: 'hash-gs-1',
    enabled: true,
    trusted: true,
    rule: {
      sourceHash: null,
      kind: 'skill',
      name: 'my-skill',
      body: '# Follow clean-room guidelines',
      event: 'BeforeStepStart',
      step: 'implement',
      provider: 'claudeCode',
      order: 10,
      timeout: 60,
      blocking: false,
      global: true,
      repoRoot: false,
    },
    usedBy: [
      { projectId: 'p1', projectName: 'Alpha' },
      { projectId: 'p2', projectName: 'Beta' },
    ],
    overriddenBy: [{ projectId: 'p3', projectName: 'Gamma' }],
    ...overrides,
  }
}

function makeGlobalHook(overrides: Partial<GlobalRuleEntry> = {}): GlobalRuleEntry {
  return {
    id: 'gh-1',
    version: 2,
    hash: 'hash-gh-1',
    enabled: true,
    trusted: true,
    rule: {
      sourceHash: null,
      kind: 'hook',
      name: 'check-status',
      body: 'git status --short',
      event: 'BeforeTesting',
      step: '*',
      provider: '*',
      order: 5,
      timeout: 30,
      blocking: true,
      global: true,
      repoRoot: true,
    },
    usedBy: [{ projectId: 'p1', projectName: 'Alpha' }],
    overriddenBy: [
      { projectId: 'p2', projectName: 'Beta' },
      { projectId: 'p3', projectName: 'Gamma' },
    ],
    ...overrides,
  }
}

describe('GlobalAgentSettings', () => {
  it('renders global skills and hooks with usage and override indicators, creates untrusted rules, and handles trust, disable, edit, and delete', async () => {
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(true)
    const calls: Array<{ url: string; method: string; body?: unknown }> = []

    let state: GlobalAgentConfigResponse = {
      projects: [
        { id: 'p1', name: 'Alpha' },
        { id: 'p2', name: 'Beta' },
        { id: 'p3', name: 'Gamma' },
      ],
      events: ['BeforeStepStart', 'BeforeTesting', 'AfterStepComplete'],
      skills: [makeGlobalSkill()],
      hooks: [makeGlobalHook()],
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ url, method, body })

        if (method === 'GET' && url.endsWith('/api/agent-config/global')) {
          return Promise.resolve(Response.json(state))
        }

        if (method === 'PUT' && url.endsWith('/api/agent-config/global')) {
          const saved: GlobalRuleEntry = {
            id: body.kind === 'skill' ? 'gs-new' : 'gh-new',
            version: 1,
            hash: `hash-${body.name}`,
            enabled: false,
            trusted: false,
            rule: { ...body, global: true, sourceHash: null },
            usedBy: [],
            overriddenBy: [],
          }

          if (body.kind === 'skill') {
            state = { ...state, skills: [...state.skills.filter((s) => s.rule.name !== body.name), saved] }
          } else {
            state = { ...state, hooks: [...state.hooks.filter((h) => h.rule.name !== body.name), saved] }
          }

          return Promise.resolve(Response.json(saved))
        }

        if (method === 'POST' && url.includes('/api/agent-config/global/')) {
          const id = url.split('/').pop()!

          const updateList = (items: GlobalRuleEntry[]) => {
            if (body.action === 'delete') {
              return items.filter((item) => item.id !== id)
            }

            return items.map((item) => {
              if (item.id !== id) {
                return item
              }

              if (body.action === 'trust') {
                return {
                  ...item,
                  enabled: true,
                  trusted: true,
                  usedBy: state.projects.map((p) => ({ projectId: p.id, projectName: p.name })),
                }
              }

              return {
                ...item,
                enabled: false,
                trusted: true,
                usedBy: [],
              }
            })
          }

          state = {
            ...state,
            skills: updateList(state.skills),
            hooks: updateList(state.hooks),
          }
          return Promise.resolve(Response.json(state))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<GlobalAgentSettings />)

    expect(screen.getByRole('heading', { name: 'Global defaults' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.getByRole('heading', { name: 'Global skills' })).toHaveClass('font-serif', 'text-title', 'font-semibold')
    expect(screen.getByRole('heading', { name: 'Global hooks' })).toHaveClass('font-serif', 'text-title', 'font-semibold')

    // Neither global form renders an "All projects" or "Global" checkbox.
    const skillForm = screen.getByRole('form', { name: 'Global skill form' })
    expect(within(skillForm).queryByLabelText(/All projects|Global/i)).not.toBeInTheDocument()
    const hookForm = screen.getByRole('form', { name: 'Global hook form' })
    expect(within(hookForm).queryByLabelText(/All projects|Global/i)).not.toBeInTheDocument()

    // Existing global skill displays usage & override indicators accurately.
    const skillRow = await screen.findByRole('article', { name: 'my-skill (Global)' })
    expect(within(skillRow).getByText('Global')).toBeInTheDocument()
    expect(within(skillRow).getByText('Enabled')).toBeInTheDocument()
    expect(within(skillRow).getByText('Used by 2 projects')).toBeInTheDocument()
    expect(within(skillRow).getByText('Alpha, Beta')).toBeInTheDocument()
    expect(within(skillRow).getByText('Overridden in Gamma')).toBeInTheDocument()
    expect(within(skillRow).queryByRole('button', { name: 'Promote to global' })).not.toBeInTheDocument()

    // Existing global hook displays singular usage & multi-project override indicator.
    const hookRow = screen.getByRole('article', { name: 'check-status (Global)' })
    expect(within(hookRow).getByText('Used by 1 project')).toBeInTheDocument()
    expect(within(hookRow).getByText('Alpha')).toBeInTheDocument()
    expect(within(hookRow).getByText('Overridden in Beta, Gamma')).toBeInTheDocument()

    // Create a new global skill via PUT /api/agent-config/global (starts disabled & untrusted).
    fireEvent.change(within(skillForm).getByLabelText('Name'), { target: { value: 'abc-checklist' } })
    fireEvent.change(within(skillForm).getByLabelText('Step'), { target: { value: 'codeReview' } })
    fireEvent.change(within(skillForm).getByLabelText('Provider'), { target: { value: 'codex' } })
    fireEvent.change(within(skillForm).getByLabelText('Skill instructions / SKILL.md'), { target: { value: 'Verify edge cases.' } })
    fireEvent.click(within(skillForm).getByRole('button', { name: 'Save for review' }))

    const newSkillRow = await screen.findByRole('article', { name: 'abc-checklist (Global)' })
    expect(within(newSkillRow).getByText('Needs review')).toBeInTheDocument()
    expect(within(newSkillRow).getByText('Used by 0 projects')).toBeInTheDocument()
    expect(
      calls.some(
        (call) =>
          call.method === 'PUT' &&
          call.url === '/api/agent-config/global' &&
          (call.body as { kind?: string; name?: string; global?: boolean })?.kind === 'skill' &&
          (call.body as { name?: string })?.name === 'abc-checklist' &&
          (call.body as { global?: boolean })?.global === true,
      ),
    ).toBe(true)

    // Trust -> Disable -> Delete the new global skill via POST /api/agent-config/global/{id}.
    fireEvent.click(within(newSkillRow).getByRole('button', { name: 'Trust and enable' }))
    expect(await within(newSkillRow).findByText('Enabled')).toBeInTheDocument()
    expect(within(newSkillRow).getByText('Used by 3 projects')).toBeInTheDocument()
    expect(calls).toContainEqual({
      url: '/api/agent-config/global/gs-new',
      method: 'POST',
      body: { action: 'trust', version: 1, hash: 'hash-abc-checklist' },
    })

    fireEvent.click(within(newSkillRow).getByRole('button', { name: 'Disable' }))
    expect(await within(newSkillRow).findByText('Disabled')).toBeInTheDocument()
    expect(within(newSkillRow).getByText('Used by 0 projects')).toBeInTheDocument()

    // Edit existing global skill -> saves as Needs review again.
    fireEvent.click(within(newSkillRow).getByRole('button', { name: 'Edit' }))
    expect(within(skillForm).getByLabelText('Name')).toHaveValue('abc-checklist')
    expect(within(skillForm).getByRole('button', { name: 'Cancel' })).toBeInTheDocument()
    fireEvent.change(within(skillForm).getByLabelText('Skill instructions / SKILL.md'), {
      target: { value: 'Verify edge cases and error states.' },
    })
    fireEvent.click(within(skillForm).getByRole('button', { name: 'Save for review' }))
    expect(await within(newSkillRow).findByText('Needs review')).toBeInTheDocument()
    expect(within(newSkillRow).getByText('Verify edge cases and error states.')).toBeInTheDocument()

    fireEvent.click(within(newSkillRow).getByRole('button', { name: 'Delete' }))
    expect(confirmSpy).toHaveBeenCalled()
    await waitFor(() => expect(screen.queryByRole('article', { name: 'abc-checklist (Global)' })).not.toBeInTheDocument())

    // Create a new global hook via PUT /api/agent-config/global.
    fireEvent.change(within(hookForm).getByLabelText('Name'), { target: { value: 'verify-branch' } })
    fireEvent.change(within(hookForm).getByLabelText('Event'), { target: { value: 'BeforeTesting' } })
    fireEvent.click(within(hookForm).getByLabelText('Blocking'))
    fireEvent.change(within(hookForm).getByLabelText('Command / script'), { target: { value: 'git status --short' } })
    fireEvent.click(within(hookForm).getByRole('button', { name: 'Save for review' }))

    const newHookRow = await screen.findByRole('article', { name: 'verify-branch (Global)' })
    expect(within(newHookRow).getByText('Needs review')).toBeInTheDocument()
    expect(
      calls.some(
        (call) =>
          call.method === 'PUT' &&
          call.url === '/api/agent-config/global' &&
          (call.body as { kind?: string; name?: string; blocking?: boolean; global?: boolean })?.kind === 'hook' &&
          (call.body as { name?: string })?.name === 'verify-branch' &&
          (call.body as { blocking?: boolean })?.blocking === true &&
          (call.body as { global?: boolean })?.global === true,
      ),
    ).toBe(true)
  })

  it('opens Copy to projects dialog, calls POST /api/agent-config/{id}/copy, and confirms copies start disabled and untrusted', async () => {
    const calls: Array<{ url: string; method: string; body?: unknown }> = []

    const state: GlobalAgentConfigResponse = {
      projects: [
        { id: 'p1', name: 'Alpha' },
        { id: 'p2', name: 'Beta' },
      ],
      events: ['BeforeStepStart'],
      skills: [makeGlobalSkill({ usedBy: [{ projectId: 'p1', projectName: 'Alpha' }], overriddenBy: [] })],
      hooks: [],
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ url, method, body })

        if (method === 'GET' && url.endsWith('/api/agent-config/global')) {
          return Promise.resolve(Response.json(state))
        }

        if (method === 'POST' && url.endsWith('/api/agent-config/gs-1/copy')) {
          return Promise.resolve(
            Response.json({
              copied: [
                { projectId: 'p1', ruleId: 'c1', kind: 'skill', name: 'my-skill', version: 1, hash: 'h1', enabled: false, trusted: false },
                { projectId: 'p2', ruleId: 'c2', kind: 'skill', name: 'my-skill', version: 1, hash: 'h2', enabled: false, trusted: false },
              ],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<GlobalAgentSettings />)

    const skillRow = await screen.findByRole('article', { name: 'my-skill (Global)' })
    fireEvent.click(within(skillRow).getByRole('button', { name: 'Copy to projects…' }))

    const dialog = screen.getByRole('dialog', { name: 'Copy to projects' })
    expect(within(dialog).getByText('Copied items start disabled and untrusted in target projects.')).toBeInTheDocument()

    const copyBtn = within(dialog).getByRole('button', { name: 'Copy' })
    expect(copyBtn).toBeDisabled()

    fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Alpha' }))
    fireEvent.click(within(dialog).getByRole('checkbox', { name: 'Beta' }))
    expect(copyBtn).toBeEnabled()

    fireEvent.click(copyBtn)

    await waitFor(() =>
      expect(calls).toContainEqual({
        url: '/api/agent-config/gs-1/copy',
        method: 'POST',
        body: { targetProjectIds: ['p1', 'p2'] },
      }),
    )

    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Copy to projects' })).not.toBeInTheDocument())
    expect(screen.getByRole('status')).toHaveTextContent('Copied to 2 projects as disabled and untrusted.')
  })

  it('renders cleanly when zero projects exist and closes the Copy dialog on Escape', async () => {
    const emptyProjectsState: GlobalAgentConfigResponse = {
      projects: [],
      events: ['BeforeStepStart'],
      skills: [makeGlobalSkill({ usedBy: [], overriddenBy: [] })],
      hooks: [],
    }

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.endsWith('/api/agent-config/global')) {
          return Promise.resolve(Response.json(emptyProjectsState))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<GlobalAgentSettings />)

    expect(await screen.findByText('0 projects')).toBeInTheDocument()
    expect(screen.getByText(/No projects configured yet/)).toBeInTheDocument()
    expect(screen.getByText('No global hooks configured yet.')).toBeInTheDocument()

    const skillRow = screen.getByRole('article', { name: 'my-skill (Global)' })
    expect(within(skillRow).getByText('Used by 0 projects')).toBeInTheDocument()
    expect(within(skillRow).queryByText(/Overridden in/)).not.toBeInTheDocument()

    fireEvent.click(within(skillRow).getByRole('button', { name: 'Copy to projects…' }))
    const dialog = screen.getByRole('dialog', { name: 'Copy to projects' })
    expect(within(dialog).getByText(/No projects configured yet/)).toBeInTheDocument()
    expect(within(dialog).getByRole('button', { name: 'Copy' })).toBeDisabled()

    fireEvent.keyDown(document, { key: 'Escape' })
    await waitFor(() => expect(screen.queryByRole('dialog', { name: 'Copy to projects' })).not.toBeInTheDocument())
  })
})
