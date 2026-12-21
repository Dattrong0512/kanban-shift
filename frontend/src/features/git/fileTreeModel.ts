import type { WorkspaceFileChangeDto } from './gitApi'

export interface FileTreeFolderNode {
  kind: 'folder'
  name: string
  path: string
  depth: number
  fileCount: number
  additions: number
  deletions: number
  children: FileTreeNode[]
}

export interface FileTreeFileNode {
  kind: 'file'
  name: string
  path: string
  depth: number
  file: WorkspaceFileChangeDto
}

export type FileTreeNode = FileTreeFolderNode | FileTreeFileNode

export const AUTO_COLLAPSE_LINE_THRESHOLD = 800

function normalizeTreePath(path: string): string {
  return path.replace(/\\/g, '/').replace(/^\/+|\/+$/g, '')
}

function compareSegments(a: string, b: string): number {
  const lowerA = a.toLowerCase()
  const lowerB = b.toLowerCase()

  if (lowerA !== lowerB) {
    return lowerA.localeCompare(lowerB, undefined, { numeric: true })
  }

  return a.localeCompare(b, undefined, { numeric: true })
}

/**
 * Folder-first alphabetical comparator matching VS Code / FileTree traversal order:
 * at every directory level, subdirectories sort alphabetically before files.
 */
export function comparePathsFolderFirst(pathA: string, pathB: string): number {
  const normA = normalizeTreePath(pathA)
  const normB = normalizeTreePath(pathB)
  const segsA = normA.length > 0 ? normA.split('/') : []
  const segsB = normB.length > 0 ? normB.split('/') : []
  const limit = Math.min(segsA.length, segsB.length)

  for (let i = 0; i < limit; i += 1) {
    const aIsFolder = i < segsA.length - 1
    const bIsFolder = i < segsB.length - 1

    if (aIsFolder !== bIsFolder) {
      return aIsFolder ? -1 : 1
    }

    const cmp = compareSegments(segsA[i]!, segsB[i]!)

    if (cmp !== 0) {
      return cmp
    }
  }

  if (segsA.length !== segsB.length) {
    return segsA.length - segsB.length
  }

  return pathA.localeCompare(pathB)
}

/** Returns a new array sorted in folder-first alphabetical order so FileTree and MultiFileDiffFeed stay aligned. */
export function sortDiffs<T extends { path: string }>(files: readonly T[]): T[] {
  return [...files].sort((a, b) => comparePathsFolderFirst(a.path, b.path))
}

/** Returns true when a file card should start collapsed by default to keep the feed scannable. */
export function shouldAutoCollapse(file: WorkspaceFileChangeDto): boolean {
  if (file.status === 'deleted' || file.status === 'renamed') {
    return true
  }

  if (file.binary || file.contentOmitted) {
    return true
  }

  if (file.additions + file.deletions > AUTO_COLLAPSE_LINE_THRESHOLD) {
    return true
  }

  return false
}

interface MutableFolder {
  name: string
  path: string
  folders: Map<string, MutableFolder>
  files: WorkspaceFileChangeDto[]
}

function finalizeFolder(folder: MutableFolder, depth: number): FileTreeFolderNode {
  const subFolders = [...folder.folders.values()]
    .sort((a, b) => compareSegments(a.name, b.name))
    .map((sub) => finalizeFolder(sub, depth + 1))

  const fileNodes: FileTreeFileNode[] = [...folder.files]
    .sort((a, b) => {
      const nameA = normalizeTreePath(a.path).split('/').at(-1) ?? a.path
      const nameB = normalizeTreePath(b.path).split('/').at(-1) ?? b.path
      const cmp = compareSegments(nameA, nameB)
      return cmp !== 0 ? cmp : a.path.localeCompare(b.path)
    })
    .map((file) => {
      const normalized = normalizeTreePath(file.path)
      const name = normalized.split('/').at(-1) ?? file.path
      return {
        kind: 'file',
        name,
        path: file.path,
        depth,
        file,
      }
    })

  const children: FileTreeNode[] = [...subFolders, ...fileNodes]
  let fileCount = fileNodes.length
  let additions = 0
  let deletions = 0

  for (const sub of subFolders) {
    fileCount += sub.fileCount
    additions += sub.additions
    deletions += sub.deletions
  }

  for (const node of fileNodes) {
    additions += node.file.additions
    deletions += node.file.deletions
  }

  return {
    kind: 'folder',
    name: folder.name,
    path: folder.path,
    depth: Math.max(0, depth - 1),
    fileCount,
    additions,
    deletions,
    children,
  }
}

