import { describe, expect, it } from 'vitest'
import { parseAnsi } from './AnsiText'

describe('parseAnsi', () => {
  it('keeps SGR colour and bold as theme classes and strips every other escape', () => {
    const spans = parseAnsi('\u001b[1m\u001b[31mFAIL\u001b[0m src/a.test.ts \u001b[32m✓ 3\u001b[39m\u001b[2K\u001b]0;title\u0007 done')
    expect(spans).toEqual([
      { text: 'FAIL', tone: 'text-danger', bold: true },
      { text: ' src/a.test.ts ', tone: null, bold: false },
      { text: '✓ 3', tone: 'text-success', bold: false },
      { text: ' done', tone: null, bold: false },
    ])
  })

  it('keeps only the last state of carriage-return progress lines and skips 256/true colours', () => {
    expect(parseAnsi('10%\r50%\r100%\nnext').map((s) => s.text).join('')).toBe('100%\nnext')
    expect(parseAnsi('\u001b[38;5;196mred\u001b[38;2;1;2;3m rgb')).toEqual([
      { text: 'red', tone: null, bold: false },
      { text: ' rgb', tone: null, bold: false },
    ])
  })
})
