import { parsePatch, type DiffLine } from './DiffView'
import { highlightCodeLines, type HighlightedLine } from './diffHighlight'
import type { WorkspaceFileChangeDto } from './gitApi'
import { computeWordDiff, mergeSyntaxAndWordDiff, type StyledDiffSpan } from './wordDiff'

export const DIFF_CONTEXT_LINES = 3
const MAX_MYERS_LINES = 8000
const MAX_MYERS_EDIT_DISTANCE = 2000

export interface ComputedDiffLine {
  kind: 'ctx' | 'del' | 'add'
  text: string
  oldNo: number | null
  newNo: number | null
}

export interface DiffGap {
  id: string
  startIndex: number
  endIndex: number
  hiddenCount: number
  oldStart: number
  newStart: number
}

export type DiffSection =
  | { type: 'hunk'; header: string; lines: ComputedDiffLine[] }
  | { type: 'gap'; gap: DiffGap }

export interface RenderedUnifiedLine {
  type: 'line'
  key: string
  kind: 'ctx' | 'del' | 'add'
  oldNo: number | null
  newNo: number | null
  spans: StyledDiffSpan[]
}

export interface RenderedSplitSide {
  kind: 'ctx' | 'del' | 'add'
  lineNo: number | null
  spans: StyledDiffSpan[]
}

export interface RenderedSplitLine {
  type: 'split'
  key: string
  left: RenderedSplitSide | null
  right: RenderedSplitSide | null
}

export interface RenderedHunkBar {
  type: 'hunk'
  key: string
  text: string
}

export interface RenderedGapBar {
  type: 'gap'
  key: string
  gap: DiffGap
}

export type RenderedUnifiedRow = RenderedUnifiedLine | RenderedHunkBar | RenderedGapBar
export type RenderedSplitRow = RenderedSplitLine | RenderedHunkBar | RenderedGapBar

export interface ComputedFileDiff {
  allLines: ComputedDiffLine[]
  sections: DiffSection[]
  oldHighlights: readonly HighlightedLine[]
  newHighlights: readonly HighlightedLine[]
  fromPatchOnly: boolean
}

/** Splits file text into logical lines (stripping a single trailing newline so `"a\nb\n"` has 2 lines). */
export function splitLogicalLines(content: string | null): string[] {
  if (content === null || content.length === 0) {
    return []
  }

  const normalized = content.replace(/\r\n/g, '\n')
  const trimmed = normalized.endsWith('\n') ? normalized.slice(0, -1) : normalized

  if (trimmed.length === 0) {
    return ['']
  }

  return trimmed.split('\n')
}

function normalizeLineForCompare(line: string, ignoreWhitespace: boolean): string {
  if (!ignoreWhitespace) {
    return line
  }

  return line.replace(/\s+/g, ' ').trim()
}

/**
 * Myers O(ND) line diff over trimmed prefix/suffix slices.
 * Falls back cleanly if edit distance exceeds `MAX_MYERS_EDIT_DISTANCE`.
 */
