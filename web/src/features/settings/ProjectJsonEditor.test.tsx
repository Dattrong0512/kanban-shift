import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Project } from '../../lib/types'
import { ProjectJsonEditor } from './ProjectJsonEditor'
import { ProjectSettings } from './ProjectSettings'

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
    const writeText = vi.fn(() => Promise.resolve())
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
    await waitFor(() => expect(writeText).toHaveBeenCalledWith(editor.value))
    expect(screen.getByRole('status')).toHaveTextContent('Copied')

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

  it('applies Permissions JSON edits for project rules while preserving built-in and ticket rules', async () => {
    let rules = [
      { id: 'r1', projectId: 'p1', ticketId: null, kind: 'command', pattern: 'npm test', decision: 'allow', source: 'settings', createdAt: 1 },
      { id: 'r-ticket', projectId: 'p1', ticketId: 'T-1', kind: 'tool', pattern: 'WebFetch', decision: 'allow', source: 'approval', createdAt: 2 },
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

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="permissions" />)

    expect(await screen.findByText('npm test')).toBeInTheDocument()
    expect(screen.getByText('Built-in rules are always enforced; JSON edits custom project rules.')).toBeInTheDocument()

    const editor = screen.getByRole('textbox', { name: 'Permissions JSON' }) as HTMLTextAreaElement
    expect(editor.value).toContain('npm test')
    expect(editor.value).not.toContain('WebFetch')

    fireEvent.change(editor, {
      target: {
        value: JSON.stringify({ rules: [{ decision: 'deny', kind: 'command', pattern: 'curl *' }] }, null, 2),
      },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await screen.findByText('curl *')).toBeInTheDocument()
    expect(screen.queryByText('npm test')).not.toBeInTheDocument()
    expect(screen.getByText('WebFetch')).toBeInTheDocument()
    expect(calls.some((c) => c.method === 'DELETE' && c.url.endsWith('/api/projects/p1/permission-rules/r1'))).toBe(true)
    expect(
      calls.some(
        (c) =>
          c.method === 'POST' &&
          c.url.endsWith('/api/projects/p1/permission-rules') &&
          (c.body as { pattern?: string; decision?: string })?.pattern === 'curl *',
      ),
    ).toBe(true)
  })

  it('applies Memory JSON edits (add, edit, verify, archive) and reloads the UI', async () => {
    let entries = [
      { id: 'm1', kind: 'manual', state: 'candidate', revision: 1, body: 'Initial note', sources: '[]' },
      { id: 'm2', kind: 'manual', state: 'verified', revision: 2, body: 'Old convention', sources: '[]' },
    ]
    const actions: { action: string; id?: string; revision?: number; body?: string }[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (url.includes('/embeddings')) {
          return Promise.resolve(Response.json({ provider: 'none', endpoint: '', model: '' }))
        }

        if (method === 'GET' && url.includes('/api/projects/p1/memory')) {
          return Promise.resolve(Response.json(entries))
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/memory')) {
          actions.push(body)

          if (body.action === 'add') {
            entries = [...entries, { id: 'm3', kind: 'manual', state: 'candidate', revision: 1, body: body.body, sources: '[]' }]
          } else if (body.action === 'edit') {
            entries = entries.map((e) => (e.id === body.id ? { ...e, body: body.body, state: 'candidate', revision: e.revision + 1 } : e))
          } else if (body.action === 'verify') {
            entries = entries.map((e) => (e.id === body.id ? { ...e, state: 'verified', revision: e.revision + 1 } : e))
          } else if (body.action === 'archive') {
            entries = entries.map((e) => (e.id === body.id ? { ...e, state: 'archived', revision: e.revision + 1 } : e))
          }

          return Promise.resolve(new Response(null, { status: 204 }))
        }

        return Promise.resolve(Response.json([]))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="memory" />)

    const memoryCard = screen.getByRole('region', { name: 'Memory' })
    expect(await within(memoryCard).findByText('Initial note', { selector: 'p' })).toBeInTheDocument()

    const editor = screen.getByRole('textbox', { name: 'Memory JSON' })
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify(
          {
            entries: [
              { id: 'm1', body: 'Updated note', state: 'verified' },
              { id: 'm2', body: 'Old convention', state: 'archived' },
              { body: 'New verified rule', state: 'verified' },
            ],
          },
          null,
          2,
        ),
      },
    })

    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Apply' }))
    })

    expect(await within(memoryCard).findByText('Updated note', { selector: 'p' })).toBeInTheDocument()
    expect(await within(memoryCard).findByText('New verified rule', { selector: 'p' })).toBeInTheDocument()
    expect(actions).toEqual([
      { action: 'edit', id: 'm1', revision: 1, body: 'Updated note' },
      { action: 'verify', id: 'm1', revision: 2 },
      { action: 'archive', id: 'm2', revision: 2 },
      { action: 'add', revision: 0, body: 'New verified rule' },
      { action: 'verify', id: 'm3', revision: 1 },
    ])
  })

  it('applies Automation JSON edits without touching unchanged rules or auto-trusting new rules', async () => {
    const confirmSpy = vi.spyOn(window, 'confirm').mockReturnValue(false)
    let rules = [
      {
        id: 'a1',
        version: 2,
        hash: 'hash-keep',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: null,
          kind: 'skill',
          name: 'keep_skill',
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
        id: 'a2',
        version: 1,
        hash: 'hash-delete',
        enabled: false,
        trusted: false,
        rule: {
          sourceHash: null,
          kind: 'hook',
          name: 'old_hook',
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

        if (method === 'POST' && url.endsWith('/api/projects/p1/automation/a2')) {
          rules = rules.filter((r) => r.id !== 'a2')
          return Promise.resolve(new Response(null, { status: 204 }))
        }

        if (method === 'PUT' && url.endsWith('/api/projects/p1/automation')) {
          rules = [
            ...rules,
            {
              id: 'a3',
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

    render(<ProjectSettings project={sampleProject} section="automation" />)

    const automationCard = screen.getByRole('region', { name: 'Automation' })
    expect(await within(automationCard).findByText(/keep_skill/)).toBeInTheDocument()
    expect(within(automationCard).getByText(/old_hook/)).toBeInTheDocument()

    const editor = screen.getByRole('textbox', { name: 'Automation JSON' })
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify(
          {
            rules: [
              { kind: 'skill', name: 'keep_skill', body: 'Keep me trusted', step: '*', provider: '*', global: false },
              { kind: 'hook', name: 'new_hook', body: 'dotnet build', event: 'BeforeTesting', blocking: true },
            ],
          },
          null,
          2,
        ),
      },
    })
    fireEvent.click(screen.getByRole('button', { name: 'Apply' }))

    expect(await within(automationCard).findByText(/new_hook/)).toBeInTheDocument()
    expect(within(automationCard).queryByText(/old_hook/)).not.toBeInTheDocument()
    expect(confirmSpy).not.toHaveBeenCalled()

    const putCalls = calls.filter((c) => c.method === 'PUT')
    expect(putCalls).toHaveLength(1)
    expect((putCalls[0]?.body as { name?: string })?.name).toBe('new_hook')
    expect(calls.some((c) => c.method === 'POST' && c.url.endsWith('/a2') && (c.body as { action?: string })?.action === 'delete')).toBe(true)
    expect(calls.some((c) => (c.body as { action?: string })?.action === 'trust')).toBe(false)
  })
})
