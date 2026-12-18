import { act, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { ChangesPanel } from './ChangesPanel'
import { DiffView, parsePatch } from './DiffView'
import { buildUntrackedTree } from './untrackedTree'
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
  hasRemote: true,
  lastFetchedAt: null,
  hasTrackedChanges: true,
  isClean: false,
  files: [
    { path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: '.', kind: 'staged' },
    { path: 'src/a.ts', originalPath: null, indexStatus: 'M', worktreeStatus: 'M', kind: 'unstaged' },
    { path: 'src/b.ts', originalPath: null, indexStatus: '.', worktreeStatus: 'D', kind: 'unstaged' },
    { path: 'gstack/SKILL.md', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
    { path: 'gstack/README.md', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
    { path: 'gstack/config.json', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
    { path: 'new.txt', originalPath: null, indexStatus: '?', worktreeStatus: '?', kind: 'untracked' },
  ],
}

function gitState(overrides: Partial<GitStatusState> = {}): GitStatusState {
  return { status, error: null, version: 1, refresh: vi.fn(), setStatus: vi.fn(), ...overrides }
}

const json = (body: unknown, statusCode = 200) =>
  new Response(JSON.stringify(body), { status: statusCode, headers: { 'Content-Type': 'application/json' } })

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('changedPaths', () => {
  it('lists each path once in group order', () => {
    expect(changedPaths(status)).toEqual([
      'src/a.ts',
      'src/b.ts',
      'gstack/SKILL.md',
      'gstack/README.md',
      'gstack/config.json',
      'new.txt',
    ])
  })
})

describe('buildUntrackedTree', () => {
  it('groups nested untracked paths into folders sorted ahead of files', () => {
    const untracked = status.files.filter((f) => f.kind === 'untracked')
    const tree = buildUntrackedTree(untracked)

    expect(tree).toHaveLength(2)
    expect(tree[0]).toMatchObject({ kind: 'folder', name: 'gstack', path: 'gstack', fileCount: 3 })
    if (tree[0]?.kind === 'folder') {
      expect(tree[0].children.map((c) => c.name)).toEqual(['config.json', 'README.md', 'SKILL.md'])
    }
    expect(tree[1]).toMatchObject({ kind: 'file', name: 'new.txt', path: 'new.txt' })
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
  it('renders Staged changes, Changes, and expandable Untracked folder tree with stage and unstage actions', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url.endsWith('/git/stage') || url.endsWith('/git/unstage')) {
        return json(status)
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)
    const state = gitState()
    render(<ChangesPanel projectId="p1" git={state} />)

    const stagedSection = screen.getByRole('region', { name: 'Staged changes' })
    const changesSection = screen.getByRole('region', { name: 'Changes' })
    const untrackedSection = screen.getByRole('region', { name: 'Untracked' })

    expect(within(stagedSection).getByText('src/a.ts')).toBeInTheDocument()
    expect(within(changesSection).getByText('src/b.ts')).toBeInTheDocument()
    expect(within(untrackedSection).getByText('gstack/')).toBeInTheDocument()
    expect(within(untrackedSection).getByText('SKILL.md')).toBeInTheDocument()
    expect(within(untrackedSection).getByText('README.md')).toBeInTheDocument()
    expect(within(untrackedSection).getByText('config.json')).toBeInTheDocument()

    // Collapse and re-expand the untracked folder.
    const toggleBtn = within(untrackedSection).getByRole('button', { name: 'Toggle folder gstack/' })
    expect(toggleBtn).toHaveAttribute('aria-expanded', 'true')
    fireEvent.click(toggleBtn)
    expect(toggleBtn).toHaveAttribute('aria-expanded', 'false')
    expect(within(untrackedSection).queryByText('SKILL.md')).not.toBeInTheDocument()
    fireEvent.click(toggleBtn)
    expect(within(untrackedSection).getByText('SKILL.md')).toBeInTheDocument()

    // Stage the entire untracked folder.
    const stageFileBox = within(changesSection).getByLabelText('Stage src/b.ts')
    const unstageFileBox = within(stagedSection).getByLabelText('Unstage src/a.ts')

    fireEvent.click(within(untrackedSection).getByLabelText('Stage folder gstack/'))
    await waitFor(() => {
      expect(state.setStatus).toHaveBeenCalledTimes(1)
      expect(stageFileBox).toBeEnabled()
    })
    expect(fetchMock.mock.calls[0]?.[0]).toBe('/api/projects/p1/git/stage')
    expect(JSON.parse(String(fetchMock.mock.calls[0]?.[1]?.body))).toEqual({ paths: ['gstack'] })

    // Stage an unstaged file.
    fireEvent.click(stageFileBox)
    await waitFor(() => {
      expect(state.setStatus).toHaveBeenCalledTimes(2)
      expect(unstageFileBox).toBeEnabled()
    })
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({ paths: ['src/b.ts'] })

    // Unstage a staged file.
    fireEvent.click(unstageFileBox)
    await waitFor(() => expect(state.setStatus).toHaveBeenCalledTimes(3))
    expect(fetchMock.mock.calls[2]?.[0]).toBe('/api/projects/p1/git/unstage')
    expect(JSON.parse(String(fetchMock.mock.calls[2]?.[1]?.body))).toEqual({ paths: ['src/a.ts'] })
  })

  it('shows the branch switcher pill and displays a clear error when switching on a dirty tree is refused', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url === '/api/projects/p1/git/branches') {
        return json({
          current: 'feature/login',
          local: [
            { name: 'feature/login', isCurrent: true, upstream: null, ahead: 0, behind: 0, upstreamGone: false, subject: 'wip', worktreePath: null },
            { name: 'main', isCurrent: false, upstream: 'origin/main', ahead: 0, behind: 0, upstreamGone: false, subject: 'init', worktreePath: null },
          ],
          remote: [],
        })
      }

      if (url === '/api/projects/p1/git/switch') {
        return json({ error: 'Commit or discard your changes before switching branches.', code: 'dirty' }, 409)
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)
    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.click(screen.getByRole('button', { name: /feature\/login/ }))
    const dialog = await screen.findByRole('dialog', { name: 'Branches' })
    expect(within(dialog).getByText(/Tracked files have uncommitted changes/)).toBeInTheDocument()

    fireEvent.click(within(dialog).getByRole('button', { name: /^main$/ }))
    const alert = await within(dialog).findByRole('alert')
    expect(alert).toHaveTextContent('Commit or discard your changes before switching branches.')
  })

  it('generates a commit message into the textarea without committing, then commits staged files only on explicit click', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url === '/api/projects/p1/git/commit-message') {
        return json({ message: 'feat(login): update a.ts', fileCount: 1, fromStaged: true })
      }

      if (url === '/api/projects/p1/git/commit') {
        return json({ sha: 'deadbeef00', summary: 'feat(login): update a.ts', hookOutput: '' })
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)
    const state = gitState()
    render(<ChangesPanel projectId="p1" git={state} />)

    const commitBtn = screen.getByRole('button', { name: 'Commit 1 file' })
    expect(commitBtn).toBeDisabled()

    fireEvent.click(screen.getByRole('button', { name: 'Generate commit message' }))
    const textarea = screen.getByLabelText('Commit message') as HTMLTextAreaElement
    await waitFor(() => expect(textarea.value).toBe('feat(login): update a.ts'))
    expect(fetchMock).toHaveBeenCalledTimes(1)
    expect(fetchMock.mock.calls[0]?.[0]).toBe('/api/projects/p1/git/commit-message')
    expect(commitBtn).toBeEnabled()

    fireEvent.click(commitBtn)
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Committed deadbee'))
    expect(fetchMock.mock.calls[1]?.[0]).toBe('/api/projects/p1/git/commit')
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({
      message: 'feat(login): update a.ts',
      paths: null,
      stagedOnly: true,
    })
    expect(state.refresh).toHaveBeenCalled()
  })

  it('shows a calm 1-line error with Retry and hides hook output behind Details when the commit is rejected', async () => {
    const fetchMock = vi
      .fn<typeof fetch>()
      .mockResolvedValue(json({ error: 'The commit did not go through', code: 'commit_failed', detail: 'eslint: 3 errors' }, 422))
    vi.stubGlobal('fetch', fetchMock)
    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.change(screen.getByLabelText('Commit message'), { target: { value: 'x' } })
    fireEvent.click(screen.getByRole('button', { name: 'Commit 1 file' }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('The commit did not go through')
    expect(screen.queryByText('eslint: 3 errors')).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Details' }))
    expect(screen.getByText('eslint: 3 errors')).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
  })

  it('disables Commit when 0 files are staged and shows Push ↑n badge and disabled no-remote state', () => {
    const unstagedOnly: WorkingTreeStatus = {
      ...status,
      upstream: 'origin/feature/login',
      ahead: 2,
      files: [{ path: 'src/b.ts', originalPath: null, indexStatus: '.', worktreeStatus: 'M', kind: 'unstaged' }],
    }
    const { rerender } = render(<ChangesPanel projectId="p1" git={gitState({ status: unstagedOnly })} />)

    fireEvent.change(screen.getByLabelText('Commit message'), { target: { value: 'has message' } })
    expect(screen.getByRole('button', { name: 'Commit 0 files' })).toBeDisabled()
    expect(screen.getByRole('button', { name: 'Push ↑2' })).toBeEnabled()

    // No remote configured disables Push and shows calm hint.
    rerender(<ChangesPanel projectId="p1" git={gitState({ status: { ...unstagedOnly, hasRemote: false } })} />)
    expect(screen.getByRole('button', { name: 'Push ↑2' })).toBeDisabled()
    expect(screen.getByText(/No remote configured/)).toBeInTheDocument()

    // Up to date with upstream disables Push.
    rerender(<ChangesPanel projectId="p1" git={gitState({ status: { ...unstagedOnly, ahead: 0 } })} />)
    expect(screen.getByRole('button', { name: 'Push' })).toBeDisabled()
  })

  it('opens the Merge into current confirmation dialog and merges only on explicit confirmation', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url === '/api/projects/p1/git/branches') {
        return json({
          current: 'main',
          local: [
            { name: 'main', isCurrent: true, upstream: 'origin/main', ahead: 0, behind: 0, upstreamGone: false, subject: 'init', worktreePath: null },
            { name: 'feature/login', isCurrent: false, upstream: null, ahead: 1, behind: 0, upstreamGone: false, subject: 'login', worktreePath: null },
          ],
          remote: [],
        })
      }

      if (url === '/api/projects/p1/git/merge') {
        return json({
          sourceBranch: 'feature/login',
          targetBranch: 'main',
          headSha: 'cafebabe12',
          alreadyUpToDate: false,
          output: 'Updating...',
        })
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)
    const cleanMain: WorkingTreeStatus = {
      ...status,
      branch: 'main',
      hasTrackedChanges: false,
      isClean: true,
      files: [],
    }
    const state = gitState({ status: cleanMain })
    render(<ChangesPanel projectId="p1" git={state} />)

    fireEvent.click(screen.getByRole('button', { name: 'Merge into current…' }))
    const dialog = await screen.findByRole('alertdialog')
    expect(dialog).toHaveTextContent('Merge into main?')
    const branchSelect = await within(dialog).findByLabelText('Branch to merge')
    expect(branchSelect).toHaveValue('feature/login')

    // No merge call yet before confirmation.
    expect(fetchMock).toHaveBeenCalledTimes(1)

    fireEvent.click(within(dialog).getByRole('button', { name: 'Merge branch' }))
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Merged feature/login into main (cafebab).'))
    expect(fetchMock.mock.calls[1]?.[0]).toBe('/api/projects/p1/git/merge')
    expect(JSON.parse(String(fetchMock.mock.calls[1]?.[1]?.body))).toEqual({ sourceBranch: 'feature/login' })
    expect(state.refresh).toHaveBeenCalled()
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

  it('renders nested repository message without sticking on Loading diff and disables its stage checkbox (B01, B20)', async () => {
    const nestedStatus: WorkingTreeStatus = {
      ...status,
      files: [
        {
          path: 'gstack/',
          originalPath: null,
          indexStatus: '?',
          worktreeStatus: '?',
          kind: 'untracked',
          isNestedRepository: true,
        },
        { path: 'src/b.ts', originalPath: null, indexStatus: '.', worktreeStatus: 'M', kind: 'unstaged' },
      ],
    }

    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)

        if (url.includes('/git/diff/file')) {
          // Server strips trailing slash ("gstack") while status listed "gstack/".
          return json({
            path: 'gstack',
            oldPath: null,
            binary: false,
            tooLarge: false,
            untracked: true,
            patch: '',
            lines: 0,
            kind: 'nestedRepository',
          })
        }

        return json({})
      }),
    )

    render(<ChangesPanel projectId="p1" git={gitState({ status: nestedStatus })} />)

    const checkbox = screen.getByLabelText('Stage gstack/')
    expect(checkbox).toBeDisabled()
    expect(checkbox).toHaveAttribute('title', expect.stringMatching(/nested Git repository/i))

    fireEvent.click(screen.getByRole('button', { name: /gstack/ }))

    expect(
      await screen.findByText(/is a separate Git repository inside this workspace, so its files are not shown here\./),
    ).toBeInTheDocument()
    expect(screen.queryByText('Loading diff…')).not.toBeInTheDocument()
  })

  it('shows inline error with Retry in the right diff pane on 500 and recovers on Retry (B02)', async () => {
    let attempts = 0
    vi.stubGlobal(
      'fetch',
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input)

        if (url.includes('/git/diff/file')) {
          attempts += 1

          if (attempts === 1) {
            return json({ error: 'Git diff crashed on server.', code: 'diff_failed' }, 500)
          }

          return json({
            path: 'src/b.ts',
            oldPath: null,
            binary: false,
            tooLarge: false,
            untracked: false,
            patch: 'diff --git a/src/b.ts b/src/b.ts\n--- a/src/b.ts\n+++ b/src/b.ts\n@@ -1 +1 @@\n-before\n+after\n',
            lines: 5,
            kind: 'file',
          })
        }

        return json({})
      }),
    )

    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.click(screen.getByRole('button', { name: /src\/b\.ts/ }))

    const alert = await screen.findByRole('alert')
    expect(alert).toHaveTextContent('Git diff crashed on server.')
    expect(screen.queryByText('Loading diff…')).not.toBeInTheDocument()

    fireEvent.click(within(alert).getByRole('button', { name: 'Retry' }))
    expect(await screen.findByText('after')).toBeInTheDocument()
  })

  it('shows Still reading the diff with Cancel after 10 seconds and aborts on Cancel (B02)', async () => {
    vi.useFakeTimers()
    let aborted = false

    try {
      vi.stubGlobal(
        'fetch',
        vi.fn((_input: RequestInfo | URL, init?: RequestInit) => {
          return new Promise<Response>((_resolve, reject) => {
            init?.signal?.addEventListener('abort', () => {
              aborted = true
              reject(new DOMException('Aborted', 'AbortError'))
            })
          })
        }),
      )

      render(<ChangesPanel projectId="p1" git={gitState()} />)

      fireEvent.click(screen.getByRole('button', { name: /src\/b\.ts/ }))
      expect(screen.getByText('Loading diff…')).toBeInTheDocument()

      act(() => {
        vi.advanceTimersByTime(10_000)
      })

      expect(screen.getByText('Still reading the diff…')).toBeInTheDocument()
      fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

      expect(aborted).toBe(true)
      expect(screen.getByText('Select a file to see its diff.')).toBeInTheDocument()
    } finally {
      vi.useRealTimers()
    }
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
