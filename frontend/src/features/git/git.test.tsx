import { act, fireEvent, render, renderHook, screen, waitFor, within } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { BASE_REF_DEBOUNCE_MS, ChangesPanel } from './ChangesPanel'
import { DiffView, parsePatch } from './DiffView'
import { MergeBranchDialog } from './MergeBranchDialog'
import { buildUntrackedTree } from './untrackedTree'
import { statusSignature, useGitStatus, type GitStatusState } from './useGitStatus'
import { changedPaths, expandCommitPaths, type WorkingTreeStatus } from './gitApi'
import { Realtime, type EventEnvelope } from '../../lib/realtime'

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

function defaultDiffJson(url: string) {
  const parsed = new URL(url, 'http://localhost')
  const filePath = parsed.searchParams.get('path') ?? 'src/a.ts'
  return json({
    path: filePath,
    oldPath: null,
    binary: false,
    tooLarge: false,
    untracked: false,
    lines: 2,
    patch: `@@ -1 +1 @@\n-old\n+${filePath}\n`,
  })
}

function createFakeRealtime() {
  let eventsHandler: ((batch: EventEnvelope[]) => void) | null = null
  const invokes: { method: string; args: unknown[] }[] = []
  const connection = {
    state: 'Connected',
    on: (name: string, fn: (batch: EventEnvelope[]) => void) => {
      if (name === 'events') {
        eventsHandler = fn
      }
    },
    onreconnecting: () => undefined,
    onreconnected: () => undefined,
    onclose: () => undefined,
    start: () => Promise.resolve(),
    stop: () => Promise.resolve(),
    invoke: (method: string, ...args: unknown[]) => {
      invokes.push({ method, args })
      return Promise.resolve()
    },
  }
  const rt = new Realtime('/hubs/app', connection as never)
  return {
    rt,
    invokes,
    emit: (batch: EventEnvelope[]) => {
      eventsHandler?.(batch)
    },
  }
}

