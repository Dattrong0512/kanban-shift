import { useMemo } from 'react'
import { computeLineDiff, splitLogicalLines } from '../git/diffCompute'

/** More lines than this say little in a small pane. The full error is one click away. */
const MAX_LINES = 60

const LINE = {
  add: { background: 'bg-diff-add-bg', marker: '+', label: 'actual' },
  del: { background: 'bg-diff-del-bg', marker: '-', label: 'expected' },
  ctx: { background: '', marker: ' ', label: null },
} as const

/** What the test expected (-) and what it got (+). */
export function AssertionDiff({ expected, actual }: { expected: string; actual: string }) {
  const lines = useMemo(() => computeLineDiff(splitLogicalLines(expected), splitLogicalLines(actual)), [expected, actual])

  return (
    <figure className="overflow-hidden rounded-card border border-border">
      <figcaption className="flex gap-4 border-b border-border bg-surface px-3 py-1 text-meta text-muted-foreground">
        <span>
          <span aria-hidden="true">- </span>Expected
        </span>
        <span>
          <span aria-hidden="true">+ </span>Actual
        </span>
      </figcaption>
      <div className="max-h-72 overflow-auto py-1 font-mono text-code text-foreground">
        {lines.slice(0, MAX_LINES).map((line, index) => {
          const { background, marker, label } = LINE[line.kind]
          return (
            <div key={index} className={`flex whitespace-pre-wrap break-words px-3 ${background}`}>
              <span aria-hidden="true" className="w-5 shrink-0 select-none">
                {marker}
              </span>
              {label && <span className="sr-only">{label}: </span>}
              <span className="min-w-0 flex-1">{line.text}</span>
            </div>
          )
        })}
      </div>
      {lines.length > MAX_LINES && (
        <p className="border-t border-border px-3 py-1 text-meta text-muted-foreground">{lines.length - MAX_LINES} more lines. See the full error.</p>
      )}
    </figure>
  )
}