export function computeLineDiff(
  oldLines: readonly string[],
  newLines: readonly string[],
  ignoreWhitespace = false,
): ComputedDiffLine[] {
  const nOld = oldLines.length
  const nNew = newLines.length

  if (nOld === 0 && nNew === 0) {
    return []
  }

  if (nOld === 0) {
    return newLines.map((text, idx) => ({
      kind: 'add',
      text,
      oldNo: null,
      newNo: idx + 1,
    }))
  }

  if (nNew === 0) {
    return oldLines.map((text, idx) => ({
      kind: 'del',
      text,
      oldNo: idx + 1,
      newNo: null,
    }))
  }

  const cmpOld = ignoreWhitespace ? oldLines.map((l) => normalizeLineForCompare(l, true)) : oldLines
  const cmpNew = ignoreWhitespace ? newLines.map((l) => normalizeLineForCompare(l, true)) : newLines

  let prefix = 0
  const minLen = Math.min(nOld, nNew)

  while (prefix < minLen && cmpOld[prefix] === cmpNew[prefix]) {
    prefix += 1
  }

  let suffix = 0
  const maxSuffix = minLen - prefix

  while (suffix < maxSuffix && cmpOld[nOld - 1 - suffix] === cmpNew[nNew - 1 - suffix]) {
    suffix += 1
  }

  const out: ComputedDiffLine[] = []

  for (let i = 0; i < prefix; i += 1) {
    out.push({
      kind: 'ctx',
      text: newLines[i]!,
      oldNo: i + 1,
      newNo: i + 1,
    })
  }

  const midOldLen = nOld - prefix - suffix
  const midNewLen = nNew - prefix - suffix

  if (midOldLen === 0 && midNewLen > 0) {
    for (let j = 0; j < midNewLen; j += 1) {
      out.push({
        kind: 'add',
        text: newLines[prefix + j]!,
        oldNo: null,
        newNo: prefix + j + 1,
      })
    }
  } else if (midNewLen === 0 && midOldLen > 0) {
    for (let i = 0; i < midOldLen; i += 1) {
      out.push({
        kind: 'del',
        text: oldLines[prefix + i]!,
        oldNo: prefix + i + 1,
        newNo: null,
      })
    }
  } else if (midOldLen > 0 && midNewLen > 0) {
    const ops = myersDiffMiddle(
      cmpOld,
      cmpNew,
      prefix,
      midOldLen,
      midNewLen,
    )

    if (ops) {
      for (const op of ops) {
        if (op.kind === 'ctx') {
          out.push({
            kind: 'ctx',
            text: newLines[prefix + op.newIdx]!,
            oldNo: prefix + op.oldIdx + 1,
            newNo: prefix + op.newIdx + 1,
          })
        } else if (op.kind === 'del') {
          out.push({
            kind: 'del',
            text: oldLines[prefix + op.oldIdx]!,
            oldNo: prefix + op.oldIdx + 1,
            newNo: null,
          })
        } else {
          out.push({
            kind: 'add',
            text: newLines[prefix + op.newIdx]!,
            oldNo: null,
            newNo: prefix + op.newIdx + 1,
          })
        }
      }
    } else {
      for (let i = 0; i < midOldLen; i += 1) {
        out.push({
          kind: 'del',
          text: oldLines[prefix + i]!,
          oldNo: prefix + i + 1,
          newNo: null,
        })
      }

      for (let j = 0; j < midNewLen; j += 1) {
        out.push({
          kind: 'add',
          text: newLines[prefix + j]!,
          oldNo: null,
          newNo: prefix + j + 1,
        })
      }
    }
  }

  for (let s = 0; s < suffix; s += 1) {
    const oldIdx = nOld - suffix + s
    const newIdx = nNew - suffix + s
    out.push({
      kind: 'ctx',
      text: newLines[newIdx]!,
      oldNo: oldIdx + 1,
      newNo: newIdx + 1,
    })
  }

  return out
}

type MidOp =
  | { kind: 'ctx'; oldIdx: number; newIdx: number }
  | { kind: 'del'; oldIdx: number }
  | { kind: 'add'; newIdx: number }

function myersDiffMiddle(
  cmpOld: readonly string[],
  cmpNew: readonly string[],
  offset: number,
  n: number,
  m: number,
): MidOp[] | null {
  if (n + m > MAX_MYERS_LINES) {
    return null
  }

  const maxD = Math.min(n + m, MAX_MYERS_EDIT_DISTANCE)
  const vOffset = maxD
  const vSize = 2 * maxD + 1
  const v = new Int32Array(vSize)
  const trace: Int32Array[] = []

  for (let d = 0; d <= maxD; d += 1) {
    trace.push(v.slice())

    for (let k = -d; k <= d; k += 2) {
      const kIdx = k + vOffset
      let x: number

      if (k === -d || (k !== d && v[kIdx - 1]! < v[kIdx + 1]!)) {
        x = v[kIdx + 1]!
      } else {
        x = v[kIdx - 1]! + 1
      }

      let y = x - k

      while (x < n && y < m && cmpOld[offset + x] === cmpNew[offset + y]) {
        x += 1
        y += 1
      }

      v[kIdx] = x

      if (x >= n && y >= m) {
        return backtrackMyers(trace, vOffset, n, m, d)
      }
    }
  }

  return null
}

