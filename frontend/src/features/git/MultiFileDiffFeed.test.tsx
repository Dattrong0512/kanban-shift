import { diffLines, diffRoots, drawnLines } from '../../test/diffText'
import { ApiError } from '../../lib/api'
import { changeFileEdit, resetFileEdits } from './fileEdits'
import { gitStage } from './gitApi'
import { pathsOf } from './GitFileList'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { createRef } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  MultiFileDiffFeed,
  type MultiFileDiffFeedHandle,
} from './MultiFileDiffFeed'
import { resetDiffStore, resetDiffViewPrefs } from './diffStore'
import { resetOpenApps } from './OpenWith'
import type { WorkspaceChangesDto, WorkspaceFileChangeDto } from './gitApi'

function makeFile(
  path: string,
  overrides: Partial<WorkspaceFileChangeDto> = {},
): WorkspaceFileChangeDto {
  return {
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
    oldContent: 'const count = 1\n',
    newContent: 'const count = 2\n',
    ...overrides,
  }
}

function makeChanges(files: WorkspaceFileChangeDto[]): WorkspaceChangesDto {
  let totalAdditions = 0
  let totalDeletions = 0

  for (const file of files) {
    totalAdditions += file.additions
    totalDeletions += file.deletions
  }

  return {
    mode: 'current',
    baseRef: 'HEAD',
    mergeBaseSha: null,
    headSha: 'abc1234',
    generation: 1,
    totalFiles: files.length,
    totalAdditions,
    totalDeletions,
    contentBudgetBytes: 8 * 1024 * 1024,
    contentUsedBytes: 1024,
    files,
  }
}

const nativeScrollTo = HTMLElement.prototype.scrollTo

/** jsdom has no layout: gives every file card a height and lets the 700 px high feed scroll. */
function stubLayout(cardHeight: number, contentHeight: number): void {
  vi.spyOn(HTMLElement.prototype, 'offsetHeight', 'get').mockImplementation(function (this: HTMLElement) {
    return this.dataset.diffFile ? cardHeight : 0
  })
  vi.spyOn(HTMLElement.prototype, 'scrollHeight', 'get').mockReturnValue(contentHeight)
  vi.spyOn(HTMLElement.prototype, 'clientHeight', 'get').mockReturnValue(700)
  HTMLElement.prototype.scrollTo = function (this: HTMLElement, options?: ScrollToOptions | number) {
    const top = typeof options === 'object' ? (options.top ?? 0) : 0

    // Like a browser: no scroll event when nothing moves.
    if (top !== this.scrollTop) {
      this.scrollTop = top
      fireEvent.scroll(this)
    }
  } as typeof HTMLElement.prototype.scrollTo
}