/** Builds a nested folder-first tree whose depth-first leaf traversal matches `sortDiffs(files)`. */
export function buildFileTree(files: readonly WorkspaceFileChangeDto[]): FileTreeNode[] {
  const root: MutableFolder = {
    name: '',
    path: '',
    folders: new Map(),
    files: [],
  }

  for (const file of files) {
    const normalized = normalizeTreePath(file.path)

    if (!normalized) {
      continue
    }

    const segments = normalized.split('/')

    if (segments.length === 1) {
      root.files.push(file)
      continue
    }

    let current = root
    let prefix = ''

    for (let i = 0; i < segments.length - 1; i += 1) {
      const seg = segments[i]!
      prefix = prefix ? `${prefix}/${seg}` : seg
      let next = current.folders.get(seg)

      if (!next) {
        next = {
          name: seg,
          path: prefix,
          folders: new Map(),
          files: [],
        }
        current.folders.set(seg, next)
      }

      current = next
    }

    current.files.push(file)
  }

  return finalizeFolder(root, 0).children
}

/** Collects every folder path in a file tree. */
export function collectFileTreeFolderPaths(nodes: readonly FileTreeNode[]): string[] {
  const out: string[] = []

  for (const node of nodes) {
    if (node.kind === 'folder') {
      out.push(node.path)
      out.push(...collectFileTreeFolderPaths(node.children))
    }
  }

  return out
}

/** Filters a file tree by a case-insensitive substring query against full path or filename, pruning empty folders. */
export function filterFileTree(nodes: readonly FileTreeNode[], query: string): FileTreeNode[] {
  const needle = query.trim().toLowerCase()

  if (!needle) {
    return [...nodes]
  }

  const out: FileTreeNode[] = []

  for (const node of nodes) {
    if (node.kind === 'file') {
      const matchesPath = node.path.toLowerCase().includes(needle)
      const matchesOldPath = node.file.oldPath ? node.file.oldPath.toLowerCase().includes(needle) : false

      if (matchesPath || matchesOldPath) {
        out.push(node)
      }

      continue
    }

    const filteredChildren = filterFileTree(node.children, needle)

    if (filteredChildren.length > 0) {
      let fileCount = 0
      let additions = 0
      let deletions = 0

      for (const child of filteredChildren) {
        if (child.kind === 'folder') {
          fileCount += child.fileCount
          additions += child.additions
          deletions += child.deletions
        } else {
          fileCount += 1
          additions += child.file.additions
          deletions += child.file.deletions
        }
      }

      out.push({
        ...node,
        fileCount,
        additions,
        deletions,
        children: filteredChildren,
      })
    }
  }

  return out
}

/**
 * Returns the set of folder paths that must be expanded to reveal all search matches.
 * Returns an empty set when the query is blank.
 */
export function getExpandedPathsForSearch(nodes: readonly FileTreeNode[], query: string): Set<string> {
  const needle = query.trim().toLowerCase()
  const expanded = new Set<string>()

  if (!needle) {
    return expanded
  }

  const visit = (list: readonly FileTreeNode[]): boolean => {
    let anyMatch = false

    for (const node of list) {
      if (node.kind === 'file') {
        const matchesPath = node.path.toLowerCase().includes(needle)
        const matchesOldPath = node.file.oldPath ? node.file.oldPath.toLowerCase().includes(needle) : false

        if (matchesPath || matchesOldPath) {
          anyMatch = true
        }

        continue
      }

      const childMatched = visit(node.children)

      if (childMatched) {
        expanded.add(node.path)
        anyMatch = true
      }
    }

    return anyMatch
  }

  visit(nodes)
  return expanded
}
