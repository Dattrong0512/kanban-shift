import { WORD_DIFF_ADD_CLASS, WORD_DIFF_DEL_CLASS, type StyledDiffSpan } from './wordDiff'
import type { RenderedSplitSide, RenderedUnifiedLine } from './diffCompute'

type LineKind = 'ctx' | 'del' | 'add'

const LINE_BG: Record<LineKind, string> = {
  add: 'bg-diff-add-bg',
  del: 'bg-diff-del-bg',
  ctx: 'bg-background',
}

const GUTTER: Record<LineKind, string> = {
  add: 'bg-diff-add-gutter text-foreground',
  del: 'bg-diff-del-gutter text-foreground',
  ctx: 'bg-surface/60 text-muted-foreground',
}

const MARKER: Record<LineKind, { text: string; tone: string }> = {
  add: { text: '+', tone: 'text-success font-semibold' },
  del: { text: '−', tone: 'text-danger font-semibold' },
  ctx: { text: ' ', tone: 'text-muted-foreground' },
}

function Marker({ kind }: { kind: LineKind }) {
  return (
    <span aria-hidden="true" className={`w-5 shrink-0 select-none text-center ${MARKER[kind].tone}`}>
      {MARKER[kind].text}
    </span>
  )
}

/** Wrapped lines continue one step deeper than the line starts, so the structure of the code stays visible. Index: indent / 2. */
const HANGING_INDENT = [
  'pl-[2ch] indent-[-2ch]',
  'pl-[4ch] indent-[-4ch]',
  'pl-[6ch] indent-[-6ch]',
  'pl-[8ch] indent-[-8ch]',
  'pl-[10ch] indent-[-10ch]',
  'pl-[12ch] indent-[-12ch]',
  'pl-[14ch] indent-[-14ch]',
  'pl-[16ch] indent-[-16ch]',
  'pl-[18ch] indent-[-18ch]',
] as const

function hangingIndent(spans: readonly StyledDiffSpan[]): string {
  let width = 0

  for (const span of spans) {
    for (const char of span.text) {
      if (char !== ' ' && char !== '\t') {
        return HANGING_INDENT[Math.min(HANGING_INDENT.length - 1, Math.floor(width / 2))]!
      }

      width += char === '\t' ? 4 : 1
    }
  }

  return ''
}

/** A path that keeps the file name visible: only the folder is cut off when there is no room. */
export function PathLabel({ path }: { path: string }) {
  const cut = path.replace(/\/+$/, '').lastIndexOf('/') + 1

  return (
    <span className="flex min-w-0">
      {cut > 0 && <span className="truncate text-muted-foreground">{path.slice(0, cut)}</span>}
      <span className="max-w-full shrink-0 truncate">{path.slice(cut)}</span>
    </span>
  )
}

/** One line of a unified diff: both line numbers, the sign and the code, colored over the full width. */
export function UnifiedRow({ row, wrapClass, changeStart = false }: {
  row: Omit<RenderedUnifiedLine, 'type' | 'key'>
  wrapClass: string
  changeStart?: boolean
}) {
  return (
    <div
      data-diff-line={row.kind}
      data-change-start={changeStart || undefined}
      className={`flex min-w-0 flex-1 text-foreground ${LINE_BG[row.kind]}`}
    >
      <span className={`w-10 shrink-0 select-none pr-2 text-right tabular-nums ${GUTTER[row.kind]}`}>{row.oldNo ?? ''}</span>
      <span className={`w-10 shrink-0 select-none border-r border-border/60 pr-2 text-right tabular-nums ${GUTTER[row.kind]}`}>
        {row.newNo ?? ''}
      </span>
      <Marker kind={row.kind} />
      <span className={`min-w-0 flex-1 pr-3 ${wrapClass} ${hangingIndent(row.spans)}`}>
        <HighlightedCodeSpans spans={row.spans} kind={row.kind} />
      </span>
    </div>
  )
}

/** One side of a side-by-side line. A line that the other version does not have leaves a hatched gap. */
export function SplitCell({ side, wrapClass }: { side: RenderedSplitSide | null; wrapClass: string }) {
  if (!side) {
    return <div aria-hidden="true" className="diff-empty min-h-[20px]" />
  }

  return (
    <div data-diff-line={side.kind} className={`flex min-w-0 text-foreground ${LINE_BG[side.kind]}`}>
      <span className={`w-10 shrink-0 select-none border-r border-border/60 pr-2 text-right tabular-nums ${GUTTER[side.kind]}`}>
        {side.lineNo ?? ''}
      </span>
      <Marker kind={side.kind} />
      <span className={`min-w-0 flex-1 pr-2 ${wrapClass} ${hangingIndent(side.spans)}`}>
        <HighlightedCodeSpans spans={side.spans} kind={side.kind} />
      </span>
    </div>
  )
}

function HighlightedCodeSpans({ spans, kind }: { spans: readonly StyledDiffSpan[]; kind: LineKind }) {
  if (spans.length === 0) {
    return <>&nbsp;</>
  }

  const wordClass = kind === 'add' ? WORD_DIFF_ADD_CLASS : kind === 'del' ? WORD_DIFF_DEL_CLASS : ''

  return (
    <>
      {spans.map((span, idx) => {
        const classes = [span.syntaxClass ?? '', span.changed ? wordClass : ''].filter(Boolean).join(' ')

        // Plain text needs no element, which keeps a long diff light.
        if (!classes) {
          return span.text
        }

        return (
          <span key={idx} className={classes}>
            {span.text}
          </span>
        )
      })}
    </>
  )
}

/** "18 changes −48 +52", as in the header of an IDE's compare window. */
export function ChangeCounts({ changes, additions, deletions }: { changes?: number; additions: number; deletions: number }) {
  return (
    <span className="flex shrink-0 items-center gap-1.5 font-mono text-code tabular-nums">
      {changes !== undefined && (
        <span className="font-sans text-meta text-muted-foreground">
          {changes} {changes === 1 ? 'change' : 'changes'}
        </span>
      )}
      <span className="text-danger">−{deletions}</span>
      <span className="text-success">+{additions}</span>
    </span>
  )
}
