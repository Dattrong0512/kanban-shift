import { act, fireEvent, render, renderHook, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ChangesPanel } from './ChangesPanel'
import { DiffView, parsePatch } from './DiffView'
import { useGitStatus, type GitStatusState } from './useGitStatus'
import { changedPaths, expandCommitPaths, type WorkingTreeStatus } from '../../lib/git'

const status: WorkingTreeStatus = {
  branch: 'feature/login',
  detached: false,
  headSha: 'abc1234',
  upstream: null,
  ahead: 0,
  behind: 0,
  hasCommits: true,
  lastFetchedAt: null,
  hasTrackedChanges: true,
  isClean: false,
  files: [
    { path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: '.', kind: 'staged' },
    { path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: 'M', kind: 'unstaged' },
    { path: 'src/b.ts', originalPath: null, indexStatus: '.', worktreeStatus: 'D', kind: 'unstaged' },
    { path: 'new.txt', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
  ],
}

function gitState(overrides: Partial<GitStatusState> = {}): GitStatusState {
  return { status, error: null, version: 1, refresh: vi.fn(), setStatus: vi.fn(), ...overrides }
}

const json = (body: unknown, status = 200) => new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } })

afterEach(() => vi.unstubAllGlobals())

describe('changedPaths', () => {
  it('lists each path once in group order', () => {
    expect(changedPaths(status)).toEqual(['src/a.ts', 'src/b.ts', 'new.txt'])
  })
})

describe('expandCommitPaths', () => {
  it('includes originalPath for selected staged renames but not unselected renames or copies', () => {
    const renamed: WorkingTreeStatus = {
      ...status,
      files: [
        { path: 'src/new.ts', originalPath: 'src/old.ts', indexStatus: 'R', worktreeStatus: '.', kind: 'staged' },
        { path: 'src/other-new.ts', originalPath: 'src/other-old.ts', indexStatus: 'R', worktreeStatus: '.', kind: 'staged' },
        { path: 'src/copy.ts', originalPath: 'src/base.ts', indexStatus: 'C', worktreeStatus: '.', kind: 'staged' },
      ],
    }

    expect(expandCommitPaths(renamed, ['src/new.ts', 'src/copy.ts'])).toEqual(['src/new.ts', 'src/copy.ts', 'src/old.ts'])
  })
})

describe('DiffView', () => {
  it('renders additions and deletions with +/− marks, hides headers', () => {
    render(
      <DiffView
        diff={{
          path: 'a.txt',
          oldPath: null,
          binary: false,
          tooLarge: false,
          untracked: false,
          lines: 5,
          patch: 'diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ b/a.txt\n@@ -1 +1 @@\n-old\n+new\n',
        }}
      />,
    )
    expect(screen.getByText('old')).toBeInTheDocument()
    expect(screen.getByText('new')).toBeInTheDocument()
    expect(screen.getByText('−')).toBeInTheDocument()
    expect(screen.queryByText(/diff --git/)).not.toBeInTheDocument()
  })

  it('explains binary and too-large files', () => {
    const { rerender } = render(<DiffView diff={{ path: 'x', oldPath: null, binary: true, tooLarge: false, untracked: false, lines: 0, patch: '' }} />)
    expect(screen.getByText(/Binary file/)).toBeInTheDocument()
    rerender(<DiffView diff={{ path: 'x', oldPath: null, binary: false, tooLarge: true, untracked: false, lines: 0, patch: '' }} />)
    expect(screen.getByText(/too large/)).toBeInTheDocument()
  })

  it('preserves added ++counter and deleted --counter lines inside hunks with accurate line numbers (R2-17)', () => {
    const patch = [
      'diff --git a/counter.ts b/counter.ts',
      'index 1111111..2222222 100644',
      '--- a/counter.ts',
      '+++ b/counter.ts',
      '@@ -1,3 +1,3 @@',
      ' let counter = 0',
      '---counter',
      '+++counter',
      ' return counter',
      '',
    ].join('\n')

    expect(parsePatch(patch)).toEqual([
      { kind: 'hunk', text: '@@ -1,3 +1,3 @@', oldNo: null, newNo: null },
      { kind: 'ctx', text: 'let counter = 0', oldNo: 1, newNo: 1 },
      { kind: 'del', text: '--counter', oldNo: 2, newNo: null },
      { kind: 'add', text: '++counter', oldNo: null, newNo: 2 },
      { kind: 'ctx', text: 'return counter', oldNo: 3, newNo: 3 },
    ])

    render(
      <DiffView
        diff={{
          path: 'counter.ts',
          oldPath: null,
          binary: false,
          tooLarge: false,
          untracked: false,
          lines: 4,
          patch,
        }}
      />,
    )

    expect(screen.getByText('--counter')).toBeInTheDocument()
    expect(screen.getByText('++counter')).toBeInTheDocument()
    expect(screen.queryByText(/--- a\/counter\.ts/)).not.toBeInTheDocument()
    expect(screen.queryByText(/\+\+\+ b\/counter\.ts/)).not.toBeInTheDocument()
  })
})

