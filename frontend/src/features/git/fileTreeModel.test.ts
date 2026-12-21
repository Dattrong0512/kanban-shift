import { describe, expect, it } from 'vitest'
import {
  buildFileTree,
  filterFileTree,
  getExpandedPathsForSearch,
  shouldAutoCollapse,
  sortDiffs,
  type FileTreeNode,
} from './fileTreeModel'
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
    patch: null,
    ...overrides,
  }
}

function collectLeafPaths(nodes: readonly FileTreeNode[]): string[] {
  const out: string[] = []

  for (const node of nodes) {
    if (node.kind === 'folder') {
      out.push(...collectLeafPaths(node.children))
    } else {
      out.push(node.path)
    }
  }

  return out
}

describe('fileTreeModel', () => {
  it('sorts diffs folder-first alphabetically in exact parity with buildFileTree traversal', () => {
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
    const tree = buildFileTree(input)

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
    expect(collectLeafPaths(tree)).toEqual(expectedOrder)
  })

  it('aggregates fileCount, additions, and deletions on folder nodes', () => {
    const tree = buildFileTree([
      makeFile('src/a.ts', { additions: 10, deletions: 4 }),
      makeFile('src/nested/b.ts', { additions: 3, deletions: 1 }),
    ])

    expect(tree).toHaveLength(1)
    const srcFolder = tree[0]!
    expect(srcFolder.kind).toBe('folder')

    if (srcFolder.kind === 'folder') {
      expect(srcFolder.name).toBe('src')
      expect(srcFolder.fileCount).toBe(2)
      expect(srcFolder.additions).toBe(13)
      expect(srcFolder.deletions).toBe(5)
      expect(srcFolder.children[0]?.kind).toBe('folder')
      expect(srcFolder.children[1]?.kind).toBe('file')
    }
  })

  it('computes expanded ancestor folder paths for search queries and prunes non-matching folders', () => {
    const tree = buildFileTree([
      makeFile('docs/api/overview.md'),
      makeFile('src/features/git/FileTree.tsx'),
      makeFile('src/features/chat/ChatStream.tsx'),
      makeFile('README.md'),
    ])

    expect(getExpandedPathsForSearch(tree, '')).toEqual(new Set())
    expect(getExpandedPathsForSearch(tree, 'filetree')).toEqual(
      new Set(['src', 'src/features', 'src/features/git']),
    )

    const filtered = filterFileTree(tree, 'filetree')
    expect(collectLeafPaths(filtered)).toEqual(['src/features/git/FileTree.tsx'])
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
