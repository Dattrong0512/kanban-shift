import { describe, expect, it } from 'vitest'
import {
  WORD_DIFF_ADD_CLASS,
  WORD_DIFF_DEL_CLASS,
  computeWordDiff,
  mergeSyntaxAndWordDiff,
} from './wordDiff'

describe('wordDiff', () => {
  it('exposes CSS-variable word highlight classes with no raw colors', () => {
    expect(WORD_DIFF_ADD_CLASS).toContain('bg-[var(--diff-add-word)]')
    expect(WORD_DIFF_DEL_CLASS).toContain('bg-[var(--diff-del-word)]')
  })

  it('returns unchanged segments for identical lines', () => {
    const result = computeWordDiff('const count = 1', 'const count = 1')
    expect(result.oldSegments).toEqual([{ text: 'const count = 1', changed: false }])
    expect(result.newSegments).toEqual([{ text: 'const count = 1', changed: false }])
  })

  it('highlights only changed tokens while keeping shared prefix and suffix unchanged', () => {
    const result = computeWordDiff('const total = oldCount + 1', 'const total = newCount + 1')

    expect(result.oldSegments).toEqual([
      { text: 'const total = ', changed: false },
      { text: 'oldCount', changed: true },
      { text: ' + 1', changed: false },
    ])
    expect(result.newSegments).toEqual([
      { text: 'const total = ', changed: false },
      { text: 'newCount', changed: true },
      { text: ' + 1', changed: false },
    ])
  })

  it('supports pure insertions and pure deletions inside a line', () => {
    const inserted = computeWordDiff('function run() {}', 'async function run() {}')
    expect(inserted.oldSegments).toEqual([{ text: 'function run() {}', changed: false }])
    expect(inserted.newSegments).toEqual([
      { text: 'async ', changed: true },
      { text: 'function run() {}', changed: false },
    ])

    const deleted = computeWordDiff('export const x = 1', 'const x = 1')
    expect(deleted.oldSegments).toEqual([
      { text: 'export ', changed: true },
      { text: 'const x = 1', changed: false },
    ])
    expect(deleted.newSegments).toEqual([{ text: 'const x = 1', changed: false }])
  })

  it('respects ignoreWhitespace when only indentation or spacing differs', () => {
    const ignored = computeWordDiff('  const a = 1', '    const   a = 1', true)
    expect(ignored.oldSegments.every((seg) => !seg.changed)).toBe(true)
    expect(ignored.newSegments.every((seg) => !seg.changed)).toBe(true)

    const sensitive = computeWordDiff('  const a = 1', '    const   a = 1', false)
    expect(sensitive.oldSegments.some((seg) => seg.changed)).toBe(true)
    expect(sensitive.newSegments.some((seg) => seg.changed)).toBe(true)
  })

  it('degrades safely on oversized minified lines without losing line content', () => {
    const oldLine = Array.from({ length: 300 }, (_, i) => `a${i}`).join(',')
    const newLine = Array.from({ length: 300 }, (_, i) => `b${i}`).join(',')
    const result = computeWordDiff(oldLine, newLine)

    expect(result.oldSegments.map((s) => s.text).join('')).toBe(oldLine)
    expect(result.newSegments.map((s) => s.text).join('')).toBe(newLine)
    expect(result.oldSegments.some((s) => s.changed)).toBe(true)
    expect(result.newSegments.some((s) => s.changed)).toBe(true)
  })

  it('intersects syntax tokens and word diff segments preserving exact characters', () => {
    const syntax = [
      { text: 'const', className: 'hljs-keyword' },
      { text: ' value = ', className: null },
      { text: '"hello world"', className: 'hljs-string' },
    ]
    const word = [
      { text: 'const value = "hello ', changed: false },
      { text: 'world', changed: true },
      { text: '"', changed: false },
    ]

    const merged = mergeSyntaxAndWordDiff(syntax, word)
    expect(merged).toEqual([
      { text: 'const', syntaxClass: 'hljs-keyword', changed: false },
      { text: ' value = ', syntaxClass: null, changed: false },
      { text: '"hello ', syntaxClass: 'hljs-string', changed: false },
      { text: 'world', syntaxClass: 'hljs-string', changed: true },
      { text: '"', syntaxClass: 'hljs-string', changed: false },
    ])
  })
})