describe('ChangesPanel', () => {
  it('commits only the checked files with the message', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockResolvedValue(json({ sha: 'deadbeef00', summary: 'PROJ-1: fix', hookOutput: '' }))
    vi.stubGlobal('fetch', fetchMock)
    const state = gitState()
    render(<ChangesPanel projectId="p1" git={state} />)

    fireEvent.click(screen.getByLabelText('Include new.txt in commit'))
    fireEvent.change(screen.getByLabelText('Commit message'), { target: { value: 'PROJ-1: fix' } })
    fireEvent.click(screen.getByRole('button', { name: /Commit 2 files/ }))

    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Committed deadbee'))
    const [url, init] = fetchMock.mock.calls[0]!
    expect(url).toBe('/api/projects/p1/git/commit')
    expect(JSON.parse(String(init?.body))).toEqual({ message: 'PROJ-1: fix', paths: ['src/a.ts', 'src/b.ts'] })
    expect(state.refresh).toHaveBeenCalled()
  })

  it('shows a calm 1-line error with Retry and hides hook output behind Details when the commit is rejected', async () => {
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValue(json({ error: 'The commit did not go through', code: 'commit_failed', detail: 'eslint: 3 errors' }, 422))
    vi.stubGlobal('fetch', fetchMock)
    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.change(screen.getByLabelText('Commit message'), { target: { value: 'x' } })
    fireEvent.click(screen.getByRole('button', { name: /Commit 3 files/ }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('The commit did not go through')
    expect(screen.queryByText('eslint: 3 errors')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Details' }))
    expect(screen.getByText('eslint: 3 errors')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
  })

  it('hides the Commit button when 0 files are available or selected', () => {
    const cleanStatus: WorkingTreeStatus = { ...status, isClean: true, hasTrackedChanges: false, files: [] }
    const { rerender } = render(<ChangesPanel projectId="p1" git={gitState({ status: cleanStatus })} />)

    expect(screen.queryByRole('button', { name: /Commit/ })).not.toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Publish' })).toBeInTheDocument()

    rerender(<ChangesPanel projectId="p1" git={gitState()} />)
    expect(screen.getByRole('button', { name: /Commit 3 files/ })).toBeInTheDocument()

    fireEvent.click(screen.getByLabelText(/Select all for commit/))
    expect(screen.queryByRole('button', { name: /Commit/ })).not.toBeInTheDocument()
  })

  it('renders a calm status error with Retry and Details when Git status fails', () => {
    const state = gitState({ status: null, error: 'Could not read Git status.\nfatal: not a git repository' })
    render(<ChangesPanel projectId="p1" git={state} />)

    const alert = screen.getByRole('alert')
    expect(alert).toHaveTextContent('Could not read Git status.')
    expect(screen.queryByText(/not a git repository/)).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Details' }))
    expect(screen.getByText(/not a git repository/)).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    expect(state.refresh).toHaveBeenCalledOnce()
  })

  it('requires reviewing secret warnings before publishing', async () => {
    const fetchMock = vi.fn<typeof fetch>()
    fetchMock.mockResolvedValueOnce(
      json({
        branch: 'feature/login',
        remote: 'origin',
        hasUpstream: false,
        remoteBranchExists: false,
        commitsToPush: 2,
        command: 'git push -u origin feature/login',
        secretWarnings: ['config.txt: token = [REDACTED]'],
      }),
    )
    fetchMock.mockResolvedValueOnce(json({ branch: 'feature/login', remote: 'origin', output: '' }))
    vi.stubGlobal('fetch', fetchMock)
    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.click(screen.getByRole('button', { name: 'Publish' }))
    expect(await screen.findByText('git push -u origin feature/login')).toBeInTheDocument()
    const confirm = screen.getAllByRole('button', { name: 'Publish' }).at(-1)!
    expect(confirm).toBeDisabled()

    fireEvent.click(screen.getByLabelText(/I reviewed these/))
    fireEvent.click(confirm)
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Pushed feature/login to origin'))
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({ remote: null, acknowledgeSecrets: true })
  })
})

describe('useGitStatus', () => {
  it('clears project A status immediately when switching to project B while B is loading (R2-14)', async () => {
    const statusA: WorkingTreeStatus = {
      ...status,
      branch: 'branch-a',
      files: [{ path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: '.', kind: 'staged' }],
    }
    const statusB: WorkingTreeStatus = {
      ...status,
      branch: 'branch-b',
      files: [{ path: 'src/b.ts', originalPath: null, indexStatus: 'M', worktreeStatus: '.', kind: 'staged' }],
    }

    let resolveB: ((res: Response) => void) | null = null
    vi.stubGlobal(
      'fetch',
      vi.fn((url: string) => {
        if (url === '/api/projects/pA/git/status') {
          return Promise.resolve(json(statusA))
        }

        if (url === '/api/projects/pB/git/status') {
          return new Promise<Response>((resolve) => {
            resolveB = resolve
          })
        }

        return Promise.resolve(json({}, 404))
      }),
    )

    const { result, rerender } = renderHook(
      ({ projectId, ticketId }: { projectId: string | null; ticketId?: string }) => useGitStatus(projectId, null, ticketId),
      { initialProps: { projectId: 'pA' as string | null, ticketId: undefined as string | undefined } },
    )

    await waitFor(() => expect(result.current.status?.branch).toBe('branch-a'))

    // Switching projects must not expose project A's files under project B while B is loading.
    rerender({ projectId: 'pB', ticketId: undefined })
    expect(result.current.status).toBeNull()
    expect(result.current.error).toBeNull()

    await waitFor(() => expect(resolveB).not.toBeNull())
    await act(async () => {
      resolveB!(json(statusB))
      await Promise.resolve()
    })

    await waitFor(() => expect(result.current.status?.branch).toBe('branch-b'))
    expect(result.current.status?.files.map((f) => f.path)).toEqual(['src/b.ts'])
  })
})
