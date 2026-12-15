import { fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { Onboarding } from './Onboarding'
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

afterEach(() => vi.unstubAllGlobals())

describe('Onboarding', () => {
  it('shows every check with text, and the install hint for missing tools', async () => {
    render(<Onboarding projects={[]} load={() => Promise.resolve(state)} onProjectAdded={() => {}} onLaunch={() => {}} />)
    expect(await screen.findByText('Not installed')).toBeInTheDocument()
    expect(screen.getByText('Windows x64')).toBeInTheDocument()
    expect(screen.getByText('npm install -g @openai/codex')).toBeInTheDocument()
    expect(screen.getByRole('button', { name: /Launch Workspace/ })).toBeDisabled()
  })

  it('adds the repository detected from `kanban-shift .`', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(new Response(JSON.stringify(project), { status: 201 }))
    vi.stubGlobal('fetch', fetchMock)
    const added = vi.fn()
    render(<Onboarding projects={[]} load={() => Promise.resolve(state)} onProjectAdded={added} onLaunch={() => {}} />)
    fireEvent.click(await screen.findByRole('button', { name: /Add this project/ }))
    await waitFor(() => expect(added).toHaveBeenCalledWith(project))
    expect(JSON.parse(String(fetchMock.mock.calls[0]?.[1]?.body))).toEqual({ path: 'C:\\src\\repo' })
  })

  it('shows server validation errors and enables launch once a project exists', async () => {
    vi.stubGlobal('fetch', vi.fn<typeof fetch>().mockResolvedValue(new Response(JSON.stringify({ error: 'This folder is not inside a Git repository.' }), { status: 400 })))
    const launch = vi.fn()
    const { rerender } = render(
      <Onboarding projects={[]} load={() => Promise.resolve({ ...state, pendingProject: null })} onProjectAdded={() => {}} onLaunch={launch} />,
    )
    fireEvent.change(await screen.findByLabelText('Repository folder'), { target: { value: 'C:\\tmp' } })
    fireEvent.click(screen.getByRole('button', { name: 'Add' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('not inside a Git repository')

    rerender(<Onboarding projects={[project]} load={() => Promise.resolve(state)} onProjectAdded={() => {}} onLaunch={launch} />)
    expect(screen.getByText(/Synced folder/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: /Launch Workspace/ }))
    expect(launch).toHaveBeenCalled()
  })
})
