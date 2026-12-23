import { fireEvent, render, screen } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { DiffView, parsePatch, toSplit } from './DiffView'
import { resetDiffViewPrefs } from './diffStore'

const patch = ['diff --git a/a.txt b/a.txt', 'index 1..2 100644', '--- a/a.txt', '+++ a/a.txt', '@@ -1,3 +1,3 @@', ' one', '-two', '+TWO', ' three', ''].join('\n')

function buildLargePatch(lineCount: number): string {
  const body = Array.from({ length: lineCount }, (_, i) => `+const line_${i + 1} = ${i + 1}`)
  return ['--- /dev/null', '+++ b/large.ts', `@@ -0,0 +1,${lineCount} @@`, ...body, ''].join('\n')
}

afterEach(resetDiffViewPrefs)

describe('DiffView', () => {
  it('explains renames and empty files when the patch contains only headers', () => {
    const diff = { path: 'new.txt', oldPath: null, binary: false, tooLarge: false, untracked: false, lines: 2 }
    const { rerender } = render(<DiffView diff={{ ...diff, oldPath: 'old.txt', patch: 'rename from old.txt\nrename to new.txt\n' }} />)
    expect(screen.getByText('Renamed from old.txt, no content changes')).toBeInTheDocument()
    rerender(<DiffView diff={{ ...diff, untracked: true, patch: '--- /dev/null\n+++ b/new.txt\n' }} />)
    expect(screen.getByText('Empty file')).toBeInTheDocument()
    rerender(<DiffView diff={{ ...diff, patch: 'new file mode 100644\n' }} />)
    expect(screen.getByText('Empty file')).toBeInTheDocument()
  })

  it('numbers lines and pairs a replaced line with its replacement', () => {
    const lines = parsePatch(patch)
    expect(lines.map((l) => [l.kind, l.oldNo, l.newNo])).toEqual([
      ['hunk', null, null],
      ['ctx', 1, 1],
      ['del', 2, null],
      ['add', null, 2],
      ['ctx', 3, 3],
    ])
    const split = toSplit(lines)
    expect(split[2]).toEqual({ left: lines[2], right: lines[3] })
  })

  it('switches between unified and split layouts', () => {
    render(<DiffView diff={{ path: 'a.txt', oldPath: null, binary: false, tooLarge: false, untracked: false, patch, lines: 9 }} />)
    // A wide window starts side by side, and the choice is kept for the next file.
    expect(screen.getByRole('button', { name: 'Split' })).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(screen.getByRole('button', { name: 'Unified' }))
    const diff = screen.getByLabelText('Diff of a.txt')
    expect(diff.querySelector('.grid-cols-2')).toBeNull()
    fireEvent.click(screen.getByRole('button', { name: 'Split' }))
    expect(diff).toHaveTextContent('two')
    expect(diff).toHaveTextContent('TWO')
    expect(diff.querySelectorAll('.grid-cols-2')).toHaveLength(3)
  })

  it('colors changed lines over their full width, with ink foreground and a hatched gap where a side has no line', () => {
    const added = patch.replace('@@ -1,3 +1,3 @@', '@@ -1,3 +1,4 @@').replace('+TWO', '+TWO\n+more')
    render(<DiffView diff={{ path: 'a.txt', oldPath: null, binary: false, tooLarge: false, untracked: false, patch: added, lines: 9 }} />)
    const diff = screen.getByLabelText('Diff of a.txt')
    expect(diff).toHaveClass('font-mono', 'text-code')

    const addedRow = screen.getByText('TWO').closest('div')
    expect(addedRow).toHaveClass('bg-diff-add-bg', 'text-foreground')

    const deletedRow = screen.getByText('two').closest('div')
    expect(deletedRow).toHaveClass('bg-diff-del-bg', 'text-foreground')
    expect(diff.querySelectorAll('.diff-empty')).toHaveLength(1)
    expect(screen.getByText('1 change')).toBeInTheDocument()
    expect(screen.getByText('+2')).toBeInTheDocument()
    expect(screen.getByText('−1')).toBeInTheDocument()
  })

  it('colors the code of a patch and marks the words that changed', () => {
    const code = ['@@ -1,2 +1,2 @@', ' public sealed class Login', '-    private int Tries = 3; // old', '+    private int Tries = Limit(5); // new', ''].join('\n')
    render(<DiffView diff={{ path: 'Login.cs', oldPath: null, binary: false, tooLarge: false, untracked: false, patch: code, lines: 4 }} />)

    const diff = screen.getByLabelText('Diff of Login.cs')
    const classOf = (text: string) => [...diff.querySelectorAll('span')].find((span) => span.children.length === 0 && span.textContent === text)?.className
    expect(classOf('public')).toContain('hljs-keyword')
    expect(classOf('Limit')).toContain('hljs-title function_')
    expect(classOf('Limit')).toContain('--diff-add-word')
    expect(classOf('5')).toContain('hljs-number')
    expect(diff.querySelectorAll('.hljs-comment')).toHaveLength(4)
    expect([...diff.querySelectorAll('span')].filter((span) => span.hasAttribute('style'))).toHaveLength(0)
  })

  it('walks through the changes with the arrow buttons', () => {
    const shown: string[] = []
    Element.prototype.scrollIntoView = function (this: HTMLElement) {
      shown.push(this.dataset.diffRow!)
    }
    const two = ['@@ -1,1 +1,2 @@', ' a', '+b', '@@ -9,2 +10,1 @@', '-c', ' d', ''].join('\n')
    render(<DiffView diff={{ path: 'a.txt', oldPath: null, binary: false, tooLarge: false, untracked: false, patch: two, lines: 6 }} />)

    fireEvent.click(screen.getByRole('button', { name: 'Next change' }))
    fireEvent.click(screen.getByRole('button', { name: 'Next change' }))
    fireEvent.click(screen.getByRole('button', { name: 'Previous change' }))
    expect(shown).toEqual(['2', '4', '2'])
  })

  it('virtualizes a 4,900-line diff under 1,500 DOM nodes in both unified and split modes', () => {
    const bigPatch = buildLargePatch(4900)
    const { container } = render(
      <DiffView
        diff={{
          path: 'large.ts',
          oldPath: null,
          binary: false,
          tooLarge: false,
          untracked: true,
          patch: bigPatch,
          lines: 4903,
        }}
      />,
    )

    const diff = screen.getByLabelText('Diff of large.ts')
    expect(diff).toHaveAttribute('data-virtualized', 'true')
    expect(screen.getByText('const line_1 = 1')).toBeInTheDocument()

    const unifiedNodeCount = container.querySelectorAll('*').length
    expect(unifiedNodeCount).toBeLessThan(1500)

    fireEvent.click(screen.getByRole('button', { name: 'Split' }))
    const splitNodeCount = container.querySelectorAll('*').length
    expect(splitNodeCount).toBeLessThan(1500)
  })

  it('renders an inline Load anyway button for too-large diffs and invokes onLoadAnyway', () => {
    const onLoadAnyway = vi.fn()
    render(
      <DiffView
        diff={{
          path: 'huge.ts',
          oldPath: null,
          binary: false,
          tooLarge: true,
          untracked: false,
          patch: '',
          lines: 6400,
        }}
        onLoadAnyway={onLoadAnyway}
      />,
    )

    expect(screen.getByText(/too large/i)).toBeInTheDocument()
    const button = screen.getByRole('button', { name: 'Load anyway' })
    fireEvent.click(button)
    expect(onLoadAnyway).toHaveBeenCalledOnce()
  })

  it('preserves multi-line text selection across virtualized rows with non-selectable gutters', () => {
    const bigPatch = buildLargePatch(600)
    render(
      <DiffView
        diff={{
          path: 'selectable.ts',
          oldPath: null,
          binary: false,
          tooLarge: false,
          untracked: true,
          patch: bigPatch,
          lines: 603,
        }}
      />,
    )

    const diff = screen.getByLabelText('Diff of selectable.ts')
    // Row 0 is the hunk header.
    const firstRow = diff.querySelector('[data-diff-row="1"]')!
    const firstCodeSpan = [...firstRow.querySelectorAll('span')].find((span) => span.textContent === 'const')!
    const fourthCodeSpan = [...diff.querySelectorAll('[data-diff-row="4"] span')].find((span) => span.textContent === 'const')!
    const gutters = firstRow.querySelectorAll('.select-none')
    expect(gutters.length).toBeGreaterThanOrEqual(2)
    expect(firstCodeSpan).not.toHaveClass('select-none')

    // Simulate a cross-scroll copy where the original mouseDown anchor row differs from the current selection anchor.
    fireEvent.mouseDown(firstCodeSpan)
    const setData = vi.fn()
    vi.spyOn(window, 'getSelection').mockReturnValue({
      isCollapsed: false,
      anchorNode: document.createTextNode('detached'),
      focusNode: fourthCodeSpan.firstChild,
    } as unknown as Selection)

    fireEvent.copy(diff, { clipboardData: { setData } })
    expect(setData).toHaveBeenCalledWith(
      'text/plain',
      ['const line_1 = 1', 'const line_2 = 2', 'const line_3 = 3', 'const line_4 = 4'].join('\n'),
    )
    vi.restoreAllMocks()
  })
})
