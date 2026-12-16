import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it } from 'vitest'
import { DiffView, parsePatch, toSplit } from './DiffView'

const patch = ['diff --git a/a.txt b/a.txt', 'index 1..2 100644', '--- a/a.txt', '+++ a/a.txt', '@@ -1,3 +1,3 @@', ' one', '-two', '+TWO', ' three', ''].join('\n')

describe('DiffView', () => {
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
})
