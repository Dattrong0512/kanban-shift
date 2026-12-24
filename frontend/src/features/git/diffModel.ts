import { parseDiffFromFile, parsePatchFiles, type FileDiffMetadata, type SelectionSide } from '@pierre/diffs'
import type { WorkspaceFileChangeDto } from './gitApi'

/** False for files that show a short notice instead of lines. */
export function hasTextDiff(file: WorkspaceFileChangeDto): boolean {
  return !file.binary && !file.contentOmitted && !file.tooLarge && file.kind !== 'nestedRepository' && file.kind !== 'directory'
}

/** Compared files, so scrolling back to one does not compare it again. */
const known = new WeakMap<WorkspaceFileChangeDto, FileDiffMetadata>()

/** The diff of a file, with every change in it, also in whitespace. */
export function diffOfFile(file: WorkspaceFileChangeDto): FileDiffMetadata {
  const cached = known.get(file)

  if (cached) {
    return cached
  }

  const diff = parseDiffFromFile(
    file.oldContent === null ? null : { name: file.oldPath ?? file.path, contents: file.oldContent },
    file.newContent === null ? null : { name: file.path, contents: file.newContent },
  )
  known.set(file, diff)
  return diff
}

/** The first file of a Git patch, or null when the patch holds no lines. */
export function diffOfPatch(path: string, patch: string): FileDiffMetadata | null {
  // Some patches come without file names. The name decides the language.
  const start = patch.search(/^(?:diff --git |--- )/m)
  const complete = start >= 0 ? patch : `--- a/${path}\n+++ b/${path}\n${patch}`
  const diff = parsePatchFiles(complete)[0]?.files[0]
  return diff && diff.hunks.length > 0 ? { ...diff, name: path } : null
}

export interface ChangeStart {
  line: number
  side: SelectionSide
}

/** The first line of every place that changed, from top to bottom. */
export function changeStarts(diff: FileDiffMetadata): ChangeStart[] {
  return diff.hunks.flatMap((hunk) =>
    hunk.hunkContent
      .filter((content) => content.type === 'change')
      .map((change): ChangeStart =>
        change.additions > 0
          ? { side: 'additions', line: hunk.additionStart + change.additionLineIndex - hunk.additionLineIndex }
          : { side: 'deletions', line: hunk.deletionStart + change.deletionLineIndex - hunk.deletionLineIndex },
      ),
  )
}

export function countLines(diff: FileDiffMetadata): { additions: number; deletions: number } {
  return {
    additions: diff.hunks.reduce((sum, hunk) => sum + hunk.additionLines, 0),
    deletions: diff.hunks.reduce((sum, hunk) => sum + hunk.deletionLines, 0),
  }
}
