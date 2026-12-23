import { describe, expect, it } from 'vitest'
import { shouldAutoCollapse, sortDiffs } from './diffFiles'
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
    additions: 5,
    deletions: 2,
    oldContent: 'old\n',
    newContent: 'new\n',
    ...overrides,
  }
}

describe('diffFiles', () => {
  it('sorts files alphabetically with subfolders first', () => {
    const input = [
      makeFile('README.md'),
      makeFile('src/index.ts'),
      makeFile('src/components/Button.tsx'),
      makeFile('docs/guide.md'),
      makeFile('src/app.ts'),
      makeFile('package.json'),
      makeFile('src/components/Avatar.tsx'),
    ]

    const sorted = sortDiffs(input)

    const expectedOrder = [
      'docs/guide.md',
      'src/components/Avatar.tsx',
      'src/components/Button.tsx',
      'src/app.ts',
      'src/index.ts',
      'package.json',
      'README.md',
    ]

    expect(sorted.map((f) => f.path)).toEqual(expectedOrder)
  })

  it('applies shouldAutoCollapse for deleted, renamed, binary, contentOmitted, and >800 line diffs', () => {
    expect(shouldAutoCollapse(makeFile('a.ts', { additions: 400, deletions: 400 }))).toBe(false)
    expect(shouldAutoCollapse(makeFile('a.ts', { additions: 401, deletions: 400 }))).toBe(true)
    expect(shouldAutoCollapse(makeFile('a.ts', { status: 'deleted' }))).toBe(true)
    expect(shouldAutoCollapse(makeFile('a.ts', { status: 'renamed', oldPath: 'old.ts' }))).toBe(true)
    expect(shouldAutoCollapse(makeFile('img.png', { binary: true, additions: 0, deletions: 0 }))).toBe(true)
    expect(shouldAutoCollapse(makeFile('big.ts', { contentOmitted: true, additions: 10, deletions: 10 }))).toBe(true)
    expect(shouldAutoCollapse(makeFile('new.ts', { status: 'added', additions: 50, deletions: 0 }))).toBe(false)
  })
})
