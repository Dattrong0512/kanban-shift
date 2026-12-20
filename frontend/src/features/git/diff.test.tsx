import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { DiffView, parsePatch, toSplit } from './DiffView'

const patch = ['diff --git a/a.txt b/a.txt', 'index 1..2 100644', '--- a/a.txt', '+++ a/a.txt', '@@ -1,3 +1,3 @@', ' one', '-two', '+TWO', ' three', ''].join('\n')

function buildLargePatch(lineCount: number): string {
  const body = Array.from({ length: lineCount }, (_, i) => `+const line_${i + 1} = ${i + 1}`)
  return ['--- /dev/null', '+++ b/large.ts', `@@ -0,0 +1,${lineCount} @@`, ...body, ''].join('\n')
}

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
    expect(screen.getByRole('button', { name: 'Unified' })).toHaveAttribute('aria-pressed', 'true')
    fireEvent.click(screen.getByRole('button', { name: 'Split' }))
    const diff = screen.getByLabelText('Diff of a.txt')
    expect(diff).toHaveTextContent('two')
    expect(diff).toHaveTextContent('TWO')
    expect(diff.querySelectorAll('.grid-cols-2')).toHaveLength(3)
  })

  it('renders 12.5px monospace diff lines with soft 10% status tints and ink foreground', () => {
    render(<DiffView diff={{ path: 'a.txt', oldPath: null, binary: false, tooLarge: false, untracked: false, patch, lines: 9 }} />)
    const diff = screen.getByLabelText('Diff of a.txt')
    expect(diff).toHaveClass('font-mono', 'text-[12.5px]')

    const addedRow = screen.getByText('TWO').closest('div')
    expect(addedRow).toHaveClass('bg-success/10', 'text-foreground')

    const deletedRow = screen.getByText('two').closest('div')
    expect(deletedRow).toHaveClass('bg-danger/10', 'text-foreground')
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
    const firstCodeSpan = screen.getByText('const line_1 = 1')
    const fourthCodeSpan = screen.getByText('const line_4 = 4')
    const firstRow = firstCodeSpan.closest('[data-diff-row]')!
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
