import { readFileSync } from 'node:fs'
import path from 'node:path'
import { fileURLToPath } from 'node:url'
import { fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import type { Project } from '../../lib/types'
import { ProjectJsonEditor } from './ProjectJsonEditor'
import { ProjectSettings } from './ProjectSettings'
import {
  resetManifestSchemaCache,
  validateAgainstSchemaDef,
  type JsonSchemaDocument,
} from './agent/manifestSchema'

const __dirname = path.dirname(fileURLToPath(import.meta.url))
const realSchemaPath = path.resolve(__dirname, '../../../../docs/schema/kanbanshift.schema.json')
const realSchema = JSON.parse(readFileSync(realSchemaPath, 'utf8')) as JsonSchemaDocument

const sampleProject: Project = {
  id: 'p1',
  name: 'abc-service',
  repoPath: 'C:\\src\\abc-service',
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

describe('From repository suggestions across AI agent tabs', () => {
  it('lists skill suggestions, shows content and diff on Review, trusts valid items, and disables Trust for invalid or matching items', async () => {
    const calls: { method: string; url: string; body?: unknown }[] = []
    let skillTrusted = false
    let rules = [
      {
        id: 's-existing',
        version: 1,
        hash: 'h-existing',
        enabled: true,
        trusted: true,
        rule: {
          sourceHash: 'hash-old',
          kind: 'skill',
          name: 'my-skill',
          body: '---\ndescription: Old description\nsteps: "*"\nproviders: "*"\n---\nOld rule body.\n',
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
        calls.push({ method, url, body })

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
                  sourceHash: 'hash-new-skill',
                  content: {
                    name: 'my-skill',
                    description: 'Check error handling in ABC services.',
                    steps: ['implement'],
                    providers: ['*'],
                    body: 'Updated rule body.',
                    rawMarkdown: '---\ndescription: Check error handling in ABC services.\nsteps:\n  - implement\nproviders: "*"\n---\nUpdated rule body.\n',
                  },
                  currentContent: {
                    name: 'my-skill',
                    description: 'Old description',
                    steps: ['*'],
                    providers: ['*'],
                    body: 'Old rule body.',
                    rawMarkdown: '---\ndescription: Old description\nsteps: "*"\nproviders: "*"\n---\nOld rule body.\n',
                  },
                  status: skillTrusted ? 'matching' : 'changed',
                  validationError: null,
                },
                {
                  category: 'skills',
                  name: 'broken-skill',
                  sourcePath: '.kanbanshift/skills/broken-skill.md',
                  sourceHash: 'hash-broken',
                  content: null,
                  currentContent: null,
                  status: 'new',
                  validationError: 'Unknown workflow step "deploy" in frontmatter.',
                },
              ],
              hooks: [],
              mcp: [],
              verification: [],
              permissions: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/suggestions/trust')) {
          skillTrusted = true
          rules = [
            ...rules,
            {
              id: 's-reloaded',
              version: 2,
              hash: 'h-reloaded',
              enabled: true,
              trusted: true,
              rule: {
                sourceHash: 'hash-new-skill',
                kind: 'skill',
                name: 'reloaded-after-trust',
                body: 'Updated rule body.',
                event: 'BeforeStepStart',
                step: 'implement',
                provider: '*',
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
              sourceHash: 'hash-new-skill',
              trusted: true,
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="skills" />)

    const fromRepo = await screen.findByRole('region', { name: 'From repository' })
    const changedItem = within(fromRepo).getByRole('article', { name: 'my-skill (.kanbanshift/skills/my-skill.md)' })
    expect(within(changedItem).getByText('Changed')).toBeInTheDocument()
    expect(within(changedItem).getByText('.kanbanshift/skills/my-skill.md')).toBeInTheDocument()

    // Invalid suggestion shows Invalid chip + validationError and disables Trust and enable.
    const invalidItem = within(fromRepo).getByRole('article', { name: 'broken-skill (.kanbanshift/skills/broken-skill.md)' })
    expect(within(invalidItem).getByText('Invalid')).toBeInTheDocument()
    expect(within(invalidItem).getByRole('alert')).toHaveTextContent('Unknown workflow step "deploy" in frontmatter.')
    fireEvent.click(within(invalidItem).getByRole('button', { name: 'Review' }))
    expect(within(invalidItem).getByRole('button', { name: 'Trust and enable' })).toBeDisabled()

    // Expand changed skill -> shows both diff and proposed manifest, then trusts and reloads active skills.
    const reviewBtn = within(changedItem).getByRole('button', { name: 'Review' })
    expect(reviewBtn).toHaveAttribute('aria-expanded', 'false')
    fireEvent.click(reviewBtn)
    expect(reviewBtn).toHaveAttribute('aria-expanded', 'true')

    const diffPre = within(changedItem).getByLabelText('Diff for my-skill')
    expect(diffPre.querySelectorAll('[data-diff-kind="del"]').length).toBeGreaterThan(0)
    expect(diffPre.querySelectorAll('[data-diff-kind="add"]').length).toBeGreaterThan(0)
    expect(diffPre).toHaveTextContent('Old rule body.')
    expect(diffPre).toHaveTextContent('Updated rule body.')
    expect(within(changedItem).getByLabelText('Proposed manifest for my-skill')).toHaveTextContent('Check error handling in ABC services.')

    fireEvent.click(within(changedItem).getByRole('button', { name: 'Trust and enable' }))

    await waitFor(() =>
      expect(calls).toContainEqual({
        method: 'POST',
        url: '/api/projects/p1/agent-config/suggestions/trust',
        body: { category: 'skills', name: 'my-skill', sourceHash: 'hash-new-skill' },
      }),
    )

    expect(await screen.findByText('reloaded-after-trust')).toBeInTheDocument()
    expect(await within(changedItem).findByRole('button', { name: 'Trusted' })).toBeDisabled()
  })

  it('handles 409 source_changed on Hooks tab by alerting and refreshing suggestions', async () => {
    let suggestionFetchCount = 0

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: [], runs: [] }))
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/agent-config/suggestions')) {
          suggestionFetchCount += 1
          const latest = suggestionFetchCount > 1
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              manifestRoot: '.kanbanshift',
              skills: [],
              hooks: [
                {
                  category: 'hooks',
                  name: 'preflight',
                  sourcePath: '.kanbanshift/hooks.json',
                  sourceHash: latest ? 'hash-v2' : 'hash-v1',
                  content: {
                    name: 'preflight',
                    event: 'BeforeStepStart',
                    step: '*',
                    command: latest ? 'git status --branch' : 'git status --short',
                    script: false,
                    scriptPath: null,
                    timeout: 60,
                    order: 10,
                    blocking: false,
                    repoRoot: false,
                  },
                  currentContent: null,
                  status: 'new',
                  validationError: null,
                },
              ],
              mcp: [],
              verification: [],
              permissions: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/suggestions/trust')) {
          return Promise.resolve(
            Response.json(
              {
                error: 'The repository manifest changed while you were reviewing it. Refresh and review the latest version before trusting.',
                code: 'source_changed',
              },
              { status: 409 },
            ),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="hooks" />)

    const fromRepo = await screen.findByRole('region', { name: 'From repository' })
    const item = within(fromRepo).getByRole('article', { name: 'preflight (.kanbanshift/hooks.json)' })
    fireEvent.click(within(item).getByRole('button', { name: 'Review' }))
    expect(within(item).getByLabelText('Proposed manifest for preflight')).toHaveTextContent('git status --short')

    fireEvent.click(within(item).getByRole('button', { name: 'Trust and enable' }))

    expect(await within(fromRepo).findByRole('alert')).toHaveTextContent(/manifest changed/i)
    await waitFor(() =>
      expect(within(item).getByLabelText('Proposed manifest for preflight')).toHaveTextContent('git status --branch'),
    )
    expect(suggestionFetchCount).toBeGreaterThanOrEqual(2)
  })

  it('shows both MCP and permission suggestions on Tools & permissions tab and reloads active items on trust', async () => {
    const trustCalls: unknown[] = []
    let automationRules: unknown[] = []
    let permissionRules: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (method === 'GET' && url.endsWith('/api/projects/p1/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, fullAccessConfirmedAt: null, providers: [] }))
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: automationRules, runs: [] }))
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/permission-rules')) {
          return Promise.resolve(
            Response.json({
              builtIn: { alwaysDenied: ['git push'], alwaysAllowed: ['read-only'] },
              rules: permissionRules,
            }),
          )
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/agent-config/suggestions')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              manifestRoot: '.kanbanshift',
              skills: [],
              hooks: [],
              mcp: [
                {
                  category: 'mcp',
                  name: 'getOrders',
                  sourcePath: '.kanbanshift/mcp.json',
                  sourceHash: 'hash-mcp-1',
                  content: {
                    name: 'getOrders',
                    description: 'Read order summaries for ABC.',
                    definition: { endpoint: 'https://example.invalid/mcp', timeout: 60 },
                  },
                  currentContent: null,
                  status: 'new',
                  validationError: null,
                },
              ],
              verification: [],
              permissions: [
                {
                  category: 'permissions',
                  name: 'allow:command:npm run lint',
                  sourcePath: '.kanbanshift/permissions.json',
                  sourceHash: 'hash-perm-1',
                  content: { decision: 'allow', kind: 'command', pattern: 'npm run lint' },
                  currentContent: null,
                  status: 'new',
                  validationError: null,
                },
              ],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/suggestions/trust')) {
          trustCalls.push(body)

          if (body.category === 'mcp') {
            automationRules = [
              {
                id: 'm1',
                version: 1,
                hash: 'h-m1',
                enabled: true,
                trusted: true,
                rule: {
                  sourceHash: 'hash-mcp-1',
                  kind: 'mcp',
                  name: 'getOrders',
                  body: 'https://example.invalid/mcp',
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
          } else if (body.category === 'permissions') {
            permissionRules = [
              {
                id: 'perm-1',
                projectId: 'p1',
                ticketId: null,
                kind: 'command',
                pattern: 'npm run lint',
                decision: 'allow',
                source: 'repo',
                createdAt: 1,
              },
            ]
          }

          return Promise.resolve(
            Response.json({
              category: body.category,
              name: body.name,
              sourcePath: body.category === 'mcp' ? '.kanbanshift/mcp.json' : '.kanbanshift/permissions.json',
              sourceHash: body.sourceHash,
              trusted: true,
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="tools" />)

    const fromRepo = await screen.findByRole('region', { name: 'From repository' })
    const mcpItem = within(fromRepo).getByRole('article', { name: 'getOrders (.kanbanshift/mcp.json)' })
    const permItem = within(fromRepo).getByRole('article', { name: 'allow:command:npm run lint (.kanbanshift/permissions.json)' })
    expect(within(mcpItem).getByText('MCP tool')).toBeInTheDocument()
    expect(within(permItem).getByText('Permission rule')).toBeInTheDocument()

    fireEvent.click(within(mcpItem).getByRole('button', { name: 'Review' }))
    fireEvent.click(within(mcpItem).getByRole('button', { name: 'Trust and enable' }))
    expect(await screen.findByRole('article', { name: 'getOrders (Repository)' })).toBeInTheDocument()

    fireEvent.click(within(permItem).getByRole('button', { name: 'Review' }))
    fireEvent.click(within(permItem).getByRole('button', { name: 'Trust and enable' }))
    expect(await screen.findByText('npm run lint')).toBeInTheDocument()

    expect(trustCalls).toEqual([
      { category: 'mcp', name: 'getOrders', sourceHash: 'hash-mcp-1' },
      { category: 'permissions', name: 'allow:command:npm run lint', sourceHash: 'hash-perm-1' },
    ])
  })

  it('shows verification suggestions on Verification tab, trusts a command, and reloads the active list', async () => {
    let commands: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()

        if (method === 'GET' && url.endsWith('/api/projects/p1/verification')) {
          return Promise.resolve(Response.json({ commands }))
        }

        if (method === 'GET' && url.endsWith('/api/projects/p1/agent-config/suggestions')) {
          return Promise.resolve(
            Response.json({
              projectId: 'p1',
              manifestRoot: '.kanbanshift',
              skills: [],
              hooks: [],
              mcp: [],
              verification: [
                {
                  category: 'verification',
                  name: 'Unit tests',
                  sourcePath: '.kanbanshift/verification.json',
                  sourceHash: 'hash-ver-1',
                  content: { name: 'Unit tests', command: 'npm test', cwd: '', timeoutSeconds: 600, required: true },
                  currentContent: null,
                  status: 'new',
                  validationError: null,
                },
              ],
              permissions: [],
            }),
          )
        }

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/suggestions/trust')) {
          commands = [
            {
              id: 'v-1',
              name: 'Unit tests',
              command: 'npm test',
              cwd: '',
              timeoutSeconds: 600,
              required: true,
              source: 'repo',
              status: 'approved',
            },
          ]
          return Promise.resolve(
            Response.json({
              category: 'verification',
              name: 'Unit tests',
              sourcePath: '.kanbanshift/verification.json',
              sourceHash: 'hash-ver-1',
              trusted: true,
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="verification" />)

    const fromRepo = await screen.findByRole('region', { name: 'From repository' })
    const verItem = within(fromRepo).getByRole('article', { name: 'Unit tests (.kanbanshift/verification.json)' })
    fireEvent.click(within(verItem).getByRole('button', { name: 'Review' }))
    fireEvent.click(within(verItem).getByRole('button', { name: 'Trust and enable' }))

    const activeList = await screen.findByRole('list', { name: 'Verification commands' })
    expect(within(activeList).getByText('Unit tests')).toBeInTheDocument()
    expect(within(activeList).getByText('npm test')).toBeInTheDocument()
  })
})

describe('Export to repository header button and diff dialog', () => {
  it('previews via dryRun first, requires overwrite confirmation on conflicts, writes files without committing, and restores focus on Esc', async () => {
    const exportCalls: unknown[] = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/export')) {
          exportCalls.push(body)

          const files = [
            {
              path: '.kanbanshift/skills/my-skill.md',
              status: 'create',
              currentContent: null,
              proposedContent: '---\ndescription: Follow ABC conventions.\n---\nCheck edge cases.\n',
            },
            {
              path: '.kanbanshift/verification.json',
              status: 'changed',
              currentContent: '{\n  "commands": [\n    {\n      "name": "Old",\n      "command": "npm test"\n    }\n  ]\n}\n',
              proposedContent: '{\n  "commands": [\n    {\n      "name": "Unit tests",\n      "command": "npm test"\n    }\n  ]\n}\n',
            },
            {
              path: '.kanbanshift/permissions.json',
              status: 'unchanged',
              currentContent: '{\n  "rules": []\n}\n',
              proposedContent: '{\n  "rules": []\n}\n',
            },
          ]

          if (body.dryRun) {
            return Promise.resolve(
              Response.json({
                written: [],
                conflicts: ['.kanbanshift/verification.json'],
                files,
              }),
            )
          }

          return Promise.resolve(
            Response.json({
              written: ['.kanbanshift/skills/my-skill.md', '.kanbanshift/verification.json'],
              conflicts: [],
              files,
            }),
          )
        }

        if (url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: [], suggestions: [], rules: [], runs: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="skills" />)

    const trigger = screen.getByRole('button', { name: 'Export to repository' })
    trigger.focus()
    fireEvent.click(trigger)

    const dialog = await screen.findByRole('dialog', { name: 'Export to repository' })
    expect(dialog).toHaveAttribute('aria-modal', 'true')
    expect(within(dialog).getByText('Files are written to your repository root without committing to Git.')).toBeInTheDocument()

    // Dry run ran immediately on open.
    await waitFor(() => expect(exportCalls).toEqual([{ dryRun: true, overwrite: false }]))

    expect(await within(dialog).findByText('.kanbanshift/skills/my-skill.md')).toBeInTheDocument()
    expect(within(dialog).getByText('.kanbanshift/verification.json')).toBeInTheDocument()
    expect(within(dialog).getByText('Create')).toBeInTheDocument()
    expect(within(dialog).getByText('Changed')).toBeInTheDocument()
    expect(within(dialog).getByText('Unchanged')).toBeInTheDocument()

    // Diff preview is shown for changed file.
    const diffPre = within(dialog).getByLabelText('Diff for .kanbanshift/verification.json')
    expect(diffPre.querySelectorAll('[data-diff-kind="del"]').length).toBeGreaterThan(0)
    expect(diffPre.querySelectorAll('[data-diff-kind="add"]').length).toBeGreaterThan(0)

    // Write files is disabled until overwrite confirmation is checked.
    const writeBtn = within(dialog).getByRole('button', { name: 'Write files' })
    expect(writeBtn).toBeDisabled()

    const overwriteCheckbox = within(dialog).getByRole('checkbox', { name: /Overwrite 1 changed file/i })
    fireEvent.click(overwriteCheckbox)
    expect(writeBtn).toBeEnabled()

    fireEvent.click(writeBtn)

    await waitFor(() =>
      expect(exportCalls).toEqual([
        { dryRun: true, overwrite: false },
        { dryRun: false, overwrite: true },
      ]),
    )

    const statusBox = await within(dialog).findByRole('status')
    expect(statusBox).toHaveTextContent('.kanbanshift/skills/my-skill.md')
    expect(statusBox).toHaveTextContent('.kanbanshift/verification.json')
    expect(within(dialog).queryByRole('button', { name: /commit/i })).not.toBeInTheDocument()

    // Pressing Escape closes the dialog and restores focus to the trigger button.
    fireEvent.keyDown(document, { key: 'Escape' })
    await waitFor(() => {
      expect(screen.queryByRole('dialog')).not.toBeInTheDocument()
      expect(trigger).toHaveFocus()
    })
  })

  it('writes create-only files with overwrite=false and disables Write files when nothing needs writing', async () => {
    const exportCalls: unknown[] = []
    let mode: 'create-only' | 'unchanged-only' = 'create-only'

    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request, init?: RequestInit) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url
        const method = (init?.method ?? 'GET').toUpperCase()
        const body = init?.body ? JSON.parse(String(init.body)) : undefined

        if (method === 'POST' && url.endsWith('/api/projects/p1/agent-config/export')) {
          exportCalls.push(body)

          if (mode === 'unchanged-only') {
            return Promise.resolve(
              Response.json({
                written: [],
                conflicts: [],
                files: [
                  {
                    path: '.kanbanshift/hooks.json',
                    status: 'unchanged',
                    currentContent: '[]\n',
                    proposedContent: '[]\n',
                  },
                ],
              }),
            )
          }

          return Promise.resolve(
            Response.json({
              written: body.dryRun ? [] : ['.kanbanshift/hooks.json'],
              conflicts: [],
              files: [
                {
                  path: '.kanbanshift/hooks.json',
                  status: 'create',
                  currentContent: null,
                  proposedContent: '[]\n',
                },
              ],
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(<ProjectSettings project={sampleProject} section="verification" />)

    fireEvent.click(screen.getByRole('button', { name: 'Export to repository' }))
    const dialog = await screen.findByRole('dialog', { name: 'Export to repository' })
    expect(await within(dialog).findByText('.kanbanshift/hooks.json')).toBeInTheDocument()
    expect(within(dialog).queryByRole('checkbox')).not.toBeInTheDocument()

    const writeBtn = within(dialog).getByRole('button', { name: 'Write files' })
    expect(writeBtn).toBeEnabled()
    fireEvent.click(writeBtn)

    await waitFor(() =>
      expect(exportCalls).toEqual([
        { dryRun: true, overwrite: false },
        { dryRun: false, overwrite: false },
      ]),
    )
    fireEvent.click(within(dialog).getByRole('button', { name: 'Done' }))
    await waitFor(() => expect(screen.queryByRole('dialog')).not.toBeInTheDocument())

    // Now test unchanged-only mode: Write files stays disabled.
    mode = 'unchanged-only'
    fireEvent.click(screen.getByRole('button', { name: 'Export to repository' }))
    const dialog2 = await screen.findByRole('dialog', { name: 'Export to repository' })
    expect(await within(dialog2).findByText(/already match your trusted configuration/i)).toBeInTheDocument()
    expect(within(dialog2).getByRole('button', { name: 'Write files' })).toBeDisabled()
  })
})

describe('Shared JSON Schema validation (kanbanshift.schema.json)', () => {
  it('validates all 5 manifest definitions against the real docs/schema/kanbanshift.schema.json', () => {
    // 1. verificationManifest
    expect(
      validateAgainstSchemaDef(realSchema, 'verificationManifest', {
        commands: [{ name: 'Unit tests', command: 'npm test', cwd: 'web', timeoutSeconds: 600, required: true }],
      }),
    ).toBeNull()
    expect(
      validateAgainstSchemaDef(realSchema, 'verificationManifest', {
        commands: [{ name: 'Unit tests' }],
      }),
    ).toBe('commands[0].command is required.')
    expect(
      validateAgainstSchemaDef(realSchema, 'verificationManifest', {
        commands: [{ name: 'Unit tests', command: 'npm test', timeoutSeconds: 2 }],
      }),
    ).toBe('commands[0].timeoutSeconds must be at least 5.')
    expect(
      validateAgainstSchemaDef(realSchema, 'verificationManifest', {
        commands: [{ name: 'Unit tests', command: 'npm test', extraField: true }],
      }),
    ).toBe('commands[0].extraField is not an allowed property.')

    // 2. permissionsManifest
    expect(
      validateAgainstSchemaDef(realSchema, 'permissionsManifest', {
        rules: [{ decision: 'allow', kind: 'command', pattern: 'npm run lint' }],
      }),
    ).toBeNull()
    expect(
      validateAgainstSchemaDef(realSchema, 'permissionsManifest', {
        rules: [{ decision: 'maybe', kind: 'command', pattern: 'npm run lint' }],
      }),
    ).toContain('rules[0].decision must be one of:')
    expect(
      validateAgainstSchemaDef(realSchema, 'permissionsManifest', {
        rules: [{ decision: 'allow', kind: 'command', pattern: 'npm run lint', unknownKey: 1 }],
      }),
    ).toBe('rules[0].unknownKey is not an allowed property.')

    // 3. hooksManifest (array and object forms)
    expect(
      validateAgainstSchemaDef(realSchema, 'hooksManifest', [
        { name: 'preflight', event: 'BeforeStepStart', step: '*', command: 'git status --short', timeout: 60, order: 10 },
      ]),
    ).toBeNull()
    expect(
      validateAgainstSchemaDef(realSchema, 'hooksManifest', {
        hooks: [{ name: '123-bad', event: 'BeforeStepStart', command: 'git status --short' }],
      }),
    ).toContain('hooks[0].name does not match required pattern')
    expect(
      validateAgainstSchemaDef(realSchema, 'hooksManifest', {
        hooks: [{ name: 'preflight', event: 'NotAnEvent', command: 'git status --short' }],
      }),
    ).toContain('hooks[0].event must be one of:')
    expect(
      validateAgainstSchemaDef(realSchema, 'hooksManifest', {
        hooks: [{ name: 'preflight', event: 'BeforeStepStart', command: 'git status --short', script: true }],
      }),
    ).toContain('hooks[0]')

    // 4. mcpManifest
    expect(
      validateAgainstSchemaDef(realSchema, 'mcpManifest', {
        tools: [
          { name: 'getOrders', description: 'Read orders for ABC.', definition: { endpoint: 'https://example.invalid/mcp', timeout: 60 } },
          { name: 'listCatalog', definition: 'https://example.invalid/catalog' },
        ],
      }),
    ).toBeNull()
    expect(
      validateAgainstSchemaDef(realSchema, 'mcpManifest', {
        tools: [{ name: 'deleteOrders', definition: 'https://example.invalid/mcp' }],
      }),
    ).toContain('tools[0].name does not match required pattern')
    expect(
      validateAgainstSchemaDef(realSchema, 'mcpManifest', {
        tools: [{ name: 'getOrders', definition: { endpoint: 'not a uri', timeout: 60 } }],
      }),
    ).toBe('tools[0].definition.endpoint must be a valid URI.')
    expect(
      validateAgainstSchemaDef(realSchema, 'mcpManifest', {
        tools: [{ name: 'getOrders', definition: { endpoint: 'https://example.invalid/mcp', timeout: 999 } }],
      }),
    ).toBe('tools[0].definition.timeout must be at most 300.')

    // 5. skillFrontmatter
    expect(
      validateAgainstSchemaDef(realSchema, 'skillFrontmatter', {
        name: 'my-skill',
        description: 'Verify edge cases in ABC services.',
        steps: ['implement', 'codeReview'],
        providers: ['claudeCode', 'codex'],
      }),
    ).toBeNull()
    expect(
      validateAgainstSchemaDef(realSchema, 'skillFrontmatter', {
        name: 'my-skill',
        steps: ['implement', 'implement'],
      }),
    ).toBe('steps[1] duplicates an earlier item.')
    expect(
      validateAgainstSchemaDef(realSchema, 'skillFrontmatter', {
        name: 'my-skill',
        unknownMeta: true,
      }),
    ).toBe('unknownMeta is not an allowed property.')
  })

  it('loads /api/agent-config/schema inside ProjectJsonEditor and reports exact schema path errors below the editor', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.endsWith('/api/agent-config/schema')) {
          return Promise.resolve(Response.json(realSchema))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    render(
      <ProjectJsonEditor
        title="Verification manifest JSON"
        description="Edit manifest JSON."
        value={{ commands: [{ name: 'Unit tests', command: 'npm test', timeoutSeconds: 600, required: true }] }}
        schemaDef="verificationManifest"
        onApply={vi.fn(() => Promise.resolve())}
      />,
    )

    const editor = screen.getByRole('textbox', { name: 'Verification manifest JSON' })

    // Trigger unknown property violation (additionalProperties: false).
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify({
          commands: [{ name: 'Unit tests', command: 'npm test', unknownOption: true }],
        }),
      },
    })

    expect(await screen.findByRole('alert')).toHaveTextContent('commands[0].unknownOption is not an allowed property.')
    expect(screen.getByRole('button', { name: 'Apply' })).toBeDisabled()

    // Trigger out-of-range timeoutSeconds violation.
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify({
          commands: [{ name: 'Unit tests', command: 'npm test', timeoutSeconds: 99999 }],
        }),
      },
    })

    expect(await screen.findByRole('alert')).toHaveTextContent('commands[0].timeoutSeconds must be at most 7200.')

    // Fix JSON -> error disappears and Apply enables.
    fireEvent.change(editor, {
      target: {
        value: JSON.stringify({
          commands: [{ name: 'Unit tests', command: 'npm test', timeoutSeconds: 300 }],
        }),
      },
    })

    await waitFor(() => expect(screen.queryByRole('alert')).not.toBeInTheDocument())
    expect(screen.getByRole('button', { name: 'Apply' })).toBeEnabled()
  })

  it('enforces shared schema rules inside HooksTab and ToolsPermissionsTab JSON editors', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn((input: string | URL | Request) => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url

        if (url.endsWith('/api/agent-config/schema')) {
          return Promise.resolve(Response.json(realSchema))
        }

        if (url.endsWith('/api/projects/p1/automation')) {
          return Promise.resolve(Response.json({ events: ['BeforeStepStart'], suggestions: [], rules: [], runs: [] }))
        }

        if (url.endsWith('/api/projects/p1/permission-rules')) {
          return Promise.resolve(Response.json({ builtIn: { alwaysDenied: [], alwaysAllowed: [] }, rules: [] }))
        }

        if (url.endsWith('/api/projects/p1/approval-modes')) {
          return Promise.resolve(Response.json({ projectId: 'p1', fullAccessConfirmed: false, fullAccessConfirmedAt: null, providers: [] }))
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    const { rerender } = render(<ProjectSettings project={sampleProject} section="hooks" />)

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const hooksEditor = screen.getByRole('textbox', { name: 'Hooks JSON' })
    fireEvent.change(hooksEditor, {
      target: {
        value: JSON.stringify({
          hooks: [{ name: 'preflight', body: 'git status --short', event: 'InvalidLifecycleEvent' }],
        }),
      },
    })
    expect(await screen.findByRole('alert')).toHaveTextContent('hooks[0].event must be one of:')

    rerender(<ProjectSettings project={sampleProject} section="tools" />)

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const toolsEditor = screen.getByRole('textbox', { name: 'Tools & permissions JSON' })
    fireEvent.change(toolsEditor, {
      target: {
        value: JSON.stringify({
          rules: [],
          mcpTools: [{ name: 'writeOrders', body: 'https://example.invalid/mcp' }],
        }),
      },
    })
    expect(await screen.findByRole('alert')).toHaveTextContent('mcpTools[0].name does not match required pattern')

    rerender(<ProjectSettings project={sampleProject} section="skills" />)

    fireEvent.click(screen.getByRole('button', { name: 'Edit JSON' }))
    const skillsEditor = screen.getByRole('textbox', { name: 'Skills JSON' })
    fireEvent.change(skillsEditor, {
      target: {
        value: JSON.stringify({
          skills: [{ name: 'my-skill', body: 'Check edge cases.', step: 'deploy' }],
        }),
      },
    })
    expect(await screen.findByRole('alert')).toHaveTextContent('skills[0].step must be one of:')
  })

  it('falls back gracefully to custom validate when /api/agent-config/schema is unavailable', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn(() => Promise.resolve(new Response(null, { status: 404, statusText: 'Not Found' }))),
    )

    render(
      <ProjectJsonEditor
        title="Fallback JSON"
        description="Fallback check."
        value={{ rules: [] }}
        schemaDef="permissionsManifest"
        validate={(parsed) => {
          const obj = parsed as { rules?: unknown }
          return Array.isArray(obj.rules) ? null : 'Fallback validator caught bad rules.'
        }}
        onApply={vi.fn(() => Promise.resolve())}
      />,
    )

    const editor = screen.getByRole('textbox', { name: 'Fallback JSON' })
    fireEvent.change(editor, { target: { value: '{"rules": "nope"}' } })
    expect(await screen.findByRole('alert')).toHaveTextContent('Fallback validator caught bad rules.')
  })
})
