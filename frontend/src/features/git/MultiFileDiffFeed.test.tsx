import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { createRef } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  MultiFileDiffFeed,
  PROGRESSIVE_MOUNT_BATCH_SIZE,
  type MultiFileDiffFeedHandle,
} from './MultiFileDiffFeed'
import { clearHighlightCache, registerSyntaxHighlighter } from './diffHighlight'
import { resetDiffStore, resetDiffViewPrefs } from './diffStore'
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
    patch: null,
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

afterEach(() => {
  cleanup()
  resetDiffStore()
  resetDiffViewPrefs()
  registerSyntaxHighlighter(null)
  clearHighlightCache()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

describe('MultiFileDiffFeed', () => {
  it('renders a calm centered "No changes yet" empty state when 0 files changed', () => {
    render(<MultiFileDiffFeed ticketId="t-empty" changes={makeChanges([])} />)

    const empty = screen.getByTestId('diff-feed-empty')
    expect(empty).toHaveClass('bg-surface')
    expect(screen.getByText('No changes yet')).toBeInTheDocument()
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
        ticketId="t1"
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

    // Sticky header styling and controls.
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

    // Split view renders 2-column grid, hljs-* spans, word-diff classes, and ZERO inline style colors.
    expect(cards[0]!.querySelector('[data-diff-mode="split"]')).toBeInTheDocument()
    expect(cards[0]!.querySelector('.hljs-keyword')).toBeInTheDocument()
    expect(cards[0]!.querySelector('.bg-\\[var\\(--diff-add-word\\)\\]')).toBeInTheDocument()
    expect(cards[0]!.querySelector('.bg-\\[var\\(--diff-del-word\\)\\]')).toBeInTheDocument()
    const styledSpans = [...cards[0]!.querySelectorAll('span')].filter((el) => el.hasAttribute('style'))
    expect(styledSpans).toHaveLength(0)

    // Switching to Unified view works cleanly.
    rerender(
      <MultiFileDiffFeed
        ticketId="t1"
        changes={changes}
        viewMode="unified"
        onToggleStage={onToggleStage}
      />,
    )
    expect(cards[0]!.querySelector('[data-diff-mode="unified"]')).toBeInTheDocument()
  })

  it('groups distant changes into hunks and reveals hidden context lines when clicking "Expand N hidden lines"', () => {
    const oldLines = Array.from({ length: 25 }, (_, i) => `const line${i + 1} = ${i + 1}`)
    const newLines = [...oldLines]
    newLines[1] = 'const line2 = 200'
    newLines[23] = 'const line24 = 2400'

    const changes = makeChanges([
      makeFile('src/hunks.ts', {
        additions: 2,
        deletions: 2,
        oldContent: oldLines.join('\n') + '\n',
        newContent: newLines.join('\n') + '\n',
      }),
    ])

    render(<MultiFileDiffFeed ticketId="t-hunk" changes={changes} viewMode="unified" />)

    // Middle lines (lines 6..20 -> 15 hidden lines) are collapsed behind an Expand button.
    expect(screen.queryByText('line12')).not.toBeInTheDocument()
    const expandBtn = screen.getByRole('button', { name: /Expand \d+ hidden lines/ })
    fireEvent.click(expandBtn)

    // Clicking expands the hidden context inline.
    expect(screen.getByText(/line12/)).toBeInTheDocument()
    expect(screen.queryByRole('button', { name: /Expand \d+ hidden lines/ })).not.toBeInTheDocument()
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
        ticketId="t-ctrl"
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

  it('progressively mounts 8 files per animation frame for large change sets', async () => {
    const rafCallbacks: FrameRequestCallback[] = []
    vi.stubGlobal('requestAnimationFrame', (cb: FrameRequestCallback) => {
      rafCallbacks.push(cb)
      return rafCallbacks.length
    })
    vi.stubGlobal('cancelAnimationFrame', vi.fn())

    const files = Array.from({ length: 14 }, (_, idx) =>
      makeFile(`src/file-${String(idx + 1).padStart(2, '0')}.ts`),
    )

    render(<MultiFileDiffFeed ticketId="t-prog" changes={makeChanges(files)} viewMode="unified" />)

    // First frame exposes at most PROGRESSIVE_MOUNT_BATCH_SIZE (8) items.
    const initialCards = document.querySelectorAll('[data-diff-file]')
    expect(initialCards.length).toBeLessThanOrEqual(PROGRESSIVE_MOUNT_BATCH_SIZE)
    expect(rafCallbacks.length).toBeGreaterThan(0)

    // Flushing animation frames finishes progressive mount.
    await act(async () => {
      while (rafCallbacks.length > 0) {
        const next = rafCallbacks.shift()!
        next(16)
      }
    })

    await waitFor(() => {
      expect(document.querySelectorAll('[data-diff-file]').length).toBeGreaterThan(0)
    })
  })
})
