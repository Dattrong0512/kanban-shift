import { fireEvent, render, screen } from '@testing-library/react'
import { describe, expect, it, vi } from 'vitest'
import { FileTree } from './FileTree'
import type { WorkspaceFileChangeDto } from './gitApi'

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
    additions: 12,
    deletions: 4,
    oldContent: 'old\n',
    newContent: 'new\n',
    patch: null,
    ...overrides,
  }
}

describe('FileTree', () => {
  it('renders calm empty state when there are no changed files', () => {
    render(<FileTree files={[]} onSelectFile={vi.fn()} />)
    expect(screen.getByText('No changes yet')).toBeInTheDocument()
  })

  it('renders folder-first rows with badges, status tones, line stats, and active row highlight', () => {
    const onSelectFile = vi.fn()
    const files = [
      makeFile('README.md', { status: 'modified', additions: 2, deletions: 1 }),
      makeFile('src/newFile.tsx', { status: 'added', additions: 30, deletions: 0 }),
      makeFile('src/removed.cs', { status: 'deleted', additions: 0, deletions: 18 }),
    ]

    render(
      <FileTree
        files={files}
        activeFilePath="src/newFile.tsx"
        onSelectFile={onSelectFile}
      />,
    )

    // Folder appears before root file.
    const rows = screen.getAllByRole('button').filter((btn) => btn.hasAttribute('data-tree-row'))
    expect(rows[0]).toHaveAttribute('data-tree-folder', 'src')
    expect(rows[1]).toHaveAttribute('data-tree-file', 'src/newFile.tsx')
    expect(rows[2]).toHaveAttribute('data-tree-file', 'src/removed.cs')
    expect(rows[3]).toHaveAttribute('data-tree-file', 'README.md')

    // Active row styling and height.
    const activeRow = rows[1]!
    expect(activeRow).toHaveClass('h-[26px]', 'bg-muted', 'ring-1', 'ring-border')
    expect(activeRow).toHaveAttribute('aria-current', 'true')

    // Added file tinted success, deleted file tinted danger + strikethrough.
    expect(screen.getByText('newFile.tsx')).toHaveClass('text-success')
    expect(screen.getByText('removed.cs')).toHaveClass('text-danger', 'line-through')

    // Language badges rendered cleanly.
    expect(activeRow.querySelector('[data-file-badge="TSX"]')).toBeInTheDocument()
    expect(rows[2]!.querySelector('[data-file-badge="CS"]')).toBeInTheDocument()
    expect(rows[3]!.querySelector('[data-file-badge="MD"]')).toBeInTheDocument()

    // Clicking a file invokes onSelectFile.
    fireEvent.click(rows[3]!)
    expect(onSelectFile).toHaveBeenCalledWith('README.md')
  })

  it('filters files via search input and auto-expands collapsed matching folders', () => {
    const files = [
      makeFile('src/features/git/MultiFileDiffFeed.tsx'),
      makeFile('docs/guide.md'),
    ]

    render(<FileTree files={files} onSelectFile={vi.fn()} />)

    // Collapse all folders first.
    fireEvent.click(screen.getByRole('button', { name: 'Collapse all folders' }))
    expect(screen.queryByText('MultiFileDiffFeed.tsx')).not.toBeInTheDocument()
    expect(screen.queryByText('guide.md')).not.toBeInTheDocument()

    // Searching auto-expands matching ancestor folders.
    const search = screen.getByPlaceholderText('Filter files...')
    fireEvent.change(search, { target: { value: 'MultiFile' } })
    expect(screen.getByText('MultiFileDiffFeed.tsx')).toBeInTheDocument()
    expect(screen.queryByText('guide.md')).not.toBeInTheDocument()

    // Non-matching search shows clear button.
    fireEvent.change(search, { target: { value: 'does-not-exist' } })
    expect(screen.getByText(/No files match/)).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Clear filter' }))
    expect((search as HTMLInputElement).value).toBe('')

    // Expand all folders restores visibility.
    fireEvent.click(screen.getByRole('button', { name: 'Expand all folders' }))
    expect(screen.getByText('MultiFileDiffFeed.tsx')).toBeInTheDocument()
    expect(screen.getByText('guide.md')).toBeInTheDocument()
  })
})
