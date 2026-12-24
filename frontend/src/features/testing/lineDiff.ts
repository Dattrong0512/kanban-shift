/** `MAX_MYERS_EDIT_DISTANCE` bounds the work, so this only stops extreme files. */
const MAX_MYERS_LINES = 40_000
const MAX_MYERS_EDIT_DISTANCE = 2000

export interface ComputedDiffLine {
  kind: 'ctx' | 'del' | 'add'
  text: string
  oldNo: number | null
  newNo: number | null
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

/**
 * Myers O(ND) line diff over trimmed prefix/suffix slices.
 * Falls back cleanly if edit distance exceeds `MAX_MYERS_EDIT_DISTANCE`.
 */
export function computeLineDiff(
  oldLines: readonly string[],
  newLines: readonly string[],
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

  let prefix = 0
  const minLen = Math.min(nOld, nNew)

  while (prefix < minLen && oldLines[prefix] === newLines[prefix]) {
    prefix += 1
  }

  let suffix = 0
  const maxSuffix = minLen - prefix

  while (suffix < maxSuffix && oldLines[nOld - 1 - suffix] === newLines[nNew - 1 - suffix]) {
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
      oldLines,
      newLines,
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
  oldLines: readonly string[],
  newLines: readonly string[],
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

      while (x < n && y < m && oldLines[offset + x] === newLines[offset + y]) {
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
