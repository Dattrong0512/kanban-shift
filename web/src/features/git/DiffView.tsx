import { useState } from 'react'
import { InlineCodeText } from '../../components/InlineCodeText'
import type { FileDiff } from '../../lib/git'

type Kind = 'add' | 'del' | 'ctx' | 'hunk'

export interface DiffLine {
  kind: Kind
  text: string
  oldNo: number | null
  newNo: number | null
}

export interface SplitRow {
  left: DiffLine | null
  right: DiffLine | null
  hunk?: string
}

const HUNK = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/

/** Unified patch → numbered lines (file headers and no-newline markers dropped). */
export function parsePatch(patch: string): DiffLine[] {
  const out: DiffLine[] = []
  let oldNo = 0
  let newNo = 0
  let inHunk = false

  for (const line of patch.replace(/\r?\n$/, '').split(/\r?\n/)) {
    const hunk = HUNK.exec(line)

    if (hunk) {
      oldNo = Number(hunk[1])
      newNo = Number(hunk[2])
      inHunk = true
      out.push({ kind: 'hunk', text: line, oldNo: null, newNo: null })
    } else if (line.startsWith('diff --git ')) {
      inHunk = false
    } else if (!inHunk) {
      continue
    } else if (line.startsWith('\\ No newline')) {
      continue
    } else if (line.startsWith('+')) {
      out.push({ kind: 'add', text: line.slice(1), oldNo: null, newNo: newNo++ })
    } else if (line.startsWith('-')) {
      out.push({ kind: 'del', text: line.slice(1), oldNo: oldNo++, newNo: null })
    } else if (line.startsWith(' ') || line === '') {
      out.push({ kind: 'ctx', text: line.slice(1), oldNo: oldNo++, newNo: newNo++ })
    } else {
      inHunk = false
    }
  }

  return out
}

/** Pairs each run of deletions with the following run of additions so a changed line sits next to its replacement. */
export function toSplit(lines: DiffLine[]): SplitRow[] {
  const rows: SplitRow[] = []
  let i = 0

  while (i < lines.length) {
    const line = lines[i]!

    if (line.kind === 'hunk') {
      rows.push({ left: null, right: null, hunk: line.text })
      i++
    } else if (line.kind === 'ctx') {
      rows.push({ left: line, right: line })
      i++
    } else {
      const dels: DiffLine[] = []
      const adds: DiffLine[] = []

      while (i < lines.length && lines[i]!.kind === 'del') {
        dels.push(lines[i++]!)
      }

      while (i < lines.length && lines[i]!.kind === 'add') {
        adds.push(lines[i++]!)
      }

      for (let k = 0; k < Math.max(dels.length, adds.length); k++) {
        rows.push({ left: dels[k] ?? null, right: adds[k] ?? null })
      }
    }
  }

  return rows
}

const TONE: Record<Kind, string> = {
  add: 'bg-success/10 text-foreground',
  del: 'bg-danger/10 text-foreground',
  ctx: 'text-foreground',
  hunk: 'bg-muted/70 text-muted-foreground',
}

const MARK_TONE: Record<Kind, string> = {
  add: 'text-success font-semibold',
  del: 'text-danger font-semibold',
  ctx: 'text-muted-foreground',
  hunk: 'text-muted-foreground',
}

const MARK: Record<Kind, string> = { add: '+', del: '−', ctx: ' ', hunk: '' }
const num = 'w-10 shrink-0 select-none pr-2 text-right text-muted-foreground'

