import { describe, expect, it } from 'vitest'
import { changeRows } from './changeTree'
import { sortDiffs } from './diffFiles'

const files = sortDiffs(['README.md', 'src/app/a.ts', 'src/app/b.ts', 'src/lib/deep/c.ts', 'docs/plans/one/d.md', 'nested/'].map((path) => ({ path })))
const shown = (closed: string[] = []) => changeRows(files, 'C:\\code\\shop', new Set(closed)).map((row) => `${'  '.repeat(row.depth)}${row.name}`)

describe('changeRows', () => {
  it('shows the repository folder first and joins folders that hold only one folder', () => {
    expect(shown()).toEqual([
      'C:\\code\\shop',
      '  docs/plans/one',
      '    d.md',
      '  src',
      '    app',
      '      a.ts',
      '      b.ts',
      '    lib/deep',
      '      c.ts',
      '  nested',
      '  README.md',
    ])
  })

  it('hides what is below a closed folder but still knows its files', () => {
    expect(shown(['src'])).toEqual(['C:\\code\\shop', '  docs/plans/one', '    d.md', '  src', '  nested', '  README.md'])
    const src = changeRows(files, 'shop', new Set(['src'])).find((row) => row.kind === 'folder' && row.path === 'src')
    expect(src?.kind === 'folder' && src.files.map((file) => file.path)).toEqual(['src/app/a.ts', 'src/app/b.ts', 'src/lib/deep/c.ts'])
    expect(changeRows([], 'shop', new Set())).toEqual([])
  })
})
