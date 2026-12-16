import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { Onboarding } from './Onboarding'
import type { ProviderStatus } from '../../lib/providers'
import type { OnboardingState, Project } from '../../lib/types'

const state: OnboardingState = {
  healthy: true,
  projectCount: 0,
  checks: [
    { id: 'platform', label: 'Windows x64', state: 'ok', summary: 'Supported' },
    { id: 'git', label: 'Git', state: 'ok', summary: 'Detected', detail: '2.50.1' },
    { id: 'claude', label: 'Claude Code', state: 'ok', summary: 'Detected' },
    { id: 'codex', label: 'Codex', state: 'missing', summary: 'Not installed', fix: 'npm install -g @openai/codex' },
  ],
  pendingProject: { path: 'C:\\src\\repo\\web', repoRoot: 'C:\\src\\repo', branch: 'main', alreadyAdded: false, existingProjectId: null },
}

const project: Project = { id: 'p1', name: 'repo', repoPath: 'C:\\src\\repo', currentBranch: 'main', inSyncedFolder: true, createdAt: 1, lastOpenedAt: 1 }

function makeProvider(over: Partial<ProviderStatus> = {}): ProviderStatus {
  return {
    kind: 'claudeCode',
    displayName: 'Claude Code',
    installed: true,
    executablePath: 'C:\\bin\\claude.exe',
    pathOverridden: false,
    version: '2.1.346',
    verifiedVersion: '2.1.346',
    versionVerified: true,
    auth: { state: 'loggedIn', method: 'oauth', plan: 'pro', account: 'dev@example.com', detail: null, checkedAt: 1 },
    models: [],
    profiles: [{ id: 'pr1', provider: 'claudeCode', name: 'Subscription', authMode: 'subscription', hasKey: false, defaultModel: null, isDefault: true }],
    loginCommand: 'claude auth login',
    installHint: 'npm install -g @anthropic-ai/claude-code',
    sandboxStatus: null,
    detectedAt: 1,
    ...over,
  }
}

afterEach(() => vi.unstubAllGlobals())

describe('Onboarding', () => {
  it('renders a 24px serif heading and hides doctor checks behind Show details Disclosure until expanded', async () => {
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(state)}
        loadProviders={() => Promise.resolve([makeProvider()])}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    const heading = screen.getByRole('heading', { name: 'Welcome to KanbanShift' })
    expect(heading).toHaveClass('font-serif', 'text-[24px]', 'font-medium')
    expect(await screen.findByText('Ready: Claude Code')).toBeInTheDocument()

    const detailsToggle = screen.getByRole('button', { name: /Show details/ })
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'false')
    expect(screen.queryByText('Windows x64')).not.toBeInTheDocument()

    fireEvent.click(detailsToggle)
    expect(detailsToggle).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByText('Windows x64')).toBeInTheDocument()
    expect(screen.getByText('Not installed')).toBeInTheDocument()
    expect(screen.getByText('npm install -g @openai/codex')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Launch Workspace/ })).toBeDisabled()
  })

  it('shows live provider detection status and opens Settings -> Providers', async () => {
    const openProviders = vi.fn()
    const { rerender } = render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(state)}
        loadProviders={() => Promise.resolve([makeProvider(), makeProvider({ kind: 'codex', displayName: 'Codex', installed: false })])}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
        onOpenProviders={openProviders}
      />,
    )

    expect(await screen.findByText('Ready: Claude Code')).toBeInTheDocument()
    expect(screen.queryByText(/in M4/i)).not.toBeInTheDocument()

    const button = screen.getByRole('button', { name: 'Provider settings' })
    expect(button).toBeEnabled()
    fireEvent.click(button)
    expect(openProviders).toHaveBeenCalledOnce()

    rerender(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(state)}
        loadProviders={() => Promise.resolve([makeProvider({ auth: { state: 'loggedOut', method: null, plan: null, account: null, detail: null, checkedAt: 1 } })])}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
        onOpenProviders={openProviders}
      />,
    )
    expect(await screen.findByText(/Claude Code detected · sign in or configure in Settings → Providers/)).toBeInTheDocument()
  })

  it('falls back to Environment check detection on a fresh database before providers are probed', async () => {
    const unprobed = [
      makeProvider({ installed: false, detectedAt: null, auth: { state: 'unknown', method: null, plan: null, account: null, detail: null, checkedAt: null } }),
      makeProvider({ kind: 'codex', displayName: 'Codex', installed: false, detectedAt: null, auth: { state: 'unknown', method: null, plan: null, account: null, detail: null, checkedAt: null } }),
    ]
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(state)}
        loadProviders={() => Promise.resolve(unprobed)}
        onProjectAdded={() => {}}
        onLaunch={() => {}}
      />,
    )

    expect(await screen.findByText('Claude Code detected · manage in Settings → Providers')).toBeInTheDocument()
    expect(screen.queryByText(/No provider CLI detected/)).not.toBeInTheDocument()
  })

  it('adds the repository detected from `kanban-shift .`', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(new Response(JSON.stringify(project), { status: 201 }))
    vi.stubGlobal('fetch', fetchMock)
    const added = vi.fn()
    render(
      <Onboarding
        projects={[]}
        load={() => Promise.resolve(state)}
        loadProviders={() => Promise.resolve([makeProvider()])}
        onProjectAdded={added}
        onLaunch={() => {}}
      />,
    )
    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))
    await waitFor(() => expect(added).toHaveBeenCalledWith(project))
    expect(JSON.parse(String(fetchMock.mock.calls[0]?.[1]?.body))).toEqual({ path: 'C:\\src\\repo' })
  })

  it('shows server validation errors and enables launch once a project exists', async () => {
    vi.stubGlobal('fetch', vi.fn<typeof fetch>().mockResolvedValue(new Response(JSON.stringify({ error: 'This folder is not inside a Git repository.' }), { status: 400 })))
    const launch = vi.fn()
    const loadNoSuggestion = () => Promise.resolve({ ...state, pendingProject: null })
    const loadProviders = () => Promise.resolve([makeProvider()])
    const { rerender } = render(
      <Onboarding projects={[]} load={loadNoSuggestion} loadProviders={loadProviders} onProjectAdded={() => {}} onLaunch={launch} />,
    )
    expect(await screen.findByText('Ready: Claude Code')).toBeInTheDocument()
    fireEvent.change(screen.getByLabelText('Repository folder'), { target: { value: 'C:\\tmp' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('not inside a Git repository')

    rerender(<Onboarding projects={[project]} load={loadNoSuggestion} loadProviders={loadProviders} onProjectAdded={() => {}} onLaunch={launch} />)
    expect(screen.getByText(/Synced folder/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Launch Workspace/ }))
    expect(launch).toHaveBeenCalled()
  })
})
