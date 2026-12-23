import { expect, it } from 'vitest'
import { buildUnifiedRows, computeFileDiff } from './diffCompute'
import type { WorkspaceFileChangeDto } from './gitApi'

it('finds the few changed lines of a very long file instead of showing it as rewritten', () => {
  const oldLines = Array.from({ length: 9000 }, (_, i) => `line ${i + 1}`)
  const newLines = oldLines.map((line, i) => (i === 10 || i === 8900 ? `${line} changed` : line))
  const file = {
    path: 'notes.txt',
    oldPath: null,
    oldContent: oldLines.join('\n'),
    newContent: newLines.join('\n'),
  } as WorkspaceFileChangeDto

  const rows = buildUnifiedRows(computeFileDiff(file), new Set())

  expect(rows.filter((row) => row.type === 'line' && row.kind === 'add')).toHaveLength(2)
  expect(rows.length).toBeLessThan(30)
})
