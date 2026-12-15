import type { FileDiff } from '../../lib/git'

type LineKind = 'add' | 'del' | 'hunk' | 'meta' | 'ctx'

function classify(line: string): LineKind {
  if (line.startsWith('@@')) {
    return 'hunk'
  }

  if (line.startsWith('+++') || line.startsWith('---') || line.startsWith('diff --git') || line.startsWith('index ')) {
    return 'meta'
  }

  if (line.startsWith('new file mode') || line.startsWith('deleted file mode') || line.startsWith('similarity index')) {
    return 'meta'
  }

  if (line.startsWith('rename from') || line.startsWith('rename to')) {
    return 'meta'
  }

  if (line.startsWith('+')) {
    return 'add'
  }

  if (line.startsWith('-')) {
    return 'del'
  }

  return 'ctx'
}

const STYLE: Record<LineKind, string> = {
  add: 'bg-success/15 text-foreground',
  del: 'bg-danger/15 text-foreground',
  hunk: 'bg-muted text-muted-foreground',
  meta: 'hidden',
  ctx: 'text-foreground',
}

const MARK: Record<LineKind, string> = { add: '+', del: '−', hunk: '', meta: '', ctx: ' ' }

/** Unified diff, rendered as text nodes only (never HTML), with +/− marks so changes are not colour-only. */
export function DiffView({ diff }: { diff: FileDiff }) {
  if (diff.binary) {
    return <p className="p-3 text-muted-foreground">Binary file — no text diff.</p>
  }

  if (diff.tooLarge) {
    return <p className="p-3 text-muted-foreground">File is too large to show (over 1 MB or 5 000 lines).</p>
  }

  if (!diff.patch) {
    return <p className="p-3 text-muted-foreground">No changes.</p>
  }

  const lines = diff.patch.replace(/\n$/, '').split('\n')

  return (
    <pre aria-label={`Diff of ${diff.path}`} className="min-w-full overflow-x-auto font-mono text-[12px] leading-[1.5]">
      {lines.map((line, i) => {
        const kind = classify(line)
        const body = kind === 'add' || kind === 'del' || kind === 'ctx' ? line.slice(1) : line

        return (
          <div key={i} className={`flex whitespace-pre px-2 ${STYLE[kind]}`}>
            <span aria-hidden="true" className="w-4 shrink-0 select-none text-muted-foreground">
              {MARK[kind]}
            </span>
            <span>{body}</span>
          </div>
        )
      })}
    </pre>
  )
}
