import { act, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeAll, beforeEach, describe, expect, it, vi } from 'vitest'
import { refreshWorkflowCards } from '../features/board/useWorkflowCards'
import type { CheckoutState, GitCheckout, IndexLock } from '../features/git/checkoutApi'
import { resetCheckoutStore, selectCheckout } from '../features/git/checkoutStore'
import { resetDiffStore, resetDiffViewPrefs } from '../features/git/diffStore'
import type { FileChange, WorkspaceChangesDto, WorkspaceFileChangeDto } from '../features/git/gitApi'
import { resetWorkspaceLayoutForTests } from '../features/workspace'
import { TicketWorkspaceOverlay } from './TicketWorkspaceOverlay'

const primary: GitCheckout = {
  id: 'c-main',
  name: 'shop',
  path: 'C:\\code\\shop',
  primary: true,
  branch: 'main',
  headSha: 'abc1234',
  holdsBase: true,
  ticketId: 't1',
  ticketKey: 'PROJ-1',
  locked: null,
  busy: null,
  missing: false,
}
const linked: GitCheckout = {
  ...primary,
  id: 'c-linked',
  name: 'PROJ-2-a-long-worktree-folder-name',
  path: 'C:\\wt\\PROJ-2',
  primary: false,
  branch: 'feature/two',
  holdsBase: false,
  ticketId: null,
  ticketKey: 'PROJ-2',
  busy: 'A session is working here.',
}

const listed = (path: string, kind: FileChange['kind'], letters = 'MM', isNestedRepository = false): FileChange => ({
  path,
  originalPath: null,
  indexStatus: letters[0]!,
  worktreeStatus: letters[1]!,
  kind,
  isNestedRepository,
})

const diffOf = (path: string, overrides: Partial<WorkspaceFileChangeDto> = {}): WorkspaceFileChangeDto => ({
  path,
  oldPath: null,
  status: 'modified',
  kind: 'file',
  untracked: false,
  staged: false,
  unstaged: true,
  binary: false,
  tooLarge: false,
  contentOmitted: false,
  additions: 1,
  deletions: 1,
  oldContent: 'one\n',
  newContent: 'two\n',
  ...overrides,
})

/** What the fake server answers. Tests change it to move files behind the back of the page. */
interface Server {
  checkouts: GitCheckout[]
  files: FileChange[]
  current: WorkspaceFileChangeDto[]
  base: WorkspaceFileChangeDto[]
  lock: IndexLock
  posts: { action: string; body: Record<string, unknown> }[]
  changeReads: number
  onPost: (action: string) => Response | null
}

let server: Server

function changes(mode: 'current' | 'base'): WorkspaceChangesDto {
  const files = server[mode]
  return {
    mode,
    baseRef: mode === 'base' ? 'main' : 'HEAD',
    mergeBaseSha: null,
    headSha: 'abc1234',
    generation: 1,
    totalFiles: files.length,
    totalAdditions: files.length,
    totalDeletions: files.length,
    contentBudgetBytes: 1024,
    contentUsedBytes: 0,
    files,
  }
}

function stateOf(checkout: GitCheckout): CheckoutState {
  const enabled = { enabled: true, reason: null, fix: null }
  return {
    checkout,
    status: {
      branch: checkout.branch,
      detached: false,
      headSha: 'abc1234',
      upstream: null,
      ahead: 0,
      behind: 0,
      hasCommits: true,
      files: server.files,
      lastFetchedAt: null,
      hasRemote: false,
      hasTrackedChanges: server.files.length > 0,
      isClean: server.files.length === 0,
    },
    upstream: null,
    publishTo: null,
    base: 'main',
    merged: false,
    actions: {
      openMain: enabled,
      track: enabled,
      fetch: enabled,
      pull: enabled,
      push: enabled,
      sync: enabled,
      commit: enabled,
      merge: enabled,
      updateFromBase: enabled,
      removeWorktree: enabled,
      'change-upstream': enabled,
      'stop-tracking': enabled,
    },
  }
}

