import { useState } from 'react'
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

const META = ['+++', '---', 'diff --git', 'index ', 'new file mode', 'deleted file mode', 'similarity index', 'rename from', 'rename to', '\\ No newline']
const HUNK = /^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@/

/** Unified patch → numbered lines (metadata dropped). */
export function parsePatch(patch: string): DiffLine[] {
  const out: DiffLine[] = []
  let oldNo = 0
  let newNo = 0

  for (const line of patch.replace(/\n$/, '').split('\n')) {
    const hunk = HUNK.exec(line)
    if (hunk) {
      oldNo = Number(hunk[1])
      newNo = Number(hunk[2])
      out.push({ kind: 'hunk', text: line, oldNo: null, newNo: null })
    } else if (META.some((m) => line.startsWith(m))) {
      continue
    } else if (line.startsWith('+')) {
      out.push({ kind: 'add', text: line.slice(1), oldNo: null, newNo: newNo++ })
    } else if (line.startsWith('-')) {
      out.push({ kind: 'del', text: line.slice(1), oldNo: oldNo++, newNo: null })
    } else {
      out.push({ kind: 'ctx', text: line.slice(1), oldNo: oldNo++, newNo: newNo++ })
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
      while (i < lines.length && lines[i]!.kind === 'del') dels.push(lines[i++]!)
      while (i < lines.length && lines[i]!.kind === 'add') adds.push(lines[i++]!)
      for (let k = 0; k < Math.max(dels.length, adds.length); k++) {
        rows.push({ left: dels[k] ?? null, right: adds[k] ?? null })
      }
    }
  }

  return rows
}

const TONE: Record<Kind, string> = { add: 'bg-success/15', del: 'bg-danger/15', ctx: '', hunk: 'bg-muted text-muted-foreground' }
const MARK: Record<Kind, string> = { add: '+', del: '−', ctx: ' ', hunk: '' }
const num = 'w-10 shrink-0 select-none pr-2 text-right text-muted-foreground'

/** Text-only diff (never HTML) with +/− marks and line numbers, so changes are not colour-only. Unified or side by side. */
export function DiffView({ diff, highlightLine }: { diff: FileDiff; highlightLine?: number }) {
  const [split, setSplit] = useState(false)

  if (diff.binary) {
    return <p className="p-3 text-muted-foreground">Binary file — no text diff.</p>
  }

  if (diff.tooLarge) {
    return <p className="p-3 text-muted-foreground">File is too large to show (over 1 MB or 5 000 lines).</p>
  }

  if (!diff.patch) {
    return <p className="p-3 text-muted-foreground">No changes.</p>
  }

  const lines = parsePatch(diff.patch)

  return (
    <div className="flex min-w-0 flex-col">
      <div role="group" aria-label="Diff layout" className="flex justify-end gap-1 border-b border-border px-2 py-1 text-[12px]">
        {[false, true].map((s) => (
          <button
            key={String(s)}
            type="button"
            aria-pressed={split === s}
            onClick={() => setSplit(s)}
            className={`rounded-badge px-2 py-0.5 ${split === s ? 'bg-muted font-semibold' : 'text-muted-foreground hover:bg-muted'}`}
          >
            {s ? 'Split' : 'Unified'}
          </button>
        ))}
      </div>
      <pre aria-label={`Diff of ${diff.path}`} className="min-w-full overflow-x-auto font-mono text-[12px] leading-[1.5]">
        {split
          ? toSplit(lines).map((row, i) =>
              row.hunk !== undefined ? (
                <div key={i} className={`whitespace-pre px-2 ${TONE.hunk}`}>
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
                <div key={i} className={`whitespace-pre px-2 ${TONE.hunk}`}>
                  {line.text}
                </div>
              ) : (
                <div
                  key={i}
                  ref={line.newNo === highlightLine ? (el) => el?.scrollIntoView({ block: 'center' }) : undefined}
                  aria-current={line.newNo === highlightLine ? 'true' : undefined}
                  className={`flex whitespace-pre px-1 ${TONE[line.kind]} ${line.newNo === highlightLine ? 'outline outline-1 outline-ring' : ''}`}
                >
                  <span className={num}>{line.oldNo ?? ''}</span>
                  <span className={num}>{line.newNo ?? ''}</span>
                  <span aria-hidden="true" className="w-4 shrink-0 select-none text-muted-foreground">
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
    return <div className="bg-muted/40" />
  }

  const changed = line.kind !== 'ctx'
  return (
    <div className={`flex min-w-0 whitespace-pre px-1 ${changed ? TONE[line.kind] : ''}`}>
      <span className={num}>{side === 'old' ? line.oldNo : line.newNo}</span>
      <span aria-hidden="true" className="w-4 shrink-0 select-none text-muted-foreground">
        {changed ? MARK[line.kind] : ' '}
      </span>
      <span className="overflow-hidden">{line.text}</span>
    </div>
  )
}
