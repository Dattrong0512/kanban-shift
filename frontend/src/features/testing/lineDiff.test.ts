import { expect, it } from 'vitest'
import { computeLineDiff, splitLogicalLines } from './lineDiff'

it('compares two texts line by line, also when one is empty', () => {
  const diff = (a: string, b: string) => computeLineDiff(splitLogicalLines(a), splitLogicalLines(b)).map((line) => [line.kind, line.text, line.oldNo, line.newNo])

  expect(diff('a\nb\nc\n', 'a\r\nx\r\nc\r\nd\r\n')).toEqual([
    ['ctx', 'a', 1, 1],
    ['del', 'b', 2, null],
    ['add', 'x', null, 2],
    ['ctx', 'c', 3, 3],
    ['add', 'd', null, 4],
  ])
  expect(diff('', 'a')).toEqual([['add', 'a', null, 1]])
  expect(diff('a', '')).toEqual([['del', 'a', 1, null]])
  expect(diff('', '')).toEqual([])
})