function answer(url: string, init?: RequestInit): Response {
  if (url.includes('/workflows')) {
    return Response.json([
      { ticketId: 't1', column: 'implement', substate: 'idle', reason: null, revision: 1, branch: 'main', codeProvider: 'claudeCode', lastTest: null, lastCodeReview: null, updatedAt: 1 },
    ])
  }

  const operation = /\/git\/checkouts\/([^/?]+)\/?([^?]*)/.exec(url)

  if (operation) {
    const checkout = server.checkouts.find((c) => c.id === operation[1])!
    const action = operation[2]!

    if (init?.method === 'POST') {
      server.posts.push({ action, body: JSON.parse(String(init.body)) as Record<string, unknown> })
      return server.onPost(action) ?? Response.json(stateOf(checkout))
    }

    return Response.json(
      action === 'changes'
        ? changes(url.includes('mode=base') ? 'base' : 'current')
        : action === 'lock'
          ? server.lock
          : action === 'stashes'
            ? []
            : stateOf(checkout),
    )
  }

  if (url.includes('/git/checkouts')) {
    return Response.json(server.checkouts)
  }

  if (url.includes('/git/changes')) {
    server.changeReads += 1
    return Response.json(changes(url.includes('mode=base') ? 'base' : 'current'))
  }

  if (url.includes('/git/status')) {
    return Response.json(stateOf(primary).status)
  }

  if (url.includes('/comments')) {
    return Response.json({ comments: [] })
  }

  return Response.json([])
}

async function openWorkspace() {
  refreshWorkflowCards('p1')
  render(<TicketWorkspaceOverlay open projectId="p1" projectName="shop" ticketId="t1" onClose={vi.fn()} chatPane={<div>Chat</div>} infoPanel={<div>Info</div>} />)
  return screen.findByRole('region', { name: 'Git changes' }, { timeout: 5000 })
}

const row = (panel: HTMLElement, path: string, word: RegExp) =>
  within(panel).findByRole('button', { name: new RegExp(`^${path}, ${word.source}`) })

// The lazy parts load here, so the first test does not pay for them.
beforeAll(async () => {
  await Promise.all([import('../features/agents/TerminalTabPanel'), import('../features/git/MultiFileDiffFeed')])
}, 15000)

beforeEach(() => {
  localStorage.clear()
  Object.defineProperty(window, 'innerWidth', { configurable: true, value: 1920 })
  resetDiffStore()
  resetDiffViewPrefs()
  resetCheckoutStore()
  resetWorkspaceLayoutForTests()
  server = {
    checkouts: [primary, linked],
    files: [
      listed('staged.txt', 'staged', 'M.'),
      listed('both.txt', 'staged'),
      listed('both.txt', 'unstaged'),
      listed('folder/new.txt', 'untracked', '??'),
      listed('nested/', 'untracked', '??', true),
    ],
    current: [
      diffOf('staged.txt', { staged: true, unstaged: false }),
      diffOf('both.txt', { staged: true }),
      diffOf('folder/new.txt', { status: 'untracked', untracked: true, unstaged: false, oldContent: null }),
      diffOf('nested', { status: 'untracked', untracked: true, kind: 'nestedRepository', oldContent: null, newContent: null }),
    ],
    base: [diffOf('committed.txt')],
    lock: { exists: true, ageSeconds: 3 * 60 * 60 + 5, reason: null },
    posts: [],
    changeReads: 0,
    onPost: () => null,
  }
  vi.stubGlobal(
    'fetch',
    vi.fn((input: string | URL | Request, init?: RequestInit) => Promise.resolve(answer(input instanceof Request ? input.url : String(input), init))),
  )
})

afterEach(() => {
  vi.unstubAllGlobals()
})