function backtrackMyers(
  trace: readonly Int32Array[],
  vOffset: number,
  n: number,
  m: number,
  finalD: number,
): MidOp[] {
  const reversed: MidOp[] = []
  let x = n
  let y = m

  for (let d = finalD; d > 0; d -= 1) {
    const prevV = trace[d]!
    const k = x - y
    const kIdx = k + vOffset
    let prevK: number

    if (k === -d || (k !== d && prevV[kIdx - 1]! < prevV[kIdx + 1]!)) {
      prevK = k + 1
    } else {
      prevK = k - 1
    }

    const prevX = prevV[prevK + vOffset]!
    const prevY = prevX - prevK

    while (x > prevX && y > prevY) {
      x -= 1
      y -= 1
      reversed.push({ kind: 'ctx', oldIdx: x, newIdx: y })
    }

    if (x === prevX) {
      y -= 1
      reversed.push({ kind: 'add', newIdx: y })
    } else {
      x -= 1
      reversed.push({ kind: 'del', oldIdx: x })
    }
  }

  while (x > 0 && y > 0) {
    x -= 1
    y -= 1
    reversed.push({ kind: 'ctx', oldIdx: x, newIdx: y })
  }

  reversed.reverse()
  return reversed
}

function formatHunkHeader(lines: readonly ComputedDiffLine[]): string {
  let oldStart = 0
  let oldCount = 0
  let newStart = 0
  let newCount = 0

  for (const line of lines) {
    if (line.oldNo !== null) {
      if (oldStart === 0) {
        oldStart = line.oldNo
      }

      oldCount += 1
    }

    if (line.newNo !== null) {
      if (newStart === 0) {
        newStart = line.newNo
      }

      newCount += 1
    }
  }

  return `@@ -${oldStart},${oldCount} +${newStart},${newCount} @@`
}

/** Groups full-file diff lines into hunks with `DIFF_CONTEXT_LINES` context and expandable hidden gaps. */
export function groupLinesIntoSections(
  allLines: readonly ComputedDiffLine[],
  contextLines = DIFF_CONTEXT_LINES,
): DiffSection[] {
  if (allLines.length === 0) {
    return []
  }

  const changedIndices: number[] = []

  for (let i = 0; i < allLines.length; i += 1) {
    if (allLines[i]!.kind !== 'ctx') {
      changedIndices.push(i)
    }
  }

  if (changedIndices.length === 0) {
    return []
  }

  const ranges: Array<{ start: number; end: number }> = []

  for (const idx of changedIndices) {
    const start = Math.max(0, idx - contextLines)
    const end = Math.min(allLines.length - 1, idx + contextLines)
    const prev = ranges[ranges.length - 1]

    if (prev && start <= prev.end + 1) {
      prev.end = Math.max(prev.end, end)
    } else {
      ranges.push({ start, end })
    }
  }

  const sections: DiffSection[] = []
  let cursor = 0

  for (const range of ranges) {
    if (range.start > cursor) {
      const firstGapLine = allLines[cursor]!
      sections.push({
        type: 'gap',
        gap: {
          id: `gap-${cursor}-${range.start}`,
          startIndex: cursor,
          endIndex: range.start,
          hiddenCount: range.start - cursor,
          oldStart: firstGapLine.oldNo ?? 1,
          newStart: firstGapLine.newNo ?? 1,
        },
      })
    }

    const slice = allLines.slice(range.start, range.end + 1)
    sections.push({
      type: 'hunk',
      header: formatHunkHeader(slice),
      lines: slice,
    })
    cursor = range.end + 1
  }

  if (cursor < allLines.length) {
    const firstGapLine = allLines[cursor]!
    sections.push({
      type: 'gap',
      gap: {
        id: `gap-${cursor}-${allLines.length}`,
        startIndex: cursor,
        endIndex: allLines.length,
        hiddenCount: allLines.length - cursor,
        oldStart: firstGapLine.oldNo ?? 1,
        newStart: firstGapLine.newNo ?? 1,
      },
    })
  }

  return sections
}

