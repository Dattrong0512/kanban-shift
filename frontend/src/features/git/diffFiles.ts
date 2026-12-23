import type { WorkspaceFileChangeDto } from './gitApi'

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

/** Folder-first alphabetical order, as in VS Code: at every level, subfolders come before files. */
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

/** Returns a sorted copy. The Git panel and MultiFileDiffFeed both use it, so their files stay in the same order. */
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