afterEach(() => {
  HTMLElement.prototype.scrollTo = nativeScrollTo
  cleanup()
  resetDiffStore()
  resetDiffViewPrefs()
  resetFileEdits()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('MultiFileDiffFeed', () => {
  it('renders a calm centered "No changes yet" empty state when 0 files changed', () => {
    render(<MultiFileDiffFeed viewKey="t-empty" changes={makeChanges([])} />)

    const empty = screen.getByTestId('diff-feed-empty')
    expect(empty).toHaveClass('bg-surface')
    expect(screen.getByText('No changes yet')).toBeInTheDocument()
  })

  it('shows one file at a time, and stages and stashes all of them', async () => {
    const onStageAll = vi.fn()
    const onStash = vi.fn(async () => 'The workspace is busy.')
    render(
      <MultiFileDiffFeed viewKey="t-one" changes={makeChanges([makeFile('a.ts'), makeFile('b.ts'), makeFile('c.ts')])} onStageAll={onStageAll} onStash={onStash} />,
    )
    fireEvent.click(screen.getByRole('button', { name: 'Show only b.ts' }))
    expect(screen.getByRole('region', { name: 'Diff of b.ts' })).toBeInTheDocument()
    expect(screen.queryByRole('region', { name: 'Diff of a.ts' })).toBeNull()
    expect(screen.getByText('2 of 3')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Next file' }))
    expect(screen.getByRole('region', { name: 'Diff of c.ts' })).toBeInTheDocument()
    expect(screen.getByRole('button', { name: 'Next file' })).toBeDisabled()

    fireEvent.click(screen.getByRole('button', { name: 'Stage all' }))
    await waitFor(() => expect(onStageAll).toHaveBeenCalledTimes(1))
    expect(onStageAll.mock.calls[0]![0]).toHaveLength(3)
    fireEvent.click(screen.getByRole('button', { name: 'Stash' }))
    expect(await screen.findByRole('alert')).toHaveTextContent('The workspace is busy.')

    fireEvent.click(screen.getByRole('button', { name: 'All files' }))
    expect(screen.getByRole('region', { name: 'Diff of a.ts' })).toBeInTheDocument()
  })

  it('opens a file in an application of this computer', async () => {
    resetOpenApps()
    vi.stubGlobal('fetch', vi.fn(async () => Response.json([{ id: 'vscode', name: 'Visual Studio Code' }, { id: 'choose', name: 'Choose an application…' }])))
    const onOpenWith = vi.fn(async () => undefined)
    render(<MultiFileDiffFeed viewKey="t-open" changes={makeChanges([makeFile('a.ts'), makeFile('gone.ts', { status: 'deleted' })])} onOpenWith={onOpenWith} />)
    expect(screen.queryByRole('combobox', { name: 'Open gone.ts with' })).toBeNull()
    await screen.findByRole('option', { name: 'Visual Studio Code' })
    fireEvent.change(screen.getByRole('combobox', { name: 'Open a.ts with' }), { target: { value: 'vscode' } })
    expect(onOpenWith).toHaveBeenCalledWith('a.ts', 'vscode')
  })

  it('stacks changed files in folder-first order with sticky headers, Split/Unified views, syntax spans, and word-level diffs', async () => {
    const onToggleStage = vi.fn()
    const writeText = vi.fn(async () => undefined)
    vi.stubGlobal('navigator', { clipboard: { writeText } })

    const changes = makeChanges([
      makeFile('README.md', {
        oldContent: '# Old Title\n',
        newContent: '# New Title\n',
      }),
      makeFile('src/app.ts', {
        oldContent: 'const greeting = "hello old"\n',
        newContent: 'const greeting = "hello new"\n',
      }),
    ])

    const { rerender } = render(
      <MultiFileDiffFeed
        viewKey="t1"
        changes={changes}
        viewMode="split"
        onToggleStage={onToggleStage}
      />,
    )

    // Folder-first order: src/app.ts before README.md.
    const cards = screen.getAllByRole('region')
    expect(cards.map((c) => c.getAttribute('aria-label'))).toEqual([
      'Diff of src/app.ts',
      'Diff of README.md',
    ])

    // Sticky header styling and controls (parent section uses overflow-clip so sticky works).
    expect(cards[0]!).toHaveClass('overflow-clip')
    expect(cards[0]!).not.toHaveClass('overflow-hidden')
    const header = cards[0]!.querySelector('header')!
    expect(header).toHaveClass('sticky', 'top-0', 'z-10', 'min-h-[38px]', 'bg-card', 'font-mono')

    // Copy path action.
    await act(async () => {
      fireEvent.click(screen.getByRole('button', { name: 'Copy path src/app.ts' }))
      await Promise.resolve()
    })
    expect(writeText).toHaveBeenCalledWith('src/app.ts')

    // Stage checkbox callback.
    fireEvent.click(screen.getByLabelText('Stage src/app.ts'))
    expect(onToggleStage).toHaveBeenCalledWith(expect.objectContaining({ path: 'src/app.ts' }), true)

    // Split view wraps long lines, colors the code and marks the words that changed.
    const splitBody = cards[0]!.querySelector('[data-diff-mode="split"]')!
    expect(splitBody).toHaveAttribute('data-diff-wrap', 'on')
    await drawnLines(cards[0]!)
    const marked = [...diffRoots(cards[0]!)[0]!.querySelectorAll('[data-diff-span]')].map((span) => span.textContent)
    expect(marked).toEqual(['old', 'new'])

    // Switching to Unified view works cleanly.
    rerender(
      <MultiFileDiffFeed
        viewKey="t1"
        changes={changes}
        viewMode="unified"
        onToggleStage={onToggleStage}
      />,
    )
    expect(cards[0]!.querySelector('[data-diff-mode="unified"]')).toBeInTheDocument()
  })

  it('hides the lines between distant changes until the user expands them', async () => {
    const oldLines = Array.from({ length: 45 }, (_, i) => `const line${i + 1} = ${i + 1}`)
    const newLines = [...oldLines]
    newLines[1] = 'const line2 = 200'
    newLines[43] = 'const line44 = 4400'

    render(
      <MultiFileDiffFeed
        viewKey="t-hunk"
        changes={makeChanges([makeFile('src/hunks.ts', { oldContent: oldLines.join('\n') + '\n', newContent: newLines.join('\n') + '\n' })])}
        viewMode="unified"
      />,
    )

    const texts = (await drawnLines()).map((line) => line.text)
    expect(texts).toContain('const line2 = 200')
    expect(texts).not.toContain('const line22 = 22')
    fireEvent.click(diffRoots()[0]!.querySelector('[data-expand-button]')!)
    await waitFor(() => expect(diffLines().length).toBeGreaterThan(texts.length))
  })

  it('auto-collapses omitted/deleted files, supports Load full diff, and honors imperative handle methods', () => {
    const ref = createRef<MultiFileDiffFeedHandle>()
    const onLoadFullDiff = vi.fn()

    const changes = makeChanges([
      makeFile('src/normal.ts'),
      makeFile('src/huge.ts', {
        contentOmitted: true,
        oldContent: null,
        newContent: null,
        additions: 1200,
        deletions: 50,
      }),
      makeFile('src/deleted.ts', {
        status: 'deleted',
        oldContent: 'bye\n',
        newContent: null,
        additions: 0,
        deletions: 1,
      }),
    ])

    render(
      <MultiFileDiffFeed
        ref={ref}
        viewKey="t-ctrl"
        changes={changes}
        viewMode="unified"
        onLoadFullDiff={onLoadFullDiff}
      />,
    )

    // Normal file starts expanded; omitted and deleted files start auto-collapsed.
    expect(screen.getByRole('button', { name: 'Collapse src/normal.ts' })).toHaveAttribute('aria-expanded', 'true')
    expect(screen.getByRole('button', { name: 'Expand src/huge.ts' })).toHaveAttribute('aria-expanded', 'false')
    expect(screen.getByRole('button', { name: 'Expand src/deleted.ts' })).toHaveAttribute('aria-expanded', 'false')

    // Imperative scrollToFile expands the collapsed target file.
    act(() => {
      ref.current?.scrollToFile('src/huge.ts')
    })
    expect(screen.getByRole('button', { name: 'Collapse src/huge.ts' })).toHaveAttribute('aria-expanded', 'true')

    const loadBtn = screen.getByRole('button', { name: 'Load full diff' })
    fireEvent.click(loadBtn)
    expect(onLoadFullDiff).toHaveBeenCalledWith('src/huge.ts')

    // Collapse all collapses every file card.
    act(() => {
      ref.current?.collapseAll()
    })
    expect(screen.getByRole('button', { name: 'Expand src/normal.ts' })).toHaveAttribute('aria-expanded', 'false')

    // Expand all opens every file card.
    act(() => {
      ref.current?.expandAll()
    })
    expect(screen.getByRole('button', { name: 'Collapse src/deleted.ts' })).toHaveAttribute('aria-expanded', 'true')
  })

  it('draws only the files near the viewport and jumps to a distant one', () => {
    stubLayout(260, 80 * 272)

    const files = Array.from({ length: 80 }, (_, idx) =>
      makeFile(`src/file-${String(idx + 1).padStart(2, '0')}.ts`),
    )
    const ref = createRef<MultiFileDiffFeedHandle>()

    render(<MultiFileDiffFeed ref={ref} viewKey="t-many" changes={makeChanges(files)} viewMode="unified" />)

    const drawn = () => [...document.querySelectorAll('[data-diff-file]')].map((el) => el.getAttribute('data-diff-file'))
    expect(drawn()[0]).toBe('src/file-01.ts')
    expect(drawn().length).toBeLessThanOrEqual(8)

    act(() => {
      ref.current?.scrollToFile('src/file-80.ts')
    })
    expect(drawn()).toContain('src/file-80.ts')
    expect(drawn()).not.toContain('src/file-01.ts')
    expect(drawn().length).toBeLessThanOrEqual(12)
    expect(screen.getByTestId('multi-file-diff-feed').scrollTop).toBe(80 * 272 - 700)
  })

  it('still jumps to the right place after line wrapping was switched', () => {
    stubLayout(100, 20 * 112 + 700)
    const changes = makeChanges(Array.from({ length: 20 }, (_, idx) => makeFile(`src/file-${String(idx + 1).padStart(2, '0')}.ts`)))
    const ref = createRef<MultiFileDiffFeedHandle>()
    const { rerender } = render(<MultiFileDiffFeed ref={ref} viewKey="t-look" changes={changes} viewMode="unified" wrapText />)

    rerender(<MultiFileDiffFeed ref={ref} viewKey="t-look" changes={changes} viewMode="unified" wrapText={false} />)
    act(() => {
      ref.current?.scrollToFile('src/file-04.ts')
    })

    // Three cards of 100 px with a 12 px gap each, after 12 px of padding.
    expect(screen.getByTestId('multi-file-diff-feed').scrollTop).toBe(12 + 3 * 112)
  })

  it('shows a change that is only whitespace', async () => {
    render(
      <MultiFileDiffFeed
        viewKey="t-space"
        changes={makeChanges([makeFile('src/a.py', { oldContent: 'if x:\n  run()\n', newContent: 'if x:\n    run()\n' })])}
        viewMode="unified"
      />,
    )
    expect(await drawnLines()).toEqual([
      { type: 'context', text: 'if x:' },
      { type: 'change-deletion', text: '  run()' },
      { type: 'change-addition', text: '    run()' },
    ])
  })

  it('edits a file in place: Save sends the start text, a refusal keeps the edit, and Cancel drops it', async () => {
    const onSaveFile = vi.fn(async () => undefined as void)
    const file = makeFile('src/app.ts')
    const feed = (files: WorkspaceFileChangeDto[]) => (
      <MultiFileDiffFeed viewKey="t-edit" changes={makeChanges(files)} viewMode="unified" onSaveFile={onSaveFile} onUndo={() => undefined} />
    )
    const { rerender } = render(feed([file, makeFile('src/gone.ts', { status: 'deleted', newContent: null })]))
    expect(screen.queryByRole('button', { name: 'Edit src/gone.ts' })).not.toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Edit src/app.ts' }))
    // Undo and Edit make way for Save and Cancel.
    expect(screen.queryByRole('button', { name: 'Undo changes in src/app.ts' })).not.toBeInTheDocument()
    act(() => changeFileEdit('t-edit', 'src/app.ts', 'const count = 3\n'))
    expect(screen.getByText('Unsaved')).toBeInTheDocument()

    onSaveFile.mockRejectedValueOnce(new ApiError(409, 'It changed on disk.', 'file_changed'))
    fireEvent.keyDown(screen.getByRole('region', { name: 'Diff of src/app.ts' }), { key: 's', ctrlKey: true })
    expect(await screen.findByRole('alert')).toHaveTextContent('It changed on disk.')
    expect(onSaveFile).toHaveBeenCalledWith('src/app.ts', 'const count = 2\n', 'const count = 3\n')

    // Unsaved text is not lost by Escape, by a new version of the file, or when somebody reverts the file.
    fireEvent.keyDown(screen.getByRole('region', { name: 'Diff of src/app.ts' }), { key: 'Escape' })
    rerender(feed([]))
    expect(screen.getByRole('button', { name: 'Save src/app.ts' })).toBeInTheDocument()

    fireEvent.click(screen.getByRole('button', { name: 'Save src/app.ts' }))
    await waitFor(() => expect(screen.queryByRole('button', { name: 'Save src/app.ts' })).not.toBeInTheDocument())

    rerender(feed([file]))
    fireEvent.click(screen.getByRole('button', { name: 'Edit src/app.ts' }))
    rerender(feed([{ ...file, newContent: 'from an agent\n' }]))
    expect(screen.getByRole('alert')).toHaveTextContent('This file changed on disk while you edited it.')
    fireEvent.click(screen.getByRole('button', { name: 'Cancel editing src/app.ts' }))
    expect(screen.getByRole('button', { name: 'Edit src/app.ts' })).toBeInTheDocument()
    expect(onSaveFile).toHaveBeenCalledTimes(2)
  })

  it('stages both oldPath and path for renamed files and surfaces stage errors inline', async () => {
    const stageBodies: Array<{ paths: string[] }> = []

    vi.stubGlobal(
      'fetch',
      vi.fn((input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input)

        if (url.includes('/git/stage')) {
          stageBodies.push(JSON.parse(String(init?.body ?? '{}')) as { paths: string[] })

          if (stageBodies.length === 1) {
            return Promise.resolve(
              Response.json({
                branch: 'feat/rename',
                detached: false,
                headSha: 'abc',
                upstream: null,
                ahead: 0,
                behind: 0,
                hasCommits: true,
                files: [],
                lastFetchedAt: null,
                hasTrackedChanges: true,
                isClean: false,
              }),
            )
          }

          return Promise.resolve(
            new Response(JSON.stringify({ code: 'git_error', error: 'Index lock is held' }), {
              status: 409,
              headers: { 'Content-Type': 'application/json' },
            }),
          )
        }

        return Promise.resolve(Response.json({}))
      }),
    )

    const changes = makeChanges([
      makeFile('src/new-name.ts', {
        oldPath: 'src/old-name.ts',
        status: 'renamed',
        staged: false,
      }),
      makeFile('src/other.ts', {
        staged: false,
      }),
    ])

    render(<MultiFileDiffFeed onToggleStage={async (file) => { await gitStage("p1", pathsOf(file)) }} viewKey="t-stage" changes={changes} viewMode="split" wrapText={false} />)

    const splitEl = document.querySelector('[data-diff-mode="split"]')!
    expect(splitEl).toHaveAttribute('data-diff-wrap', 'off')

    // Staging a renamed file sends BOTH [oldPath, path].
    fireEvent.click(screen.getByLabelText('Stage src/new-name.ts'))
    await waitFor(() => expect(stageBodies).toHaveLength(1))
    expect(stageBodies[0]).toEqual({ paths: ['src/old-name.ts', 'src/new-name.ts'] })

    // A stage failure surfaces a visible dismissible error alert (no silent unhandled rejection).
    fireEvent.click(screen.getByLabelText('Stage src/other.ts'))
    const alert = await screen.findByTestId('diff-stage-error')
    expect(alert).toHaveTextContent('Index lock is held')
    fireEvent.click(screen.getByRole('button', { name: 'Dismiss stage error' }))
    expect(screen.queryByTestId('diff-stage-error')).not.toBeInTheDocument()
  })
})