function buildSectionsFromPatch(filePath: string, patch: string): ComputedFileDiff {
  const parsed: DiffLine[] = parsePatch(patch)
  const sections: DiffSection[] = []
  const allLines: ComputedDiffLine[] = []
  let currentHeader = ''
  let currentLines: ComputedDiffLine[] = []

  const flush = () => {
    if (currentLines.length > 0 || currentHeader) {
      sections.push({
        type: 'hunk',
        header: currentHeader,
        lines: currentLines,
      })
    }

    currentHeader = ''
    currentLines = []
  }

  for (const line of parsed) {
    if (line.kind === 'hunk') {
      if (currentHeader || currentLines.length > 0) {
        flush()
      }

      currentHeader = line.text
      continue
    }

    const item: ComputedDiffLine = {
      kind: line.kind,
      text: line.text,
      oldNo: line.oldNo,
      newNo: line.newNo,
    }
    currentLines.push(item)
    allLines.push(item)
  }

  if (currentHeader || currentLines.length > 0) {
    flush()
  }

  const patchTexts = allLines.map((l) => l.text)
  const highlighted = highlightCodeLines(filePath, patchTexts)

  return {
    allLines,
    sections,
    oldHighlights: highlighted,
    newHighlights: highlighted,
    fromPatchOnly: true,
  }
}

/** Computes diff hunks, gaps, and cached syntax token lines for a single workspace file. */
export function computeFileDiff(
  file: WorkspaceFileChangeDto,
  ignoreWhitespace = true,
): ComputedFileDiff {
  const hasFullContent = file.oldContent !== null || file.newContent !== null

  if (!hasFullContent && file.patch) {
    return buildSectionsFromPatch(file.path, file.patch)
  }

  const oldLines = splitLogicalLines(file.oldContent)
  const newLines = splitLogicalLines(file.newContent)

  if (oldLines.length === 0 && newLines.length === 0 && file.patch) {
    return buildSectionsFromPatch(file.path, file.patch)
  }

  const allLines = computeLineDiff(oldLines, newLines, ignoreWhitespace)
  const sections = groupLinesIntoSections(allLines, DIFF_CONTEXT_LINES)
  const oldHighlights = highlightCodeLines(file.oldPath ?? file.path, oldLines)
  const newHighlights = highlightCodeLines(file.path, newLines)

  return {
    allLines,
    sections,
    oldHighlights,
    newHighlights,
    fromPatchOnly: false,
  }
}

function getLineHighlightTokens(
  computed: ComputedFileDiff,
  line: ComputedDiffLine,
  flatIndex: number,
): HighlightedLine {
  if (computed.fromPatchOnly) {
    return computed.newHighlights[flatIndex] ?? (line.text ? [{ text: line.text, className: null }] : [])
  }

  if (line.kind === 'del' && line.oldNo !== null) {
    return computed.oldHighlights[line.oldNo - 1] ?? (line.text ? [{ text: line.text, className: null }] : [])
  }

  if (line.newNo !== null) {
    return computed.newHighlights[line.newNo - 1] ?? (line.text ? [{ text: line.text, className: null }] : [])
  }

  if (line.oldNo !== null) {
    return computed.oldHighlights[line.oldNo - 1] ?? (line.text ? [{ text: line.text, className: null }] : [])
  }

  return line.text ? [{ text: line.text, className: null }] : []
}

function plainSpansFromTokens(tokens: HighlightedLine, fallbackText: string): StyledDiffSpan[] {
  if (tokens.length === 0) {
    return fallbackText ? [{ text: fallbackText, syntaxClass: null, changed: false }] : []
  }

  return tokens.map((token) => ({
    text: token.text,
    syntaxClass: token.className,
    changed: false,
  }))
}

