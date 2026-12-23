import { gitStage } from './gitApi'
import { pathsOf } from './GitFileList'
import { act, cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { createRef } from 'react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  MultiFileDiffFeed,
  ROWS_PER_BLOCK,
  type MultiFileDiffFeedHandle,
} from './MultiFileDiffFeed'
import { clearHighlightCache, highlightCodeLines, registerSyntaxHighlighter } from './diffHighlight'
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

/** Replaces the browser's observer. The returned function reports that an element came near the viewport. */
function stubIntersectionObserver(): (target: Element) => void {
  const observed = new Map<Element, () => void>()
  vi.stubGlobal(
    'IntersectionObserver',
    class {
      private readonly callback: IntersectionObserverCallback
      constructor(callback: IntersectionObserverCallback) {
        this.callback = callback
      }
      observe(target: Element) {
        observed.set(target, () => {
          this.callback(
            [{ isIntersecting: true, target } as unknown as IntersectionObserverEntry],
            this as unknown as IntersectionObserver,
          )
        })
      }
      unobserve() {}
      disconnect() {}
    },
  )
  return (target) => observed.get(target)?.()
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
  registerSyntaxHighlighter(null)
  clearHighlightCache()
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

    // Split view defaults to wrapText=true (zero silent clipping), renders 2-column grid, hljs-* spans, word-diff classes, and ZERO inline style colors.
    const splitBody = cards[0]!.querySelector('[data-diff-mode="split"]')!
    expect(splitBody).toBeInTheDocument()
    expect(splitBody).toHaveAttribute('data-diff-wrap', 'on')
    expect(cards[0]!.querySelector('.whitespace-pre-wrap')).toBeInTheDocument()
    expect(cards[0]!.querySelector('.hljs-keyword')).toBeInTheDocument()
    expect(cards[0]!.querySelector('.bg-\\[var\\(--diff-add-word\\)\\]')).toBeInTheDocument()
    expect(cards[0]!.querySelector('.bg-\\[var\\(--diff-del-word\\)\\]')).toBeInTheDocument()
    const styledSpans = [...cards[0]!.querySelectorAll('span')].filter((el) => el.hasAttribute('style'))
    expect(styledSpans).toHaveLength(0)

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

    render(<MultiFileDiffFeed viewKey="t-hunk" changes={changes} viewMode="unified" />)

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

  it('draws a long file block by block as its rows come near the viewport', () => {
    const comesNear = stubIntersectionObserver()
    const lineCount = ROWS_PER_BLOCK * 3
    const content = Array.from({ length: lineCount }, (_, i) => `const line${i + 1} = ${i + 1}`).join('\n') + '\n'

    render(
      <MultiFileDiffFeed
        viewKey="t-long"
        changes={makeChanges([
          makeFile('src/long.ts', { status: 'added', additions: lineCount, deletions: 0, oldContent: null, newContent: content }),
        ])}
        viewMode="unified"
      />,
    )

    const lines = () => document.querySelectorAll('[data-diff-line]').length
    const waiting = () => [...document.querySelectorAll<HTMLElement>('[data-diff-pending]')]
    expect(lines()).toBe(ROWS_PER_BLOCK)
    // The rows that are not drawn yet keep their place, so the scrollbar is right from the start.
    expect(waiting().map((el) => el.style.height)).toEqual(['1000px', '1000px'])

    act(() => {
      comesNear(waiting()[0]!)
    })
    expect(lines()).toBe(ROWS_PER_BLOCK * 2)
    expect(waiting()).toHaveLength(1)
    expect(screen.getByText(/line100\b/)).toBeInTheDocument()
  })

  it('keeps every "Expand hidden lines" button reachable by keyboard before its rows are drawn', () => {
    const comesNear = stubIntersectionObserver()
    // A change every 20 lines: a long file with a gap between all of them.
    const oldLines = Array.from({ length: 400 }, (_, i) => `const line${i + 1} = ${i + 1}`)
    const newLines = oldLines.map((line, i) => (i % 20 === 10 ? `${line}0` : line))

    render(
      <MultiFileDiffFeed
        viewKey="t-gaps"
        changes={makeChanges([
          makeFile('src/gaps.ts', { oldContent: oldLines.join('\n') + '\n', newContent: newLines.join('\n') + '\n' }),
        ])}
        viewMode="unified"
      />,
    )

    const buttons = () => screen.getAllByRole('button', { name: /Expand \d+ hidden lines/ })
    expect(buttons()).toHaveLength(21)

    // Drawing the rows next to a focused button must not take the focus away.
    const waiting = () => document.querySelectorAll('[data-diff-pending]')
    const button = waiting()[0]!.nextElementSibling!.querySelector('button')!
    const before = waiting().length
    button.focus()
    act(() => {
      comesNear(waiting()[0]!)
    })
    expect(waiting()).toHaveLength(before - 1)
    expect(document.activeElement).toBe(button)
  })

  it('says when only whitespace changed instead of claiming that nothing did', () => {
    render(
      <MultiFileDiffFeed
        viewKey="t-space"
        changes={makeChanges([
          makeFile('src/a.py', { oldContent: 'if x:\n  run()\n', newContent: 'if x:\n    run()\n' }),
          makeFile('src/b.py', { status: 'renamed', oldPath: 'src/old.py', oldContent: 'if x:\n  run()\n', newContent: 'if x:\n    run()\n' }),
        ])}
      />,
    )
    expect(screen.getByText('Only whitespace changed')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Expand src/b.py' }))
    expect(screen.getByText('Renamed from src/old.py, only whitespace changed')).toBeInTheDocument()
  })

  it('shows a long file at once and colors it when the background work is done', async () => {
    const requests: { id: number; path: string; lines: string[] }[] = []
    let answer: ((event: MessageEvent) => void) | undefined
    vi.stubGlobal(
      'Worker',
      class {
        addEventListener(type: string, listener: (event: MessageEvent) => void) {
          if (type === 'message') {
            answer = listener
          }
        }
        postMessage(request: { id: number; path: string; lines: string[] }) {
          requests.push(request)
        }
      },
    )
    const content = Array.from({ length: 300 }, (_, i) => `const line${i + 1} = ${i + 1}`).join('\n') + '\n'
    const feed = (newContent: string) => (
      <MultiFileDiffFeed
        viewKey="t-worker"
        changes={makeChanges([makeFile('src/big.ts', { status: 'added', oldContent: null, newContent, additions: 300, deletions: 0 })])}
        viewMode="unified"
      />
    )
    const { rerender } = render(feed(content))

    expect(screen.getByText('const line7 = 7')).toBeInTheDocument()
    expect(document.querySelector('.hljs-keyword')).toBeNull()
    expect(requests.map((r) => r.lines.length)).toEqual([0, 300])

    await act(async () => {
      for (const { id, path, lines } of requests) {
        answer?.({ data: { id, lines: highlightCodeLines(path, lines) } } as MessageEvent)
      }
    })
    expect(document.querySelector('.hljs-keyword')).toHaveTextContent('const')

    // An edit shows up at once, and the lines it did not touch keep their colors meanwhile.
    const colored = document.querySelectorAll('.hljs-keyword').length
    rerender(feed(content.replace('const line7 = 7', 'let edited = 7')))
    expect(screen.getByText('let edited = 7')).toBeInTheDocument()
    expect(document.querySelectorAll('.hljs-keyword')).toHaveLength(colored - 1)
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

    // With wrapText=false, Split view switches to overflow-x-auto horizontal scrolling without overflow-hidden clipping.
    const splitEl = document.querySelector('[data-diff-mode="split"]')!
    expect(splitEl).toHaveAttribute('data-diff-wrap', 'off')
    expect(splitEl.parentElement).toHaveClass('overflow-x-auto')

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
