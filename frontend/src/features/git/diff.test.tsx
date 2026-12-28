import { cleanup, fireEvent, render, screen, waitFor } from '@testing-library/react'
import { afterEach, describe, expect, it, vi } from 'vitest'
import { diffRoots, drawnLines } from '../../test/diffText'
import { DiffView } from './DiffView'
import { changeStarts, countLines, diffOfFile, diffOfPatch } from './diffModel'
import { resetDiffViewPrefs } from './diffStore'
import type { WorkspaceFileChangeDto } from './gitApi'

const patch = ['diff --git a/a.txt b/a.txt', 'index 1..2 100644', '--- a/a.txt', '+++ a/a.txt', '@@ -1,3 +1,3 @@', ' one', '-two', '+TWO', ' three', ''].join('\n')

afterEach(() => {
  cleanup()
  resetDiffViewPrefs()
})

const view = (path: string, text: string) => (
  <DiffView diff={{ path, oldPath: null, binary: false, tooLarge: false, untracked: false, patch: text, lines: 9 }} />
)

describe('diffModel', () => {
  const file = (oldContent: string, newContent: string) => ({ path: 'a.txt', oldPath: null, oldContent, newContent }) as WorkspaceFileChangeDto

  it('finds the few changed lines of a very long file instead of showing it as rewritten', () => {
    const oldLines = Array.from({ length: 9000 }, (_, i) => `line ${i + 1}`)
    const newLines = oldLines.map((line, i) => (i === 10 || i === 8900 ? `${line} changed` : line))
    const diff = diffOfFile(file(oldLines.join('\n'), newLines.join('\n')))
    expect(countLines(diff)).toEqual({ additions: 2, deletions: 2 })
    expect(changeStarts(diff)).toEqual([
      { side: 'additions', line: 11 },
      { side: 'additions', line: 8901 },
    ])
  })

  it('counts a change that is only whitespace, as Git does', () => {
    expect(countLines(diffOfFile(file('if x:\n  run()\n', 'if x:\n    run()\n')))).toEqual({ additions: 1, deletions: 1 })
    expect(diffOfFile(file('same\n', 'same\n')).hunks).toHaveLength(0)
  })

  it('reads patches with and without file names, and points at removed lines when nothing replaced them', () => {
    const two = ['@@ -1,1 +1,2 @@', ' a', '+b', '@@ -9,2 +10,1 @@', '-c', ' d', ''].join('\n')
    expect(changeStarts(diffOfPatch('a.txt', two)!)).toEqual([
      { side: 'additions', line: 2 },
      { side: 'deletions', line: 9 },
    ])
    expect(diffOfPatch('a.txt', patch)?.name).toBe('a.txt')
    expect(diffOfPatch('new.txt', 'new file mode 100644\n')).toBeNull()
  })

  it('keeps lines that look like patch markers', () => {
    const tricky = ['--- a/counter.ts', '+++ b/counter.ts', '@@ -1,3 +1,3 @@', ' let counter = 0', '---counter', '+++counter', ' done', ''].join('\n')
    expect(countLines(diffOfPatch('counter.ts', tricky)!)).toEqual({ additions: 1, deletions: 1 })
  })
})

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

  it('switches between unified and split layouts and keeps the choice', async () => {
    const { container } = render(view('a.txt', patch))
    expect(screen.getByRole('button', { name: 'Split' })).toHaveAttribute('aria-pressed', 'true')
    expect(screen.getByRole('region', { name: 'Diff of a.txt' })).toBeInTheDocument()
    await drawnLines(container)
    expect(diffRoots()[0]!.querySelector('pre')).toHaveAttribute('data-diff-type', 'split')

    fireEvent.click(screen.getByRole('button', { name: 'Unified' }))
    await waitFor(() => expect(diffRoots()[0]!.querySelector('pre')).toHaveAttribute('data-diff-type', 'single'))
    expect(await drawnLines(container)).toEqual([
      { type: 'context', text: 'one' },
      { type: 'change-deletion', text: 'two' },
      { type: 'change-addition', text: 'TWO' },
      { type: 'context', text: 'three' },
    ])
    expect(screen.getByText('1 change')).toBeInTheDocument()
    expect(screen.getByText('+1')).toBeInTheDocument()
    expect(screen.getByText('−1')).toBeInTheDocument()
  })

  it('colors the code of a patch and marks the words that changed', async () => {
    const code = ['@@ -1,2 +1,2 @@', ' public sealed class Login', '-    private int Tries = 3; // old', '+    private int Tries = Limit(5); // new', ''].join('\n')
    const { container } = render(view('Login.cs', code))
    await drawnLines(container)

    await waitFor(() => expect(diffRoots()[0]!.querySelectorAll('[data-diff-span]').length).toBeGreaterThan(0), { timeout: 5000 })
    const marked = [...diffRoots()[0]!.querySelectorAll('[data-diff-span]')].map((span) => span.textContent)
    expect(marked.join(' ')).toContain('Limit(5)')
    const keyword = [...diffRoots()[0]!.querySelectorAll('[data-line] span')].find((span) => span.textContent === 'public')
    expect(keyword?.getAttribute('style')).toMatch(/#0000E0/i)
  })

  it('draws only the lines near the viewport of a very long side by side diff', async () => {
    const viewportHeight = 750
    vi.stubGlobal(
      'IntersectionObserver',
      class {
        observe() {}
        unobserve() {}
        disconnect() {}
      },
    )
    const height = vi.spyOn(Element.prototype, 'clientHeight', 'get').mockReturnValue(viewportHeight)

    try {
      const lines = Array.from({ length: 4900 }, (_, i) =>
        i % 4 === 0 ? `-const before${i} = compute(${i}, "old")` : i % 4 === 1 ? `+const after${i} = compute(${i}, "new")` : ` export const same${i} = ${i}`,
      )
      const { container } = render(view('long.ts', ['@@ -1,3675 +1,3675 @@', ...lines, ''].join('\n')))
      await drawnLines(container)
      await waitFor(() => expect(diffRoots()[0]!.querySelectorAll('[data-line] span').length).toBeGreaterThan(0), { timeout: 5000 })

      const root = diffRoots()[0]!
      expect((root.querySelectorAll('[data-line]').length / 2) * 19).toBeGreaterThan(viewportHeight)
      expect(root.querySelectorAll('*').length).toBeLessThan(1500)
    } finally {
      height.mockRestore()
      vi.unstubAllGlobals()
    }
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
})