describe('picking a file in Git Changes', () => {
  it.each([
    ['staged.txt', /modified/],
    ['both.txt', /modified/],
    ['folder/new.txt', /new/],
    ['nested/', /new/],
  ])('shows the diff of %s from another tab', async (path, word) => {
    const panel = await openWorkspace()
    fireEvent.click(screen.getByRole('tab', { name: 'Terminal' }))
    const [button] = await within(panel).findAllByRole('button', { name: new RegExp(`^${path}, ${word.source}`) })

    fireEvent.click(button!)

    expect(screen.getByRole('tab', { name: /^Changes/ })).toHaveAttribute('aria-selected', 'true')
    const clean = path.replace(/\/$/, '')
    expect(await screen.findByRole('button', { name: `Collapse ${clean}` }, { timeout: 5000 })).toBeInTheDocument()
    await waitFor(() => expect(button).toHaveAttribute('aria-current', 'true'))
    expect(screen.queryByTestId('diff-missing-file')).not.toBeInTheDocument()
  })

  it('opens the main pane when it is closed', async () => {
    const panel = await openWorkspace()
    fireEvent.click(screen.getByRole('button', { name: 'Toggle main pane' }))
    expect(screen.queryByRole('tab', { name: /^Changes/ })).not.toBeInTheDocument()

    fireEvent.click(await row(panel, 'staged.txt', /modified/))

    expect(await screen.findByRole('button', { name: 'Collapse staged.txt' })).toBeInTheDocument()
  })

  it('switches between uncommitted files and the branch when the file is in the other view', async () => {
    const panel = await openWorkspace()
    fireEvent.click(screen.getByRole('button', { name: 'Show: Uncommitted changes' }))
    fireEvent.click(screen.getByRole('option', { name: 'Branch against base' }))

    fireEvent.click(await row(panel, 'committed.txt', /modified/))
    expect(await screen.findByRole('button', { name: 'Collapse committed.txt' })).toBeInTheDocument()

    fireEvent.click(await row(panel, 'staged.txt', /modified/))
    expect(await screen.findByRole('button', { name: 'Collapse staged.txt' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Show: Uncommitted changes' })).toBeInTheDocument()
  })

  it('reads the diffs once more and then shows a file that was too new', async () => {
    const late = server.current.pop()!
    const panel = await openWorkspace()
    fireEvent.click(await row(panel, 'staged.txt', /modified/))
    await screen.findByRole('button', { name: 'Collapse staged.txt' })
    server.current.push(late)

    fireEvent.click(await row(panel, 'nested/', /new/))

    expect(await screen.findByRole('button', { name: 'Collapse nested' })).toBeInTheDocument()
    expect(screen.queryByTestId('diff-missing-file')).not.toBeInTheDocument()
  })

  it('says why a file has no diff after one more read', async () => {
    server.current = server.current.filter((f) => f.path !== 'both.txt')
    const panel = await openWorkspace()
    const [both] = await within(panel).findAllByRole('button', { name: /^both\.txt, modified/ })
    fireEvent.click(await row(panel, 'staged.txt', /modified/))
    await screen.findByRole('button', { name: 'Collapse staged.txt' })
    const reads = server.changeReads

    fireEvent.click(both!)

    expect(await screen.findByTestId('diff-missing-file')).toHaveTextContent(
      'The staged and unstaged edits of both.txt cancel each other out. It is the same as in the last commit.',
    )
    expect(server.changeReads).toBe(reads + 1)

    server.files = server.files.filter((f) => f.path !== 'both.txt')
    fireEvent.click(both!)
    await waitFor(() => expect(screen.getByTestId('diff-missing-file')).toHaveTextContent('both.txt has no changes any more.'))
    expect(within(panel).queryByRole('button', { name: /^both\.txt, / })).not.toBeInTheDocument()
  })

  it('also gives the reason when there is nothing else to show', async () => {
    server.files = [listed('gone.txt', 'unstaged', '.M')]
    server.current = []
    const panel = await openWorkspace()

    fireEvent.click(await row(panel, 'gone.txt', /modified/))

    expect(await screen.findByTestId('diff-missing-file', undefined, { timeout: 5000 })).toHaveTextContent('finds no difference')
  })
})

describe('the checkout picker', () => {
  it('shows only the folder name and lists the checkouts with their details', async () => {
    const panel = await openWorkspace()
    const picker = within(panel).getByRole('button', { name: 'Checkout: shop' })
    expect(picker).toHaveTextContent(/^shop$/)
    expect(within(panel).queryByRole('button', { name: 'Main' })).not.toBeInTheDocument()

    picker.focus()
    fireEvent.keyDown(picker, { key: 'ArrowDown' })
    const list = within(panel).getByRole('listbox', { name: 'Checkout' })
    const options = within(list).getAllByRole('option')
    expect(options.map((o) => o.textContent)).toEqual(['shopPROJ-1 · main', 'PROJ-2-a-long-worktree-folder-namePROJ-2 · feature/two · in use'])
    expect(options[0]).toHaveAttribute('aria-selected', 'true')
    expect(options[0]).toHaveFocus()

    fireEvent.keyDown(options[0]!, { key: 'Escape' })
    expect(within(panel).queryByRole('listbox')).not.toBeInTheDocument()
    expect(picker).toHaveFocus()
    expect(screen.getByRole('dialog')).toBeInTheDocument()

    fireEvent.click(picker)
    fireEvent.keyDown(document.activeElement!, { key: 'ArrowDown' })
    expect(within(panel).getAllByRole('option')[1]).toHaveFocus()
    fireEvent.keyDown(document.activeElement!, { key: 'Enter' })

    // The panel is drawn again for the other checkout, and the keyboard stays on the picker.
    const next = screen.getByRole('button', { name: `Checkout: ${linked.name}` })
    expect(next).toHaveFocus()
    fireEvent.click(await screen.findByRole('button', { name: 'Main' }))
    expect(screen.getByRole('button', { name: 'Checkout: shop' })).toBeInTheDocument()
  })

  it('is plain text when there is nothing to choose', async () => {
    server.checkouts = [primary]
    const panel = await openWorkspace()

    expect(within(panel).queryByRole('button', { name: /^Checkout/ })).not.toBeInTheDocument()
    expect(within(panel).getByTitle(primary.path)).toHaveTextContent('Checkout: shop')
  })
})

describe('a locked index', () => {
  const locked = () => Response.json({ error: 'An index.lock file blocks Git in shop.', code: 'index_locked', detail: null }, { status: 409 })

  it('is removed only after a confirmation that names the checkout and the age', async () => {
    server.onPost = (action) => (action === 'stage' ? locked() : null)
    const panel = await openWorkspace()
    fireEvent.click(await within(panel).findByRole('button', { name: 'Stage folder/new.txt' }))
    expect(await within(panel).findByText('The lock is 3 hours old.')).toBeInTheDocument()

    fireEvent.click(within(panel).getByRole('button', { name: 'Remove lock' }))
    const dialog = screen.getByRole('alertdialog', { name: 'Remove the Git lock?' })
    expect(dialog).toHaveTextContent('index.lock in shop is 3 hours old.')
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus()
    expect(server.posts.map((p) => p.action)).toEqual(['stage'])

    fireEvent.click(within(dialog).getByRole('button', { name: 'Remove lock' }))
    expect(await within(panel).findByText('Removed the lock. Try your last action again.')).toBeInTheDocument()
    expect(server.posts.map((p) => p.action)).toEqual(['stage', 'remove-lock'])
  })

  it('cannot be removed while the server sees a reason against it', async () => {
    server.onPost = (action) => (action === 'stage' ? locked() : null)
    server.lock = { exists: true, ageSeconds: 5, reason: 'The lock is only 5 seconds old.' }
    const panel = await openWorkspace()
    fireEvent.click(await within(panel).findByRole('button', { name: 'Stage folder/new.txt' }))

    expect(await within(panel).findByText('The lock is only 5 seconds old.')).toBeInTheDocument()
    expect(within(panel).queryByRole('button', { name: 'Remove lock' })).not.toBeInTheDocument()

    server.lock = { exists: true, ageSeconds: 61, reason: null }
    fireEvent.click(within(panel).getByRole('button', { name: 'Check again' }))
    expect(await within(panel).findByRole('button', { name: 'Remove lock' })).toBeInTheDocument()
  })
})

describe('undoing changes', () => {
  it('asks first, starts on Cancel and sends only the file of that row', async () => {
    const panel = await openWorkspace()
    const section = await within(panel).findByRole('region', { name: 'Changes' })
    fireEvent.click(within(section).getByRole('button', { name: 'Undo changes in both.txt' }))

    const dialog = screen.getByRole('alertdialog', { name: 'Undo the changes in this file?' })
    expect(dialog).toHaveTextContent('1 file in shop:')
    expect(dialog).toHaveTextContent('both.txt')
    expect(dialog).toHaveTextContent('This cannot be undone. Staged changes stay.')
    expect(within(dialog).getByRole('button', { name: 'Cancel' })).toHaveFocus()
    fireEvent.click(within(dialog).getByRole('button', { name: 'Cancel' }))
    expect(server.posts).toEqual([])

    fireEvent.click(within(section).getByRole('button', { name: 'Undo changes in both.txt' }))
    fireEvent.click(screen.getByRole('button', { name: 'Undo changes' }))
    expect(await within(panel).findByText('Undid the changes in both.txt.')).toBeInTheDocument()
    expect(server.posts).toEqual([{ action: 'discard', body: { paths: ['both.txt'], includeStaged: false } }])
  })

  it('discards every unstaged and new file except nested repositories', async () => {
    const panel = await openWorkspace()
    expect(await within(panel).findByRole('button', { name: 'Undo changes in nested/' })).toHaveAttribute('aria-disabled', 'true')
    const section = within(panel).getByRole('region', { name: 'Changes' })
    fireEvent.click(within(section).getByRole('button', { name: 'Undo all changes' }))
    const dialog = screen.getByRole('alertdialog', { name: 'Undo the changes in 2 files?' })
    expect(dialog).toHaveTextContent('2 files in shop:')
    expect(dialog).toHaveTextContent('1 new file will move to the Recycle Bin.')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Undo changes' }))

    await waitFor(() => expect(server.posts).toHaveLength(1))
    expect([...(server.posts[0]!.body.paths as string[])].sort()).toEqual(['both.txt', 'folder/new.txt'])
  })

  it('takes staged files back to the last commit', async () => {
    const panel = await openWorkspace()
    const section = await within(panel).findByRole('region', { name: 'Staged changes' })
    fireEvent.click(within(section).getByRole('button', { name: 'Undo changes in staged.txt' }))
    const dialog = screen.getByRole('alertdialog', { name: 'Undo the changes in this file?' })
    expect(dialog).toHaveTextContent('Staged changes go too.')
    fireEvent.click(within(dialog).getByRole('button', { name: 'Undo changes' }))

    await waitFor(() => expect(server.posts).toEqual([{ action: 'discard', body: { paths: ['staged.txt'], includeStaged: true } }]))
  })

  it('stays available while an agent works in the checkout, and says that the agent can write again', async () => {
    await openWorkspace()
    act(() => selectCheckout('t1', linked.id))

    await screen.findByText('A session is working here.')
    const section = await screen.findByRole('region', { name: 'Changes' })
    const undo = within(section).getByRole('button', { name: 'Undo all changes' })
    expect(undo).not.toHaveAttribute('aria-disabled')
    expect(within(section).getByRole('button', { name: 'Stage all' })).toHaveAttribute('aria-disabled', 'true')
    fireEvent.click(undo)
    expect(screen.getByRole('alertdialog')).toHaveTextContent('A session is working here. It can write these files again.')
  })

  it('undoes one file or every file from the diff itself', async () => {
    await openWorkspace()
    fireEvent.click(screen.getByRole('tab', { name: /^Changes/ }))
    const feed = await screen.findByRole('toolbar', { name: 'All changes' })
    fireEvent.click(within(feed).getByRole('button', { name: 'Undo all' }))
    expect(screen.getByRole('alertdialog')).toHaveTextContent('Staged changes go too.')
    fireEvent.click(screen.getByRole('button', { name: 'Cancel' }))

    const card = screen.getAllByRole('region', { name: /^Diff of / })[0]!
    fireEvent.click(within(card).getByRole('button', { name: /^Undo changes in / }))
    fireEvent.click(within(screen.getByRole('alertdialog', { name: 'Undo the changes in this file?' })).getByRole('button', { name: 'Undo changes' }))
    await waitFor(() => expect(server.posts).toHaveLength(1))
    expect(server.posts[0]!.body.includeStaged).toBe(true)
  })
})