/** Builds rendered rows for Unified view, expanding any gaps requested by the user and pairing intra-line word diffs. */
export function buildUnifiedRows(
  computed: ComputedFileDiff,
  expandedGapIds: ReadonlySet<string>,
  ignoreWhitespace: boolean,
): RenderedUnifiedRow[] {
  const rows: RenderedUnifiedRow[] = []
  let flatCounter = 0

  const emitBlock = (lines: readonly ComputedDiffLine[], prefix: string) => {
    let i = 0

    while (i < lines.length) {
      const current = lines[i]!

      if (current.kind === 'ctx') {
        const tokens = getLineHighlightTokens(computed, current, flatCounter)
        rows.push({
          type: 'line',
          key: `${prefix}:ctx:${current.oldNo ?? ''}:${current.newNo ?? ''}:${i}`,
          kind: 'ctx',
          oldNo: current.oldNo,
          newNo: current.newNo,
          spans: plainSpansFromTokens(tokens, current.text),
        })
        flatCounter += 1
        i += 1
        continue
      }

      const dels: Array<{ line: ComputedDiffLine; flatIdx: number }> = []
      const adds: Array<{ line: ComputedDiffLine; flatIdx: number }> = []

      while (i < lines.length && lines[i]!.kind === 'del') {
        dels.push({ line: lines[i]!, flatIdx: flatCounter })
        flatCounter += 1
        i += 1
      }

      while (i < lines.length && lines[i]!.kind === 'add') {
        adds.push({ line: lines[i]!, flatIdx: flatCounter })
        flatCounter += 1
        i += 1
      }

      const pairCount = Math.min(dels.length, adds.length)
      const pairDiffs = Array.from({ length: pairCount }, (_, idx) =>
        computeWordDiff(dels[idx]!.line.text, adds[idx]!.line.text, ignoreWhitespace),
      )

      for (let d = 0; d < dels.length; d += 1) {
        const entry = dels[d]!
        const tokens = getLineHighlightTokens(computed, entry.line, entry.flatIdx)
        const spans =
          d < pairCount
            ? mergeSyntaxAndWordDiff(tokens, pairDiffs[d]!.oldSegments)
            : plainSpansFromTokens(tokens, entry.line.text)
        rows.push({
          type: 'line',
          key: `${prefix}:del:${entry.line.oldNo ?? d}:${entry.flatIdx}`,
          kind: 'del',
          oldNo: entry.line.oldNo,
          newNo: null,
          spans,
        })
      }

      for (let a = 0; a < adds.length; a += 1) {
        const entry = adds[a]!
        const tokens = getLineHighlightTokens(computed, entry.line, entry.flatIdx)
        const spans =
          a < pairCount
            ? mergeSyntaxAndWordDiff(tokens, pairDiffs[a]!.newSegments)
            : plainSpansFromTokens(tokens, entry.line.text)
        rows.push({
          type: 'line',
          key: `${prefix}:add:${entry.line.newNo ?? a}:${entry.flatIdx}`,
          kind: 'add',
          oldNo: null,
          newNo: entry.line.newNo,
          spans,
        })
      }
    }
  }

  for (let s = 0; s < computed.sections.length; s += 1) {
    const section = computed.sections[s]!

    if (section.type === 'gap') {
      if (expandedGapIds.has(section.gap.id)) {
        const gapLines = computed.allLines.slice(section.gap.startIndex, section.gap.endIndex)
        emitBlock(gapLines, `exp-${section.gap.id}`)
      } else {
        rows.push({
          type: 'gap',
          key: section.gap.id,
          gap: section.gap,
        })
      }

      continue
    }

    if (section.header && computed.fromPatchOnly) {
      rows.push({
        type: 'hunk',
        key: `hunk-${s}-${section.header}`,
        text: section.header,
      })
    }

    emitBlock(section.lines, `hunk-${s}`)
  }

  return rows
}

