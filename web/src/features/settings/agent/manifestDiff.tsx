export type ManifestDiffKind = 'add' | 'del' | 'ctx'

export interface ManifestDiffLine {
  kind: ManifestDiffKind
  text: string
  oldNo: number | null
  newNo: number | null
}

const MAX_LCS_CELLS = 250_000

function splitLines(text: string): string[] {
  if (text.length === 0) {
    return []
  }

  const normalized = text.replace(/\r\n/g, '\n')
  const trimmed = normalized.endsWith('\n') ? normalized.slice(0, -1) : normalized
  return trimmed.split('\n')
}

/**
 * Computes a deterministic line-by-line unified diff between `currentText` (or `null` for new files)
 * and `proposedText` with zero external dependencies.
 */
export function computeLineDiff(currentText: string | null, proposedText: string): ManifestDiffLine[] {
  const newLines = splitLines(proposedText)

  if (currentText === null) {
    return newLines.map((text, index) => ({
      kind: 'add',
      text,
      oldNo: null,
      newNo: index + 1,
    }))
  }

  const oldLines = splitLines(currentText)
  let prefix = 0

  while (prefix < oldLines.length && prefix < newLines.length && oldLines[prefix] === newLines[prefix]) {
    prefix += 1
  }

  let oldEnd = oldLines.length
  let newEnd = newLines.length

  while (oldEnd > prefix && newEnd > prefix && oldLines[oldEnd - 1] === newLines[newEnd - 1]) {
    oldEnd -= 1
    newEnd -= 1
  }

  const out: ManifestDiffLine[] = []

  for (let i = 0; i < prefix; i += 1) {
    out.push({ kind: 'ctx', text: oldLines[i]!, oldNo: i + 1, newNo: i + 1 })
  }

  const midOld = oldLines.slice(prefix, oldEnd)
  const midNew = newLines.slice(prefix, newEnd)

  if (midOld.length === 0) {
    for (let j = 0; j < midNew.length; j += 1) {
      out.push({ kind: 'add', text: midNew[j]!, oldNo: null, newNo: prefix + j + 1 })
    }
  } else if (midNew.length === 0) {
    for (let i = 0; i < midOld.length; i += 1) {
      out.push({ kind: 'del', text: midOld[i]!, oldNo: prefix + i + 1, newNo: null })
    }
  } else if (midOld.length * midNew.length <= MAX_LCS_CELLS) {
    const m = midOld.length
    const n = midNew.length
    const stride = n + 1
    const dp = new Int32Array((m + 1) * stride)

    for (let i = m - 1; i >= 0; i -= 1) {
      for (let j = n - 1; j >= 0; j -= 1) {
        if (midOld[i] === midNew[j]) {
          dp[i * stride + j] = dp[(i + 1) * stride + (j + 1)]! + 1
        } else {
          const down = dp[(i + 1) * stride + j]!
          const right = dp[i * stride + (j + 1)]!
          dp[i * stride + j] = down >= right ? down : right
        }
      }
    }

    let i = 0
    let j = 0

    while (i < m && j < n) {
      if (midOld[i] === midNew[j]) {
        out.push({ kind: 'ctx', text: midOld[i]!, oldNo: prefix + i + 1, newNo: prefix + j + 1 })
        i += 1
        j += 1
      } else if (dp[(i + 1) * stride + j]! >= dp[i * stride + (j + 1)]!) {
        out.push({ kind: 'del', text: midOld[i]!, oldNo: prefix + i + 1, newNo: null })
        i += 1
      } else {
        out.push({ kind: 'add', text: midNew[j]!, oldNo: null, newNo: prefix + j + 1 })
        j += 1
      }
    }

    while (i < m) {
      out.push({ kind: 'del', text: midOld[i]!, oldNo: prefix + i + 1, newNo: null })
      i += 1
    }

    while (j < n) {
      out.push({ kind: 'add', text: midNew[j]!, oldNo: null, newNo: prefix + j + 1 })
      j += 1
    }
  } else {
    for (let i = 0; i < midOld.length; i += 1) {
      out.push({ kind: 'del', text: midOld[i]!, oldNo: prefix + i + 1, newNo: null })
    }

    for (let j = 0; j < midNew.length; j += 1) {
      out.push({ kind: 'add', text: midNew[j]!, oldNo: null, newNo: prefix + j + 1 })
    }
  }

  for (let offset = 0; offset < oldLines.length - oldEnd; offset += 1) {
    out.push({
      kind: 'ctx',
      text: oldLines[oldEnd + offset]!,
      oldNo: oldEnd + offset + 1,
      newNo: newEnd + offset + 1,
    })
  }

  return out
}

const LINE_TONE: Record<ManifestDiffKind, string> = {
  add: 'bg-success/10 text-foreground',
  del: 'bg-danger/10 text-foreground',
  ctx: 'text-foreground',
}

const MARK_TONE: Record<ManifestDiffKind, string> = {
  add: 'font-semibold text-success',
  del: 'font-semibold text-danger',
  ctx: 'text-muted-foreground',
}

const MARK: Record<ManifestDiffKind, string> = {
  add: '+',
  del: '-',
  ctx: ' ',
}

export interface ManifestDiffViewProps {
  currentText: string | null
  proposedText: string
  label: string
}

/**
 * Warm Paper unified text diff view for repository manifest review and export preview.
 * Renders plain text only (never raw HTML) with +/- markers and soft 10% status tints.
 */
export function ManifestDiffView({ currentText, proposedText, label }: ManifestDiffViewProps) {
  const lines = computeLineDiff(currentText, proposedText)

  if (lines.length === 0) {
    return <p className="text-[13px] text-muted-foreground">Empty file.</p>
  }

  return (
    <pre
      aria-label={label}
      className="max-h-64 overflow-auto rounded-input border border-border bg-card py-1.5 font-mono text-[12.5px] leading-[1.55] text-foreground"
    >
      {lines.map((line, index) => (
        <div key={index} data-diff-kind={line.kind} className={`flex whitespace-pre px-2 ${LINE_TONE[line.kind]}`}>
          <span className="w-8 shrink-0 select-none pr-2 text-right text-[12px] text-muted-foreground">{line.oldNo ?? ''}</span>
          <span className="w-8 shrink-0 select-none pr-2 text-right text-[12px] text-muted-foreground">{line.newNo ?? ''}</span>
          <span aria-hidden="true" className={`w-4 shrink-0 select-none ${MARK_TONE[line.kind]}`}>
            {MARK[line.kind]}
          </span>
          <span>{line.text}</span>
        </div>
      ))}
    </pre>
  )
}
