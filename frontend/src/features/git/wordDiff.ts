export interface WordDiffSegment {
  text: string
  changed: boolean
}

export interface WordDiffResult {
  oldSegments: WordDiffSegment[]
  newSegments: WordDiffSegment[]
}

export const WORD_DIFF_ADD_CLASS = 'bg-[var(--diff-add-word)] rounded-[2px]'
export const WORD_DIFF_DEL_CLASS = 'bg-[var(--diff-del-word)] rounded-[2px]'

const MAX_LCS_CELLS = 40_000
const TOKEN_PATTERN = /[A-Za-z0-9_$]+|\s+|[^\sA-Za-z0-9_$]/g

function tokenizeLine(line: string): string[] {
  if (!line) {
    return []
  }

  return line.match(TOKEN_PATTERN) ?? [line]
}

function appendSegment(target: WordDiffSegment[], text: string, changed: boolean): void {
  if (!text) {
    return
  }

  const last = target[target.length - 1]

  if (last && last.changed === changed) {
    last.text += text
    return
  }

  target.push({ text, changed })
}

function normalizeForComparison(text: string, ignoreWhitespace: boolean): string {
  if (!ignoreWhitespace) {
    return text
  }

  return text.replace(/\s+/g, ' ').trim()
}

/**
 * Clean intra-line LCS token diff for paired deletion/addition lines.
 * Trims common prefix/suffix first and caps DP memory for minified lines.
 */
export function computeWordDiff(oldLine: string, newLine: string, ignoreWhitespace = false): WordDiffResult {
  if (oldLine === newLine || normalizeForComparison(oldLine, ignoreWhitespace) === normalizeForComparison(newLine, ignoreWhitespace)) {
    return {
      oldSegments: oldLine ? [{ text: oldLine, changed: false }] : [],
      newSegments: newLine ? [{ text: newLine, changed: false }] : [],
    }
  }

  const oldTokens = tokenizeLine(oldLine)
  const newTokens = tokenizeLine(newLine)

  let prefix = 0
  const maxPrefix = Math.min(oldTokens.length, newTokens.length)

  while (prefix < maxPrefix && oldTokens[prefix] === newTokens[prefix]) {
    prefix += 1
  }

  let suffix = 0
  const maxSuffix = Math.min(oldTokens.length - prefix, newTokens.length - prefix)

  while (
    suffix < maxSuffix &&
    oldTokens[oldTokens.length - 1 - suffix] === newTokens[newTokens.length - 1 - suffix]
  ) {
    suffix += 1
  }

  const midOld = oldTokens.slice(prefix, oldTokens.length - suffix)
  const midNew = newTokens.slice(prefix, newTokens.length - suffix)
  const m = midOld.length
  const n = midNew.length

  const oldSegments: WordDiffSegment[] = []
  const newSegments: WordDiffSegment[] = []

  if (prefix > 0) {
    const shared = oldTokens.slice(0, prefix).join('')
    appendSegment(oldSegments, shared, false)
    appendSegment(newSegments, shared, false)
  }

  if (m === 0 && n > 0) {
    appendSegment(newSegments, midNew.join(''), true)
  } else if (n === 0 && m > 0) {
    appendSegment(oldSegments, midOld.join(''), true)
  } else if (m * n > MAX_LCS_CELLS) {
    appendSegment(oldSegments, midOld.join(''), true)
    appendSegment(newSegments, midNew.join(''), true)
  } else if (m > 0 && n > 0) {
    const cols = n + 1
    const dp = new Uint32Array((m + 1) * cols)

    for (let i = m - 1; i >= 0; i -= 1) {
      for (let j = n - 1; j >= 0; j -= 1) {
        if (midOld[i] === midNew[j]) {
          dp[i * cols + j] = dp[(i + 1) * cols + (j + 1)]! + 1
        } else {
          const down = dp[(i + 1) * cols + j]!
          const right = dp[i * cols + (j + 1)]!
          dp[i * cols + j] = down >= right ? down : right
        }
      }
    }

    let i = 0
    let j = 0

    while (i < m && j < n) {
      if (midOld[i] === midNew[j]) {
        appendSegment(oldSegments, midOld[i]!, false)
        appendSegment(newSegments, midNew[j]!, false)
        i += 1
        j += 1
      } else if (dp[(i + 1) * cols + j]! >= dp[i * cols + (j + 1)]!) {
        appendSegment(oldSegments, midOld[i]!, true)
        i += 1
      } else {
        appendSegment(newSegments, midNew[j]!, true)
        j += 1
      }
    }

    while (i < m) {
      appendSegment(oldSegments, midOld[i]!, true)
      i += 1
    }

    while (j < n) {
      appendSegment(newSegments, midNew[j]!, true)
      j += 1
    }
  }

  if (suffix > 0) {
    const shared = oldTokens.slice(oldTokens.length - suffix).join('')
    appendSegment(oldSegments, shared, false)
    appendSegment(newSegments, shared, false)
  }

  return { oldSegments, newSegments }
}

export interface StyledDiffSpan {
  text: string
  syntaxClass: string | null
  changed: boolean
}

/** Intersects syntax-highlight token spans with word-diff spans in linear time without losing either layer. */
export function mergeSyntaxAndWordDiff(
  syntaxTokens: readonly { text: string; className: string | null }[],
  wordSegments: readonly WordDiffSegment[],
): StyledDiffSpan[] {
  if (syntaxTokens.length === 0) {
    return wordSegments.map((seg) => ({
      text: seg.text,
      syntaxClass: null,
      changed: seg.changed,
    }))
  }

  if (wordSegments.length === 0) {
    return syntaxTokens.map((tok) => ({
      text: tok.text,
      syntaxClass: tok.className,
      changed: false,
    }))
  }

  const out: StyledDiffSpan[] = []
  let sIdx = 0
  let sOff = 0
  let wIdx = 0
  let wOff = 0

  while (sIdx < syntaxTokens.length && wIdx < wordSegments.length) {
    const sTok = syntaxTokens[sIdx]!
    const wSeg = wordSegments[wIdx]!
    const sRem = sTok.text.length - sOff
    const wRem = wSeg.text.length - wOff
    const take = Math.min(sRem, wRem)

    if (take > 0) {
      const piece = sTok.text.slice(sOff, sOff + take)
      const prev = out[out.length - 1]

      if (prev && prev.syntaxClass === sTok.className && prev.changed === wSeg.changed) {
        prev.text += piece
      } else {
        out.push({
          text: piece,
          syntaxClass: sTok.className,
          changed: wSeg.changed,
        })
      }
    }

    sOff += take
    wOff += take

    if (sOff >= sTok.text.length) {
      sIdx += 1
      sOff = 0
    }

    if (wOff >= wSeg.text.length) {
      wIdx += 1
      wOff = 0
    }
  }

  return out
}
