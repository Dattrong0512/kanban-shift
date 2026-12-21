import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Project } from '../../lib/types'
import { ProjectJsonEditor } from './ProjectJsonEditor'
import { ProjectSettings } from './ProjectSettings'
import { resetManifestSchemaCache } from './agent/manifestSchema'

const sampleProject: Project = {
  id: 'p1',
  name: 'shop-api',
  repoPath: 'C:\\src\\shop-api',
  currentBranch: 'main',
  inSyncedFolder: false,
  createdAt: 1,
  lastOpenedAt: 2,
}

afterEach(() => {
  resetManifestSchemaCache()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('ProjectJsonEditor', () => {
  it('renders pretty-printed JSON with Synced status and live-syncs unless dirty', () => {
    const onApply = vi.fn(() => Promise.resolve())
    const { rerender } = render(
      <ProjectJsonEditor
        title="Verification JSON"
        description="Edit JSON directly and apply to update this project."
        value={{ commands: [{ name: 'Test', command: 'npm test' }] }}
        onApply={onApply}
      />,
    )

    const editor = screen.getByRole('textbox', { name: 'Verification JSON' }) as HTMLTextAreaElement
    expect(editor).toHaveClass('font-mono')
    expect(editor.value).toBe(JSON.stringify({ commands: [{ name: 'Test', command: 'npm test' }] }, null, 2))
    expect(screen.getByText('Synced')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Reset' })).toBeDisabled()

    rerender(
      <ProjectJsonEditor
        title="Verification JSON"
        description="Edit JSON directly and apply to update this project."
        value={{ commands: [{ name: 'Lint', command: 'npm run lint' }] }}
        onApply={onApply}
      />,
    )

    expect(editor.value).toBe(JSON.stringify({ commands: [{ name: 'Lint', command: 'npm run lint' }] }, null, 2))

    fireEvent.change(editor, { target: { value: '{"commands":[{"name":"Custom","command":"npm test"}]}' } })
    expect(screen.getByText('Unsaved changes')).toBeInTheDocument()

    rerender(
      <ProjectJsonEditor
        title="Verification JSON"
        description="Edit JSON directly and apply to update this project."
        value={{ commands: [{ name: 'Server update', command: 'npm run build' }] }}
        onApply={onApply}
      />,
    )

    expect(editor.value).toBe('{"commands":[{"name":"Custom","command":"npm test"}]}')
  })

  it('shows Invalid JSON alert on syntax or schema error and disables Apply', () => {
    const onApply = vi.fn(() => Promise.resolve())
    render(
      <ProjectJsonEditor
        title="Permissions JSON"
        description="Edit JSON directly and apply to update this project."
        value={{ rules: [] }}
        validate={(parsed) => {
          const obj = parsed as { rules?: unknown }
          return Array.isArray(obj.rules) ? null : '"rules" must be an array.'
        }}
        onApply={onApply}
      />,
    )

    const editor = screen.getByRole('textbox', { name: 'Permissions JSON' })
    fireEvent.change(editor, { target: { value: '{ bad json' } })

    expect(screen.getByText('Invalid JSON')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Format' })).toBeDisabled()

    fireEvent.change(editor, { target: { value: '{"rules": "not-an-array"}' } })
    expect(screen.getByText('Invalid JSON')).toBeInTheDocument()
    expect(screen.getByRole('alert')).toHaveTextContent('"rules" must be an array.')
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()
  })

  it('formats, resets, copies, applies valid JSON, and surfaces apply errors', async () => {
    const writeText = vi.fn(() => new Promise<void>((resolve) => setTimeout(resolve, 0)))
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })

    const onApply = vi
      .fn<(parsed: unknown) => Promise<void>>()
      .mockRejectedValueOnce(new Error('Server rejected payload'))
      .mockResolvedValueOnce(undefined)

    render(
      <ProjectJsonEditor
        title="Memory JSON"
        description="Edit JSON directly and apply to update this project."
        value={{ entries: [] }}
        onApply={onApply}
      />,
    )

    const editor = screen.getByRole('textbox', { name: 'Memory JSON' }) as HTMLTextAreaElement
    fireEvent.change(editor, { target: { value: '{"entries":[{"body":"Use SQLite","state":"candidate"}]}' } })

    expect(screen.getByText('Unsaved changes')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Apply' })).toBeEnabled()

    fireEvent.click(screen.getByRole('button', { name: 'Format' }))
    expect(editor.value).toBe(JSON.stringify({ entries: [{ body: 'Use SQLite', state: 'candidate' }] }, null, 2))

    fireEvent.click(screen.getByRole('button', { name: 'Copy JSON' }))
    await waitFor(() => {
      expect(writeText).toHaveBeenCalledWith(editor.value)
      expect(screen.getByRole('status')).toHaveTextContent('Copied')
    })

    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('Server rejected payload')
    expect(editor.value).toContain('Use SQLite')

    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))
    await waitFor(() => expect(onApply).toHaveBeenCalledTimes(2))
    expect(onApply).toHaveBeenLastCalledWith({ entries: [{ body: 'Use SQLite', state: 'candidate' }] })
    expect(await screen.findByRole('status')).toHaveTextContent('Applied')

    fireEvent.change(editor, { target: { value: '{"entries":[{"body":"Discard me","state":"candidate"}]}' } })
    expect(screen.getByText('Unsaved changes')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Reset' }))
    expect(editor.value).toBe(JSON.stringify({ entries: [] }, null, 2))
    expect(screen.getByText('Synced')).toBeInTheDocument()
  })
})

describe('Project settings JSON editor integrations', () => {
  it('applies Verification JSON edits via verification endpoints and updates the UI', async () => {
    let commands = [
      { id: 'v1', name: 'Unit tests', command: 'npm test', cwd: '', timeoutSeconds: 600, required: true, source: 'detected', status: 'proposed' },
      { id: 'v2', name: 'Old check', command: 'npm run old', cwd: '', timeoutSeconds: 600, required: false, source: 'user', status: 'approved' },
    ]
    const calls: { method: string; url: string; body?: unknown }[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ method, url, body })

        if (method === 'GET' && url.endsWith('/api/projects/p1/verification')) {
          return Promise.resolve(Response.json({ commands, configHash: 'h1' }))
        }

        if (method === 'DELETE' && url.endsWith('/api/verification-commands/v2')) {
          commands = commands.filter((c) => c.id !== 'v2')
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'POST' && url.endsWith('/api/verification-commands/v1/approve')) {
          commands = commands.map((c) => (c.id === 'v1' ? { ...c, status: 'approved' } : c))
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/verification')) {
          const added = {
            id: 'v3',
            name: body.name,
            command: body.command,
            cwd: body.cwd ?? '',
            timeoutSeconds: body.timeoutSeconds ?? 600,
            required: body.required ?? true,
            source: 'user',
            status: 'approved',
          }
          commands = [...commands, added]
          return Promise.resolve(Response.json(added))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="verification" />)

    expect(await screen.findByText('Old check')).toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: 'Verification JSON' })).not.toBeInTheDocument()

    const toggleButton = screen.getByRole('button', { name: 'Edit JSON' })
    expect(toggleButton).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(toggleButton)
    expect(screen.getByRole('button', { name: 'Hide JSON' })).toHaveAttribute('aria-expanded', 'true')
    fireEvent.click(screen.getByRole('button', { name: 'Hide JSON' }))
    expect(screen.queryByRole('textbox', { name: 'Verification JSON' })).not.toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const editor = screen.getByRole('textbox', { name: 'Verification JSON' })
    const nextJson = JSON.stringify(
      {
        commands: [
          { name: 'Unit tests', command: 'npm test', cwd: null, timeoutSeconds: 600, required: true, approved: true },
          { name: 'Lint', command: 'npm run lint', cwd: 'web', timeoutSeconds: 120, required: true, approved: true },
        ],
      },
      null,
      2,
    )

    fireEvent.change(editor, { target: { value: nextJson } })
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await screen.findByText('Lint')).toBeInTheDocument()
    expect(screen.queryByText('Old check')).not.toBeInTheDocument()
    expect(calls.some((c) => c.method === 'DELETE' && c.url.endsWith('/api/verification-commands/v2'))).toBe(true)
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/api/verification-commands/v1/approve'))).toBe(true)
    expect(
      calls.some(
        (c) =>
          c.method === 'POST' &&
          c.url.endsWith('/api/projects/p1/verification') &&
          (c.body as { command?: string })?.command === 'npm run lint',
      ),
    ).toBe(true)
  })

  it('applies Tools & permissions JSON edits for project rules and MCP tools while preserving built-ins, ticket rules, skills, hooks, and MCP trust', async () => {
    let rules = [
      { id: 'r1', projectId: 'p1', ticketId: null, kind: 'command', pattern: 'npm test', decision: 'allow', source: 'settings', createdAt: 1 },
      { id: 'r-ticket', projectId: 'p1', ticketId: 'T-1', kind: 'tool', pattern: 'WebFetch', decision: 'allow', source: 'approval', createdAt: 2 },
    ]
    let automationRules = [
      {
        id: 'm-keep',
        version: 1,
        hash: 'hash-mcp-keep',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'mcp',
          name: 'get_status',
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
        id: 's-other',
        version: 1,
        hash: 'hash-skill',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'my-skill',
          body: 'Keep skill intact',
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
    const calls: { method: string; url: string; body?: unknown }[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ method, url, body })

        if (method === 'GET' && url.endsWith('/api/projects/p1/permission-rules')) {
          return Promise.resolve(
            Response.json({
              builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only'] },
              rules,
            }),
          )
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/approval-modes')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              fullAccessConfirmed: false,
              fullAccessConfirmedAt: null,
              providers: [],
            }),
          )
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: automationRules, runs: [] }))
        }

        if (method === 'DELETE' && url.endsWith('/api/projects/p1/permission-rules/r1')) {
          rules = rules.filter((r) => r.id !== 'r1')
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/permission-rules')) {
          const created = {
            id: 'r2',
            projectId: 'p1',
            ticketId: null,
            kind: body.kind,
            pattern: body.pattern,
            decision: body.decision,
            source: 'settings',
            createdAt: 3,
          }
          rules = [...rules, created]
          return Promise.resolve(Response.json(created))
        }

        if (method === 'PUT' && url.endsWith('/api/projects/p1/automation')) {
          automationRules = [
            ...automationRules,
            {
              id: 'm-new',
              version: 1,
              hash: 'hash-mcp-new',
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

    render(<ProjectSettings project={sampleProject} section="permissions" />)

    expect(await screen.findByText('npm test')).toBeInTheDocument()
    expect(await screen.findByText('get_status')).toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: 'Tools & permissions JSON' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    expect(screen.getByText(/Built-in D15 rules are always enforced/)).toBeInTheDocument()

    const editor = screen.getByRole('textbox', { name: 'Tools & permissions JSON' }) as HTMLTextAreaElement
    expect(editor.value).toContain('npm test')
    expect(editor.value).toContain('get_status')
    expect(editor.value).not.toContain('WebFetch')
    expect(editor.value).not.toContain('my-skill')

    fireEvent.change(editor, {
      target: {
        value: JSON.stringify(
          {
            rules: [{ decision: 'deny', kind: 'command', pattern: 'curl *' }],
            mcpTools: [
              { name: 'get_status', body: 'https://127.0.0.1:8080/mcp' },
              { name: 'list_releases', body: 'https://127.0.0.1:9090/mcp' },
            ],
          },
          null,
          2,
        ),
      },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await screen.findByText('curl *')).toBeInTheDocument()
    expect(await screen.findByText('list_releases')).toBeInTheDocument()
    expect(screen.queryByText('npm test')).not.toBeInTheDocument()
    expect(screen.getByText('WebFetch')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'DELETE' && c.url.endsWith('/api/projects/p1/permission-rules/r1'))).toBe(true)
    expect(
      calls.some(
        (c) =>
          c.method === 'POST' &&
          c.url.endsWith('/api/projects/p1/permission-rules') &&
          (c.body as { pattern?: string })?.pattern === 'curl *',
      ),
    ).toBe(true)
    const putCalls = calls.filter((c) => c.method === 'PUT' && c.url.endsWith('/api/projects/p1/automation'))
    expect(putCalls).toHaveLength(1)
    expect((putCalls[0]?.body as { kind?: string; name?: string })?.kind).toBe('mcp')
    expect((putCalls[0]?.body as { kind?: string; name?: string })?.name).toBe('list_releases')
    expect(calls.some((c) => c.url.includes('/s-other'))).toBe(false)
    expect(calls.some((c) => (c.body as { action?: string })?.action === 'trust')).toBe(false)
  })

  it('keeps Settings -> AI agent -> Memory focused on configuration without duplicating the memory list', async () => {
    let indexing = { enabled: true, conversationCount: 2, turnCount: 14 }
    const calls: { method: string; url: string; body?: unknown }[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ method, url, body })

        if (url.includes('/embeddings')) {
          return Promise.resolve(Response.json({ provider: 'none', endpoint: '', model: '' }))
        }

        if (method === 'GET' && url.includes('/memory/conversation-indexing')) {
          return Promise.resolve(Response.json(indexing))
        }

        if (method === 'PUT' && url.includes('/memory/conversation-indexing')) {
          indexing = { ...indexing, enabled: Boolean(body?.enabled) }
          return Promise.resolve(Response.json(indexing))
        }

        if (method === 'DELETE' && url.endsWith('/api/projects/p1/conversations')) {
          indexing = { ...indexing, conversationCount: 0, turnCount: 0 }
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="memory" />)

    const memoryCard = screen.getByRole('region', { name: 'Memory' })
    expect(within(memoryCard).queryByRole('textbox', { name: 'Memory JSON' })).not.toBeInTheDocument()
    expect(await within(memoryCard).findByText(/2 conversations · 14 turns indexed/)).toBeInTheDocument()

    const toggle = within(memoryCard).getByRole('switch', { name: 'Index agent conversations' })
    expect(toggle).toHaveAttribute('aria-checked', 'true')
    fireEvent.click(toggle)
    await waitFor(() => expect(toggle).toHaveAttribute('aria-checked', 'false'))

    fireEvent.click(within(memoryCard).getByRole('button', { name: 'Clear conversation index' }))
    fireEvent.click(within(memoryCard).getByRole('button', { name: 'Confirm clear' }))
    expect(await within(memoryCard).findByText(/0 conversations · 0 turns indexed/)).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'DELETE' && c.url.endsWith('/api/projects/p1/conversations'))).toBe(true)
  })

  it('applies Skills JSON edits while preserving hooks, MCP tools, and existing trust state', async () => {
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false)
    let rules = [
      {
        id: 's1',
        version: 2,
        hash: 'hash-keep',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'keep-skill',
          body: 'Keep me trusted',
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
        id: 's2',
        version: 1,
        hash: 'hash-delete-skill',
        enabled: false,
        trusted: false,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'old-skill',
          body: 'Remove me',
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
        id: 'h1',
        version: 1,
        hash: 'hash-hook',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'hook',
          name: 'untouched-hook',
          body: 'git status --short',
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
    const calls: { method: string; url: string; body?: unknown }[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ method, url, body })

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules, runs: [] }))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/automation/s2')) {
          rules = rules.filter((r) => r.id !== 's2')
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'PUT' && url.endsWith('/api/projects/p1/automation')) {
          rules = [
            ...rules,
            {
              id: 's3',
              version: 1,
              hash: 'hash-new-skill',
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

    const skillsCard = screen.getByRole('region', { name: 'Skills' })
    expect(await within(skillsCard).findByText('keep-skill')).toBeInTheDocument()
    expect(within(skillsCard).getByText('old-skill')).toBeInTheDocument()
    expect(within(skillsCard).queryByText('untouched-hook')).not.toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: 'Skills JSON' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const editor = screen.getByRole('textbox', { name: 'Skills JSON' })
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify(
          {
            skills: [
              { name: 'keep-skill', body: 'Keep me trusted', step: '*', provider: '*', global: false },
              { name: 'new-skill', body: 'Follow warm paper rules', step: 'implement', provider: 'claudeCode', global: false },
            ],
          },
          null,
          2,
        ),
      },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await within(skillsCard).findByText('new-skill')).toBeInTheDocument()
    expect(within(skillsCard).queryByText('old-skill')).not.toBeInTheDocument()
    expect(confirmSpy).not.toHaveBeenCalled()

    const putCalls = calls.filter((c) => c.method === 'PUT')
    expect(putCalls).toHaveLength(1)
    expect((putCalls[0]?.body as { kind?: string; name?: string })?.kind).toBe('skill')
    expect((putCalls[0]?.body as { kind?: string; name?: string })?.name).toBe('new-skill')
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/s2') && (c.body as { action?: string })?.action === 'delete')).toBe(true)
    expect(calls.some((c) => c.url.endsWith('/h1'))).toBe(false)
    expect(calls.some((c) => (c.body as { action?: string })?.action === 'trust')).toBe(false)
  })

  it('applies Hooks JSON edits while preserving skills, MCP tools, and existing trust state', async () => {
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false)
    let rules = [
      {
        id: 's1',
        version: 2,
        hash: 'hash-skill',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'untouched-skill',
          body: 'Keep skill intact',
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
        id: 'h1',
        version: 1,
        hash: 'hash-delete-hook',
        enabled: false,
        trusted: false,
        rule: {
          sourceHash: null,
          kind: 'hook',
          name: 'old-hook',
          body: 'git status --short',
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
    const calls: { method: string; url: string; body?: unknown }[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined
        calls.push({ method, url, body })

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart', 'BeforeTesting'], suggestions: [], rules, runs: [] }))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/automation/h1')) {
          rules = rules.filter((r) => r.id !== 'h1')
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'PUT' && url.endsWith('/api/projects/p1/automation')) {
          rules = [
            ...rules,
            {
              id: 'h2',
              version: 1,
              hash: 'hash-new-hook',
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

    render(<ProjectSettings project={sampleProject} section="hooks" />)

    const hooksCard = screen.getByRole('region', { name: 'Hooks' })
    expect(await within(hooksCard).findByText('old-hook')).toBeInTheDocument()
    expect(within(hooksCard).queryByText('untouched-skill')).not.toBeInTheDocument()
    expect(screen.queryByRole('textbox', { name: 'Hooks JSON' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const editor = screen.getByRole('textbox', { name: 'Hooks JSON' })
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify(
          {
            hooks: [{ name: 'new-hook', body: 'dotnet build', event: 'BeforeTesting', blocking: true }],
          },
          null,
          2,
        ),
      },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await within(hooksCard).findByText('new-hook')).toBeInTheDocument()
    expect(within(hooksCard).queryByText('old-hook')).not.toBeInTheDocument()
    expect(confirmSpy).not.toHaveBeenCalled()

    const putCalls = calls.filter((c) => c.method === 'PUT')
    expect(putCalls).toHaveLength(1)
    expect((putCalls[0]?.body as { kind?: string; name?: string })?.kind).toBe('hook')
    expect((putCalls[0]?.body as { kind?: string; name?: string })?.name).toBe('new-hook')
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/h1') && (c.body as { action?: string })?.action === 'delete')).toBe(true)
    expect(calls.some((c) => c.url.endsWith('/s1'))).toBe(false)
    expect(calls.some((c) => (c.body as { action?: string })?.action === 'trust')).toBe(false)
  })

  it('keeps inherited global skills untouched in project Skills JSON and rejects global: true edits', async () => {
    const rules = [
      {
        id: 's-global',
        version: 1,
        hash: 'hash-global',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'shared-skill',
          body: 'Inherited global instructions',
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
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules, runs: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="skills" />)

    expect(await screen.findByRole('article', { name: 'shared-skill (Global)' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const editor = screen.getByRole('textbox', { name: 'Skills JSON' }) as HTMLTextAreaElement
    expect(editor.value).toBe(JSON.stringify({ skills: [] }, null, 2))

    fireEvent.change(editor, {
      target: {
        value: JSON.stringify(
          {
            skills: [{ name: 'bad-global', body: 'Should be rejected', global: true }],
          },
          null,
          2,
        ),
      },
    })

    expect(screen.getByRole('alert')).toHaveTextContent('Settings -> Global defaults')
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()
  })
})