afterEach(() => {
  vi.useRealTimers()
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
          patch: 'diff --git a/a.txt b/a.txt\n--- a/a.txt\n+++ a/a.txt\n@@ -1 +1 @@\n-old\n+new\n',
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

      if (url.includes('/git/diff/file')) {
        return defaultDiffJson(url)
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

    const stageCalls = () => fetchMock.mock.calls.filter(([u]) => String(u).endsWith('/git/stage') || String(u).endsWith('/git/unstage'))
    expect(stageCalls()[0]?.[0]).toBe('/api/projects/p1/git/stage')
    expect(JSON.parse(String(stageCalls()[0]?.[1]?.body))).toEqual({ paths: ['gstack'] })

    // Stage an unstaged file.
    fireEvent.click(stageFileBox)
    await waitFor(() => {
      expect(state.setStatus).toHaveBeenCalledTimes(2)
      expect(unstageFileBox).toBeEnabled()
    })
    expect(JSON.parse(String(stageCalls()[1]?.[1]?.body))).toEqual({ paths: ['src/b.ts'] })

    // Unstage a staged file.
    fireEvent.click(unstageFileBox)
    await waitFor(() => expect(state.setStatus).toHaveBeenCalledTimes(3))
    expect(stageCalls()[2]?.[0]).toBe('/api/projects/p1/git/unstage')
    expect(JSON.parse(String(stageCalls()[2]?.[1]?.body))).toEqual({ paths: ['src/a.ts'] })
  })

  it('auto-selects the first changed file on open and supports ArrowDown / ArrowUp keyboard navigation', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url.includes('/git/diff/file')) {
        return defaultDiffJson(url)
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<ChangesPanel projectId="p1" git={gitState()} />)

    // First changed file (src/a.ts) is auto-selected immediately and its diff loads.
    await waitFor(() => expect(screen.getByLabelText('Diff of src/a.ts')).toBeInTheDocument())
    const fileList = screen.getByLabelText('Changed files')
    expect(within(fileList).getAllByRole('button', { name: /src\/a\.ts/ })[0]).toHaveAttribute('aria-current', 'true')

    // ArrowDown moves to src/b.ts.
    fireEvent.keyDown(fileList, { key: 'ArrowDown' })
    await waitFor(() => expect(screen.getByLabelText('Diff of src/b.ts')).toBeInTheDocument())
    expect(within(fileList).getByRole('button', { name: /src\/b\.ts/ })).toHaveAttribute('aria-current', 'true')

    // ArrowDown moves to first visible untracked file (gstack/config.json).
    fireEvent.keyDown(fileList, { key: 'ArrowDown' })
    await waitFor(() => expect(screen.getByLabelText('Diff of gstack/config.json')).toBeInTheDocument())

    // ArrowUp moves back to src/b.ts.
    fireEvent.keyDown(fileList, { key: 'ArrowUp' })
    await waitFor(() => expect(screen.getByLabelText('Diff of src/b.ts')).toBeInTheDocument())

    // ArrowDown inside commit textarea must not change file selection.
    const textarea = screen.getByLabelText('Commit message')
    fireEvent.keyDown(textarea, { key: 'ArrowDown' })
    expect(within(fileList).getByRole('button', { name: /src\/b\.ts/ })).toHaveAttribute('aria-current', 'true')
  })

  it('aborts prior file diff requests via AbortSignal when switching files rapidly', async () => {
    const requests: { path: string; signal?: AbortSignal; resolve: (res: Response) => void }[] = []

    const fetchMock = vi.fn<typeof fetch>().mockImplementation((input, init) => {
      const url = String(input)
      const parsed = new URL(url, 'http://localhost')
      const filePath = parsed.searchParams.get('path') ?? ''

      return new Promise<Response>((resolve) => {
        requests.push({ path: filePath, signal: init?.signal ?? undefined, resolve })
      })
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<ChangesPanel projectId="p1" git={gitState()} />)

    await waitFor(() => expect(requests).toHaveLength(1))
    expect(requests[0]?.path).toBe('src/a.ts')
    expect(requests[0]?.signal?.aborted).toBe(false)

    // Rapidly switch to src/b.ts then new.txt before earlier responses resolve.
    fireEvent.click(screen.getByRole('button', { name: /src\/b\.ts/ }))
    await waitFor(() => expect(requests).toHaveLength(2))
    expect(requests[0]?.signal?.aborted).toBe(true)
    expect(requests[1]?.path).toBe('src/b.ts')
    expect(requests[1]?.signal?.aborted).toBe(false)

    fireEvent.click(screen.getByRole('button', { name: /new\.txt/ }))
    await waitFor(() => expect(requests).toHaveLength(3))
    expect(requests[1]?.signal?.aborted).toBe(true)
    expect(requests[2]?.path).toBe('new.txt')
    expect(requests[2]?.signal?.aborted).toBe(false)

    await act(async () => {
      requests[2]!.resolve(defaultDiffJson('/api/projects/p1/git/diff/file?path=new.txt'))
      await Promise.resolve()
    })
    await waitFor(() => expect(screen.getByLabelText('Diff of new.txt')).toBeInTheDocument())
  })

  it('loads oversized diffs on demand when clicking Load anyway (force=true)', async () => {
    const urls: string[] = []
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)
      urls.push(url)

      if (url.includes('force=true')) {
        return json({
          path: 'src/a.ts',
          oldPath: null,
          binary: false,
          tooLarge: false,
          untracked: false,
          lines: 5200,
          patch: '@@ -1 +1 @@\n-old\n+forced-line\n',
        })
      }

      return json({
        path: 'src/a.ts',
        oldPath: null,
        binary: false,
        tooLarge: true,
        untracked: false,
        lines: 5200,
        patch: '',
      })
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<ChangesPanel projectId="p1" git={gitState()} />)

    const loadAnyway = await screen.findByRole('button', { name: 'Load anyway' })
    fireEvent.click(loadAnyway)

    await waitFor(() => expect(screen.getByText('forced-line')).toBeInTheDocument())
    expect(urls.some((u) => u.includes('force=true'))).toBe(true)
  })

  it('debounces the Base branch input so typing 14 characters does not fire 28 requests', async () => {
    vi.useFakeTimers()
    const baseUrls: string[] = []
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url.includes('mode=base')) {
        baseUrls.push(url)
      }

      if (url.includes('/git/diff?')) {
        return json({
          mode: 'base',
          baseRef: 'main',
          mergeBase: '1234567',
          files: [{ path: 'src/a.ts', oldPath: null, status: 'M', additions: 1, deletions: 1, binary: false }],
          untracked: [],
        })
      }

      return defaultDiffJson(url)
    })
    vi.stubGlobal('fetch', fetchMock)

    render(<ChangesPanel projectId="p1" git={gitState()} />)
    fireEvent.click(screen.getByRole('radio', { name: 'Branch vs base' }))

    await act(async () => {
      await Promise.resolve()
      await Promise.resolve()
    })

    const initialCount = baseUrls.length
    const input = screen.getByLabelText('Base')
    const typed = 'origin/develop'

    for (let i = 1; i <= typed.length; i += 1) {
      fireEvent.change(input, { target: { value: typed.slice(0, i) } })
      await act(async () => {
        vi.advanceTimersByTime(50)
      })
    }

    // Still 0 extra requests fired while typing rapidly.
    expect(baseUrls.length).toBe(initialCount)

    // After pausing 400 ms, exactly one summary + one file diff request fires for the committed base.
    await act(async () => {
      vi.advanceTimersByTime(BASE_REF_DEBOUNCE_MS)
      await Promise.resolve()
      await Promise.resolve()
    })

    const committedCalls = baseUrls.slice(initialCount)
    expect(committedCalls.length).toBeLessThanOrEqual(2)
    expect(committedCalls.some((u) => u.includes('base=origin%2Fdevelop'))).toBe(true)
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

      if (url.includes('/git/diff/file')) {
        return defaultDiffJson(url)
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)
    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.click(screen.getByRole('button', { name: /feature\/login/ }))
    const dialog = await screen.findByRole('dialog', { name: 'Branches' })
    expect(within(dialog).getByText(/Tracked files have uncommitted changes/)).toBeInTheDocument()

    fireEvent.click(await within(dialog).findByRole('button', { name: /^main$/ }))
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

      if (url.includes('/git/diff/file')) {
        return defaultDiffJson(url)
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
    const actionCalls = () => fetchMock.mock.calls.filter(([u]) => !String(u).includes('/git/diff/file'))
    expect(actionCalls()).toHaveLength(1)
    expect(actionCalls()[0]?.[0]).toBe('/api/projects/p1/git/commit-message')
    expect(commitBtn).toBeEnabled()

    fireEvent.click(commitBtn)
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Committed deadbee'))
    expect(actionCalls()[1]?.[0]).toBe('/api/projects/p1/git/commit')
    expect(JSON.parse(String(actionCalls()[1]?.[1]?.body))).toEqual({
      message: 'feat(login): update a.ts',
      paths: null,
      stagedOnly: true,
    })
    expect(state.refresh).toHaveBeenCalled()
  })

  it('shows a calm 1-line error with Retry and hides hook output behind Details when the commit is rejected', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url.includes('/git/diff/file')) {
        return defaultDiffJson(url)
      }

      return json({ error: 'The commit did not go through', code: 'commit_failed', detail: 'eslint: 3 errors' }, 422)
    })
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
    await waitFor(() => expect(fetchMock.mock.calls.filter(([u]) => String(u).endsWith('/git/commit'))).toHaveLength(2))
  })

  it('disables Commit when 0 files are staged and shows Push ↑n badge and disabled no-remote state', async () => {
    vi.stubGlobal(
      'fetch',
      vi.fn<typeof fetch>().mockImplementation(async (input) => defaultDiffJson(String(input))),
    )
    const unstagedOnly: WorkingTreeStatus = {
      ...status,
      upstream: 'origin/feature/login',
      ahead: 2,
      files: [{ path: 'src/b.ts', originalPath: null, indexStatus: '.', worktreeStatus: 'M', kind: 'unstaged' }],
    }
    const { rerender } = render(<ChangesPanel projectId="p1" git={gitState({ status: unstagedOnly })} />)
    await screen.findByLabelText('Diff of src/b.ts')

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

      if (url === '/api/projects/p1/git/merge/preview?source=feature%2Flogin') {
        return json({
          sourceBranch: 'feature/login',
          targetBranch: 'main',
          canMerge: true,
          hasConflicts: false,
          alreadyUpToDate: false,
          targetDirty: false,
          aheadCommits: 1,
          behindCommits: 0,
          conflictingFiles: [],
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
    expect(await within(dialog).findByTestId('merge-preview-ready')).toHaveTextContent(
      'Ready to merge (1 commit ahead, no conflicts)',
    )

    // No POST /git/merge call yet before confirmation.
    expect(fetchMock.mock.calls.filter(([u]) => String(u) === '/api/projects/p1/git/merge')).toHaveLength(0)

    fireEvent.click(within(dialog).getByRole('button', { name: 'Merge branch' }))
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Merged feature/login into main (cafebab).'))
    const mergeCall = fetchMock.mock.calls.find(([u]) => String(u) === '/api/projects/p1/git/merge')
    expect(mergeCall).toBeDefined()
    expect(JSON.parse(String(mergeCall?.[1]?.body))).toEqual({ sourceBranch: 'feature/login' })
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
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url.endsWith('/publish/preview')) {
        return json({
          branch: 'feature/login',
          remote: 'origin',
          hasUpstream: false,
          remoteBranchExists: false,
          commitsToPush: 2,
          command: 'git push -u origin feature/login',
          secretWarnings: ['config.txt: token = [REDACTED]'],
        })
      }

      if (url.endsWith('/git/push')) {
        return json({ branch: 'feature/login', remote: 'origin', output: '' })
      }

      if (url.includes('/git/diff/file')) {
        return defaultDiffJson(url)
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)
    render(<ChangesPanel projectId="p1" git={gitState()} />)

    fireEvent.click(screen.getByRole('button', { name: 'Publish' }))
    expect(await screen.findByText('git push -u origin feature/login')).toBeInTheDocument()
    const confirm = screen.getAllByRole('button', { name: 'Publish' }).at(-1)!
    expect(confirm).toBeDisabled()

    fireEvent.click(screen.getByLabelText(/I reviewed these/))
    fireEvent.click(confirm)
    await waitFor(() => expect(screen.getByRole('status')).toHaveTextContent('Pushed feature/login to origin'))
    const pushCall = fetchMock.mock.calls.find(([u]) => String(u).endsWith('/git/push'))
    expect(JSON.parse(String(pushCall?.[1]?.body))).toEqual({ remote: null, acknowledgeSecrets: true })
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
          if (!url.includes('path=src%2Fb.ts')) {
            return defaultDiffJson(url)
          }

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

  it('skips bumping version when GitChanged returns an identical status signature and filters by workspaceId', async () => {
    let current = status
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async () => json(current))
    vi.stubGlobal('fetch', fetchMock)

    const fake = createFakeRealtime()
    const { result } = renderHook(() => useGitStatus('p1', fake.rt))

    await waitFor(() => expect(result.current.status?.branch).toBe('feature/login'))
    const initialVersion = result.current.version
    expect(statusSignature(current)).toBe(statusSignature(status))

    // Unrelated ticket worktree event is ignored completely.
    act(() => {
      fake.emit([{ id: 'e1', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 't-other' } }])
    })
    expect(fetchMock).toHaveBeenCalledTimes(1)

    // Matching workspace event with identical status refreshes status without bumping version.
    await act(async () => {
      fake.emit([{ id: 'e2', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 'p1' } }])
      await Promise.resolve()
    })
    await waitFor(() => expect(fetchMock).toHaveBeenCalledTimes(2))
    expect(result.current.version).toBe(initialVersion)

    // Matching workspace event with changed status bumps version so open diffs reload.
    current = { ...status, headSha: 'def5678' }
    await act(async () => {
      fake.emit([{ id: 'e3', type: 'GitChanged', at: Date.now(), projectId: 'p1', payload: { projectId: 'p1', workspaceId: 'p1' } }])
      await Promise.resolve()
    })
    await waitFor(() => expect(result.current.version).toBe(initialVersion + 1))
  })
})