/** Builds side-by-side Split rows pairing deletions with additions and computing intra-line word diffs. */
export function buildSplitRows(
  computed: ComputedFileDiff,
  expandedGapIds: ReadonlySet<string>,
  ignoreWhitespace: boolean,
): RenderedSplitRow[] {
  const rows: RenderedSplitRow[] = []
  let flatCounter = 0

  const emitBlock = (lines: readonly ComputedDiffLine[], prefix: string) => {
    let i = 0

    while (i < lines.length) {
      const current = lines[i]!

      if (current.kind === 'ctx') {
        const tokens = getLineHighlightTokens(computed, current, flatCounter)
        const spans = plainSpansFromTokens(tokens, current.text)
        rows.push({
          type: 'split',
          key: `${prefix}:ctx:${current.oldNo ?? ''}:${current.newNo ?? ''}:${i}`,
          left: { kind: 'ctx', lineNo: current.oldNo, spans },
          right: { kind: 'ctx', lineNo: current.newNo, spans },
        })
        flatCounter += 1
        i += 1
        continue
      }

      const dels: Array<{ line: ComputedDiffLine; flatIdx: number }> = []
      const adds: Array<{ line: ComputedDiffLine; flatIdx: number }> = []

      while (i < lines.length && lines[i]!.kind === 'del') {
        dels.push({ line: lines[i]!, flatIdx: flatCounter })
        flatCounter += 1
        i += 1
      }

      while (i < lines.length && lines[i]!.kind === 'add') {
        adds.push({ line: lines[i]!, flatIdx: flatCounter })
        flatCounter += 1
        i += 1
      }

      const maxRows = Math.max(dels.length, adds.length)

      for (let k = 0; k < maxRows; k += 1) {
        const delEntry = dels[k]
        const addEntry = adds[k]

        if (delEntry && addEntry) {
          const wordDiff = computeWordDiff(delEntry.line.text, addEntry.line.text, ignoreWhitespace)
          const oldTokens = getLineHighlightTokens(computed, delEntry.line, delEntry.flatIdx)
          const newTokens = getLineHighlightTokens(computed, addEntry.line, addEntry.flatIdx)
          rows.push({
            type: 'split',
            key: `${prefix}:pair:${delEntry.flatIdx}:${addEntry.flatIdx}`,
            left: {
              kind: 'del',
              lineNo: delEntry.line.oldNo,
              spans: mergeSyntaxAndWordDiff(oldTokens, wordDiff.oldSegments),
            },
            right: {
              kind: 'add',
              lineNo: addEntry.line.newNo,
              spans: mergeSyntaxAndWordDiff(newTokens, wordDiff.newSegments),
            },
          })
        } else if (delEntry) {
          const oldTokens = getLineHighlightTokens(computed, delEntry.line, delEntry.flatIdx)
          rows.push({
            type: 'split',
            key: `${prefix}:del:${delEntry.flatIdx}`,
            left: {
              kind: 'del',
              lineNo: delEntry.line.oldNo,
              spans: plainSpansFromTokens(oldTokens, delEntry.line.text),
            },
            right: null,
          })
        } else if (addEntry) {
          const newTokens = getLineHighlightTokens(computed, addEntry.line, addEntry.flatIdx)
          rows.push({
            type: 'split',
            key: `${prefix}:add:${addEntry.flatIdx}`,
            left: null,
            right: {
              kind: 'add',
              lineNo: addEntry.line.newNo,
              spans: plainSpansFromTokens(newTokens, addEntry.line.text),
            },
          })
        }
      }
    }
  }

  for (let s = 0; s < computed.sections.length; s += 1) {
    const section = computed.sections[s]!

    if (section.type === 'gap') {
      if (expandedGapIds.has(section.gap.id)) {
        const gapLines = computed.allLines.slice(section.gap.startIndex, section.gap.endIndex)
        emitBlock(gapLines, `exp-${section.gap.id}`)
      } else {
        rows.push({
          type: 'gap',
          key: section.gap.id,
          gap: section.gap,
        })
      }

      continue
    }

    if (section.header && computed.fromPatchOnly) {
      rows.push({
        type: 'hunk',
        key: `hunk-${s}-${section.header}`,
        text: section.header,
      })
    }

    emitBlock(section.lines, `hunk-${s}`)
  }

  return rows
}