/** Text-only diff (never HTML) with +/− marks, soft 10% status tints, and line numbers. Unified or side by side. */
export function DiffView({ diff, highlightLine }: { diff: FileDiff; highlightLine?: number }) {
  const [split, setSplit] = useState(false)

  if (diff.kind === 'nestedRepository') {
    const displayPath = diff.path.replace(/\/+$/, '')
    return (
      <p className="p-4 text-[13px] text-muted-foreground">
        <InlineCodeText
          text={`\`${displayPath}\` is a separate Git repository inside this workspace, so its files are not shown here.`}
        />
      </p>
    )
  }

  if (diff.kind === 'directory') {
    const displayPath = diff.path.replace(/\/+$/, '')
    return (
      <p className="p-4 text-[13px] text-muted-foreground">
        <InlineCodeText text={`\`${displayPath}\` is a directory, so no file diff is shown.`} />
      </p>
    )
  }

  if (diff.kind === 'symlink' && !diff.patch) {
    return (
      <p className="p-4 text-[13px] text-muted-foreground">
        <InlineCodeText text={`\`${diff.path}\` is a symbolic link.`} />
      </p>
    )
  }

  if (diff.binary) {
    return <p className="p-4 text-[13px] text-muted-foreground">Binary file — no text diff.</p>
  }

  if (diff.tooLarge) {
    return <p className="p-4 text-[13px] text-muted-foreground">File is too large to show (over 1 MB or 5 000 lines).</p>
  }

  if (!diff.patch) {
    return <p className="p-4 text-[13px] text-muted-foreground">No changes.</p>
  }

  const lines = parsePatch(diff.patch)

  return (
    <div className="flex min-w-0 flex-col bg-surface">
      <div className="flex items-center gap-2 border-b border-border bg-surface px-3 py-1.5">
        <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-muted-foreground" title={diff.path}>
          {diff.path}
        </span>
        <div role="group" aria-label="Diff layout" className="inline-flex shrink-0 items-center rounded-pill border border-border bg-muted p-0.5 text-[12px]">
          {[false, true].map((s) => (
            <button
              key={String(s)}
              type="button"
              aria-pressed={split === s}
              onClick={() => setSplit(s)}
              className={`h-6 cursor-pointer rounded-pill border px-2.5 transition-colors duration-150 ease-out ${
                split === s
                  ? 'border-primary bg-card font-semibold text-foreground shadow-card'
                  : 'border-transparent text-muted-foreground hover:text-foreground'
              }`}
            >
              {s ? 'Split' : 'Unified'}
            </button>
          ))}
        </div>
      </div>

      <pre aria-label={`Diff of ${diff.path}`} className="min-w-full overflow-x-auto font-mono text-[12.5px] leading-[1.55] text-foreground">
        {split
          ? toSplit(lines).map((row, i) =>
              row.hunk !== undefined ? (
                <div key={i} className={`whitespace-pre px-3 py-0.5 ${TONE.hunk}`}>
                  {row.hunk}
                </div>
              ) : (
                <div key={i} className="grid grid-cols-2 divide-x divide-border">
                  <Cell line={row.left} side="old" />
                  <Cell line={row.right} side="new" />
                </div>
              ),
            )
          : lines.map((line, i) =>
              line.kind === 'hunk' ? (
                <div key={i} className={`whitespace-pre px-3 py-0.5 ${TONE.hunk}`}>
                  {line.text}
                </div>
              ) : (
                <div
                  key={i}
                  ref={line.newNo === highlightLine ? (el) => el?.scrollIntoView({ block: 'center' }) : undefined}
                  aria-current={line.newNo === highlightLine ? 'true' : undefined}
                  className={`flex whitespace-pre px-2 ${TONE[line.kind]} ${line.newNo === highlightLine ? 'outline outline-1 outline-ring' : ''}`}
                >
                  <span className={num}>{line.oldNo ?? ''}</span>
                  <span className={num}>{line.newNo ?? ''}</span>
                  <span aria-hidden="true" className={`w-4 shrink-0 select-none ${MARK_TONE[line.kind]}`}>
                    {MARK[line.kind]}
                  </span>
                  <span>{line.text}</span>
                </div>
              ),
            )}
      </pre>
    </div>
  )
}

function Cell({ line, side }: { line: DiffLine | null; side: 'old' | 'new' }) {
  if (!line) {
    return <div className="bg-muted/35" />
  }

  const changed = line.kind !== 'ctx'
  return (
    <div className={`flex min-w-0 whitespace-pre px-1.5 ${changed ? TONE[line.kind] : 'text-foreground'}`}>
      <span className={num}>{side === 'old' ? line.oldNo : line.newNo}</span>
      <span aria-hidden="true" className={`w-4 shrink-0 select-none ${changed ? MARK_TONE[line.kind] : 'text-muted-foreground'}`}>
        {changed ? MARK[line.kind] : ' '}
      </span>
      <span className="overflow-hidden">{line.text}</span>
    </div>
  )
}