describe('MergeBranchDialog', () => {
  it('blocks Merge and lists conflictingFiles when pre-merge preview detects conflicts', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url === '/api/tickets/t1/workflow/git/branches') {
        return json({
          current: 'main',
          local: [
            { name: 'main', isCurrent: true, upstream: 'origin/main', ahead: 0, behind: 0, upstreamGone: false, subject: 'init', worktreePath: null },
            { name: 'DSDR-2475-git', isCurrent: false, upstream: null, ahead: 2, behind: 1, upstreamGone: false, subject: 'work', worktreePath: 'C:/wt/DSDR-2475' },
          ],
          remote: [],
        })
      }

      if (url === '/api/tickets/t1/workflow/git/merge/preview') {
        return json({
          sourceBranch: 'DSDR-2475-git',
          targetBranch: 'main',
          canMerge: false,
          hasConflicts: true,
          alreadyUpToDate: false,
          targetDirty: false,
          aheadCommits: 2,
          behindCommits: 1,
          conflictingFiles: ['src/auth.ts', 'src/routes.ts'],
          detail: 'CONFLICT (content): Merge conflict in src/auth.ts',
        })
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <MergeBranchDialog
        open
        projectId="p1"
        ticketId="t1"
        currentBranch="DSDR-2475-git"
        hasUncommittedChanges={false}
        onCancel={vi.fn()}
        onMerged={vi.fn()}
      />,
    )

    const conflictBox = await screen.findByTestId('merge-preview-conflicts')
    expect(conflictBox).toHaveTextContent('Conflicts detected')
    expect(conflictBox).toHaveTextContent('src/auth.ts')
    expect(conflictBox).toHaveTextContent('src/routes.ts')
    expect(screen.getByRole('button', { name: 'Merge branch' })).toBeDisabled()
  })

  it('blocks Merge when target checkout has uncommitted tracked changes', async () => {
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input) => {
      const url = String(input)

      if (url === '/api/tickets/t1/workflow/git/branches') {
        return json({
          current: 'main',
          local: [{ name: 'main', isCurrent: true, upstream: null, ahead: 0, behind: 0, upstreamGone: false, subject: 'init', worktreePath: null }],
          remote: [],
        })
      }

      if (url === '/api/tickets/t1/workflow/git/merge/preview') {
        return json({
          sourceBranch: 'DSDR-2475-git',
          targetBranch: 'main',
          canMerge: false,
          hasConflicts: false,
          alreadyUpToDate: false,
          targetDirty: true,
          aheadCommits: 1,
          behindCommits: 0,
          conflictingFiles: [],
        })
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <MergeBranchDialog
        open
        projectId="p1"
        ticketId="t1"
        currentBranch="DSDR-2475-git"
        hasUncommittedChanges={false}
        onCancel={vi.fn()}
        onMerged={vi.fn()}
      />,
    )

    const dirtyBox = await screen.findByTestId('merge-preview-dirty')
    expect(dirtyBox).toHaveTextContent('uncommitted tracked changes')
    expect(screen.getByRole('button', { name: 'Merge branch' })).toBeDisabled()
  })

  it('keeps post-merge cleanup opt-in unchecked by default and passes cleanupAfterMerge when checked', async () => {
    const onMerged = vi.fn()
    const mergeBodies: unknown[] = []
    const fetchMock = vi.fn<typeof fetch>().mockImplementation(async (input, init) => {
      const url = String(input)

      if (url === '/api/tickets/t1/workflow/git/branches') {
        return json({
          current: 'main',
          local: [{ name: 'main', isCurrent: true, upstream: null, ahead: 0, behind: 0, upstreamGone: false, subject: 'init', worktreePath: null }],
          remote: [],
        })
      }

      if (url === '/api/tickets/t1/workflow/git/merge/preview') {
        return json({
          sourceBranch: 'DSDR-2475-git',
          targetBranch: 'main',
          canMerge: true,
          hasConflicts: false,
          alreadyUpToDate: false,
          targetDirty: false,
          aheadCommits: 3,
          behindCommits: 0,
          conflictingFiles: [],
        })
      }

      if (url === '/api/tickets/t1/workflow/git/merge') {
        mergeBodies.push(JSON.parse(String(init?.body ?? '{}')))
        return json({
          sourceBranch: 'DSDR-2475-git',
          targetBranch: 'main',
          headSha: 'abcdef1234',
          alreadyUpToDate: false,
          output: 'Merge made.',
          cleanup: {
            removedWorktreePath: 'C:/wt/DSDR-2475',
            deletedBranch: 'DSDR-2475-git',
            worktreeRemoved: true,
            branchDeleted: true,
          },
        })
      }

      return json({})
    })
    vi.stubGlobal('fetch', fetchMock)

    render(
      <MergeBranchDialog
        open
        projectId="p1"
        ticketId="t1"
        currentBranch="DSDR-2475-git"
        hasUncommittedChanges={false}
        onCancel={vi.fn()}
        onMerged={onMerged}
      />,
    )

    expect(await screen.findByTestId('merge-preview-ready')).toHaveTextContent('Ready to merge (3 commits ahead, no conflicts)')
    const cleanupCheckbox = screen.getByRole('checkbox', { name: /Remove worktree & merged branch after merge/ })
    expect(cleanupCheckbox).not.toBeChecked()

    fireEvent.click(cleanupCheckbox)
    expect(cleanupCheckbox).toBeChecked()

    fireEvent.click(screen.getByRole('button', { name: 'Merge branch' }))
    await waitFor(() => expect(onMerged).toHaveBeenCalledTimes(1))
    expect(mergeBodies).toEqual([{ cleanupAfterMerge: true, deleteBranch: true }])
    expect(onMerged.mock.calls[0]?.[0]?.cleanup).toEqual({
      removedWorktreePath: 'C:/wt/DSDR-2475',
      deletedBranch: 'DSDR-2475-git',
      worktreeRemoved: true,
      branchDeleted: true,
    })
  })
})
