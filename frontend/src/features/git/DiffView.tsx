import { observeElementRect, useVirtualizer } from '@tanstack/react-virtual'
import { ArrowDown, ArrowUp, Loader2 } from 'lucide-react'
import { memo, useEffect, useImperativeHandle, useMemo, useRef, useState, type ClipboardEvent, type MouseEvent, type ReactNode, type Ref } from 'react'
import { Button } from '../../shared/ui/Button'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { highlightCodeLines, type HighlightedLine } from './diffHighlight'
import { ChangeCounts, PathLabel, SplitCell, UnifiedRow } from './diffRows'
import { getDiffViewPrefs, setDiffViewMode } from './diffStore'
import type { FileDiff } from './gitApi'
import { computeWordDiff, mergeSyntaxAndWordDiff, type StyledDiffSpan } from './wordDiff'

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

export interface DiffViewProps {
  diff: FileDiff
  highlightLine?: number
  onLoadAnyway?: () => void
  loadingAnyway?: boolean
  /** Buttons for this file, such as Stage and Undo. */
  actions?: ReactNode
}

export const VIRTUALIZE_LINE_THRESHOLD = 400
export const DIFF_ROW_HEIGHT = 20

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

type Side = 'old' | 'new'

/** The colored text of a line. Lines of both versions are colored as code, each version on its own. */
type SpansOf = (line: DiffLine, side: Side) => readonly StyledDiffSpan[]

function colorSide(path: string, lines: readonly DiffLine[], skipped: Kind, out: Map<DiffLine, HighlightedLine>): void {
  let hunk: DiffLine[] = []

  const flush = () => {
    const colored = highlightCodeLines(path, hunk.map((line) => line.text))
    hunk.forEach((line, i) => out.set(line, colored[i] ?? []))
    hunk = []
  }

  for (const line of lines) {
    if (line.kind === 'hunk') {
      flush()
    } else if (line.kind !== skipped) {
      hunk.push(line)
    }
  }

  flush()
}

/** Colors a patch and marks the words that differ between a removed line and the line that replaced it. */
function buildSpans(diff: FileDiff, lines: readonly DiffLine[]): SpansOf {
  const colors: Record<Side, Map<DiffLine, HighlightedLine>> = { old: new Map(), new: new Map() }
  colorSide(diff.oldPath ?? diff.path, lines, 'add', colors.old)
  colorSide(diff.path, lines, 'del', colors.new)
  const partners = new Map<DiffLine, DiffLine>()

  for (const { left, right } of toSplit([...lines])) {
    if (left?.kind === 'del' && right?.kind === 'add') {
      partners.set(left, right)
      partners.set(right, left)
    }
  }

  return (line, side) => {
    const tokens = colors[side].get(line) ?? []
    const partner = partners.get(line)

    if (!partner) {
      return mergeSyntaxAndWordDiff(tokens, line.text ? [{ text: line.text, changed: false }] : [])
    }

    return line.kind === 'del'
      ? mergeSyntaxAndWordDiff(tokens, computeWordDiff(line.text, partner.text, true).oldSegments)
      : mergeSyntaxAndWordDiff(tokens, computeWordDiff(partner.text, line.text, true).newSegments)
  }
}

const isChangedRow = (row: SplitRow) => row.hunk === undefined && (row.left?.kind === 'del' || row.right?.kind === 'add')

/** The first row of every change, for the arrow buttons. */
function findChanges(count: number, changed: (index: number) => boolean): number[] {
  return Array.from({ length: count }, (_, i) => i).filter((i) => changed(i) && (i === 0 || !changed(i - 1)))
}

function findRowIndexFromNode(node: Node | null): number | null {
  let current: Node | null = node

  while (current) {
    if (current instanceof HTMLElement && current.dataset.diffRow !== undefined) {
      const parsed = Number(current.dataset.diffRow)
      return Number.isNaN(parsed) ? null : parsed
    }

    current = current.parentNode
  }

  return null
}

function rowText(lines: readonly DiffLine[], splitRows: readonly SplitRow[], split: boolean, index: number): string {
  if (!split) {
    return lines[index]?.text ?? ''
  }

  const row = splitRows[index]

  if (!row) {
    return ''
  }

  if (row.hunk !== undefined) {
    return row.hunk
  }

  return (row.right ?? row.left)?.text ?? ''
}

/** Text-only diff (never HTML) with code colors, full-width changed lines and line numbers. Unified or side by side. */
export function DiffView({ diff, highlightLine, onLoadAnyway, loadingAnyway = false, actions }: DiffViewProps) {
  const [split, setSplit] = useState(() => getDiffViewPrefs().mode === 'split')
  const lines = useMemo(() => (diff.patch ? parsePatch(diff.patch) : []), [diff.patch])
  const splitRows = useMemo(() => toSplit(lines), [lines])
  const spansOf = useMemo(() => buildSpans(diff, lines), [diff, lines])
  const changes = useMemo(
    () =>
      split
        ? findChanges(splitRows.length, (i) => isChangedRow(splitRows[i]!))
        : findChanges(lines.length, (i) => lines[i]!.kind === 'add' || lines[i]!.kind === 'del'),
    [split, lines, splitRows],
  )
  const bodyRef = useRef<DiffBodyHandle>(null)
  const changeRef = useRef(-1)

  const goToChange = (step: 1 | -1) => {
    changeRef.current = Math.max(0, Math.min(changes.length - 1, changeRef.current + step))
    bodyRef.current?.showRow(changes[changeRef.current]!)
  }

  if (diff.kind === 'nestedRepository') {
    const displayPath = diff.path.replace(/\/+$/, '')
    return (
      <p className="p-4 text-ui text-muted-foreground">
        <InlineCodeText
          text={`\`${displayPath}\` is a separate Git repository inside this workspace, so its files are not shown here.`}
        />
      </p>
    )
  }

  if (diff.kind === 'directory') {
    const displayPath = diff.path.replace(/\/+$/, '')
    return (
      <p className="p-4 text-ui text-muted-foreground">
        <InlineCodeText text={`\`${displayPath}\` is a directory, so no file diff is shown.`} />
      </p>
    )
  }

  if (diff.kind === 'symlink' && !diff.patch) {
    return (
      <p className="p-4 text-ui text-muted-foreground">
        <InlineCodeText text={`\`${diff.path}\` is a symbolic link.`} />
      </p>
    )
  }

  if (diff.binary) {
    return <p className="p-4 text-ui text-muted-foreground">Binary file — no text diff.</p>
  }

  if (diff.tooLarge) {
    return (
      <div className="flex flex-wrap items-center gap-3 p-4 text-ui text-muted-foreground">
        <span>
          File is too large to show by default (over 1 MB or 5 000 lines{diff.lines > 0 ? `, ${diff.lines.toLocaleString()} lines` : ''}).
        </span>
        {onLoadAnyway && (
          <Button variant="secondary" onClick={onLoadAnyway} disabled={loadingAnyway} className="h-8 px-3 text-meta">
            {loadingAnyway && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
            <span>Load anyway</span>
          </Button>
        )}
      </div>
    )
  }

  if (lines.length === 0) {
    const message = diff.oldPath
      ? `Renamed from ${diff.oldPath}, no content changes`
      : diff.untracked || /^(?:new|deleted) file mode /m.test(diff.patch)
        ? 'Empty file'
        : diff.patch ? 'No content changes' : 'No changes.'
    return <p className="break-all p-4 text-ui text-muted-foreground">{message}</p>
  }

  const shouldVirtualize = lines.length > VIRTUALIZE_LINE_THRESHOLD
  const Body = shouldVirtualize ? VirtualizedDiffBody : PlainDiffBody

  return (
    <div className="flex h-full min-h-0 min-w-0 flex-1 flex-col bg-surface">
      <div className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-1 border-b border-border bg-surface px-3 py-1.5">
        <span className="flex shrink-0 items-center gap-0.5">
          {([-1, 1] as const).map((step) => (
            <Button
              key={step}
              variant="icon"
              aria-label={step < 0 ? 'Previous change' : 'Next change'}
              title={step < 0 ? 'Previous change' : 'Next change'}
              disabled={changes.length === 0}
              onClick={() => goToChange(step)}
              className="size-6"
            >
              {step < 0 ? <ArrowUp aria-hidden="true" className="size-3.5" /> : <ArrowDown aria-hidden="true" className="size-3.5" />}
            </Button>
          ))}
        </span>
        <span className="min-w-0 flex-1 font-mono text-code text-foreground" title={diff.path}>
          <PathLabel path={diff.path} />
        </span>
        <ChangeCounts
          changes={changes.length}
          additions={lines.filter((line) => line.kind === 'add').length}
          deletions={lines.filter((line) => line.kind === 'del').length}
        />
        {actions}
        <div role="group" aria-label="Diff layout" className="inline-flex shrink-0 items-center rounded-pill border border-border bg-muted p-0.5 text-meta">
          {[false, true].map((s) => (
            <button
              key={String(s)}
              type="button"
              aria-pressed={split === s}
              onClick={() => {
                changeRef.current = -1
                setSplit(s)
                setDiffViewMode(s ? 'split' : 'unified')
              }}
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

      <Body
        ref={bodyRef}
        path={diff.path}
        lines={lines}
        splitRows={splitRows}
        split={split}
        spansOf={spansOf}
        highlightLine={highlightLine}
      />
    </div>
  )
}

interface DiffBodyHandle {
  showRow: (index: number) => void
}

interface DiffBodyProps {
  ref: Ref<DiffBodyHandle>
  path: string
  lines: readonly DiffLine[]
  splitRows: readonly SplitRow[]
  split: boolean
  spansOf: SpansOf
  highlightLine?: number
}

function PlainDiffBody({ ref, path, lines, splitRows, split, spansOf, highlightLine }: DiffBodyProps) {
  const scrollRef = useRef<HTMLDivElement>(null)
  useImperativeHandle(ref, () => ({
    showRow: (index) => scrollRef.current?.querySelector(`[data-diff-row="${index}"]`)?.scrollIntoView?.({ block: 'center' }),
  }))

  return (
    <div ref={scrollRef} className="min-h-0 flex-1 overflow-auto">
      <pre aria-label={`Diff of ${path}`} className="min-w-full font-mono text-code text-foreground">
        {split
          ? splitRows.map((row, i) => <SplitDiffRow key={i} index={i} row={row} spansOf={spansOf} />)
          : lines.map((line, i) => (
              <UnifiedDiffRow
                key={i}
                index={i}
                line={line}
                spansOf={spansOf}
                highlighted={line.newNo !== null && line.newNo === highlightLine}
                autoScrollHighlight
              />
            ))}
      </pre>
    </div>
  )
}

function VirtualizedDiffBody({ ref, path, lines, splitRows, split, spansOf, highlightLine }: DiffBodyProps) {
  const scrollRef = useRef<HTMLDivElement>(null)
  const dragStartRowRef = useRef<number | null>(null)
  const rowCount = split ? splitRows.length : lines.length

  // TanStack Virtual intentionally exposes an imperative virtualizer API bound to the scroll ref.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer<HTMLDivElement, HTMLDivElement>({
    count: rowCount,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => DIFF_ROW_HEIGHT,
    // Side by side, a long line wraps, so a row can be higher than one line.
    measureElement: (row) => row.offsetHeight || DIFF_ROW_HEIGHT,
    overscan: 16,
    initialRect: { width: 800, height: 600 },
    observeElementRect: (instance, cb) =>
      observeElementRect(instance, (rect) => {
        if (rect.height === 0 && rect.width === 0) {
          cb({ width: 800, height: 600 })
          return
        }

        cb(rect)
      }),
  })

  useImperativeHandle(ref, () => ({
    showRow: (index) => virtualizer.scrollToIndex(index, { align: 'center' }),
  }))

  useEffect(() => {
    if (highlightLine === undefined) {
      return
    }

    const index = split
      ? splitRows.findIndex((row) => row.right?.newNo === highlightLine)
      : lines.findIndex((line) => line.newNo === highlightLine)

    if (index >= 0) {
      virtualizer.scrollToIndex(index, { align: 'center' })
    }
  }, [highlightLine, lines, split, splitRows, virtualizer])

  const handleMouseDown = (e: MouseEvent<HTMLPreElement>) => {
    dragStartRowRef.current = findRowIndexFromNode(e.target as Node)
  }

  const handleCopy = (e: ClipboardEvent<HTMLPreElement>) => {
    const selection = window.getSelection()

    if (!selection || selection.isCollapsed) {
      return
    }

    const anchorRow = findRowIndexFromNode(selection.anchorNode)
    const focusRow = findRowIndexFromNode(selection.focusNode)
    const dragStart = dragStartRowRef.current

    // Only synthesize clipboard text when the user scrolled past the overscan window and detached the original anchor row.
    if (dragStart !== null && focusRow !== null && anchorRow !== dragStart && Math.abs(focusRow - dragStart) > 1) {
      const start = Math.min(dragStart, focusRow)
      const end = Math.max(dragStart, focusRow)
      const copied: string[] = []

      for (let i = start; i <= end; i += 1) {
        copied.push(rowText(lines, splitRows, split, i))
      }

      e.clipboardData.setData('text/plain', copied.join('\n'))
      e.preventDefault()
    }
  }

  const virtualItems = virtualizer.getVirtualItems()
  const paddingTop = virtualItems.length > 0 ? virtualItems[0]!.start : 0
  const paddingBottom =
    virtualItems.length > 0
      ? Math.max(0, virtualizer.getTotalSize() - virtualItems[virtualItems.length - 1]!.end)
      : 0

  return (
    <div ref={scrollRef} className="min-h-0 flex-1 overflow-auto">
      <pre
        aria-label={`Diff of ${path}`}
        data-virtualized="true"
        onMouseDown={handleMouseDown}
        onCopy={handleCopy}
        className="min-w-full font-mono text-code text-foreground"
      >
        {paddingTop > 0 && <div aria-hidden="true" style={{ height: `${paddingTop}px` }} />}
        {virtualItems.map((item) => (
          <div key={item.index} data-index={item.index} ref={virtualizer.measureElement}>
            {split ? (
              <SplitDiffRow index={item.index} row={splitRows[item.index]!} spansOf={spansOf} />
            ) : (
              <UnifiedDiffRow
                index={item.index}
                line={lines[item.index]!}
                spansOf={spansOf}
                highlighted={lines[item.index]!.newNo !== null && lines[item.index]!.newNo === highlightLine}
                autoScrollHighlight={false}
              />
            )}
          </div>
        ))}
        {paddingBottom > 0 && <div aria-hidden="true" style={{ height: `${paddingBottom}px` }} />}
      </pre>
    </div>
  )
}

function HunkRow({ index, text }: { index: number; text: string }) {
  return (
    <div data-diff-row={index} className="whitespace-pre border-y border-border/60 bg-muted/70 px-3 py-0.5 text-muted-foreground">
      {text}
    </div>
  )
}

const UnifiedDiffRow = memo(function UnifiedDiffRow({
  index,
  line,
  spansOf,
  highlighted,
  autoScrollHighlight,
}: {
  index: number
  line: DiffLine
  spansOf: SpansOf
  highlighted: boolean
  autoScrollHighlight: boolean
}) {
  if (line.kind === 'hunk') {
    return <HunkRow index={index} text={line.text} />
  }

  return (
    <div
      data-diff-row={index}
      ref={autoScrollHighlight && highlighted ? (el) => el?.scrollIntoView?.({ block: 'center' }) : undefined}
      aria-current={highlighted ? 'true' : undefined}
      className={`flex ${highlighted ? 'outline outline-1 outline-ring' : ''}`}
    >
      <UnifiedRow
        row={{ kind: line.kind, oldNo: line.oldNo, newNo: line.newNo, spans: spansOf(line, line.kind === 'del' ? 'old' : 'new') }}
        wrapClass="whitespace-pre"
      />
    </div>
  )
})

const SplitDiffRow = memo(function SplitDiffRow({ index, row, spansOf }: { index: number; row: SplitRow; spansOf: SpansOf }) {
  if (row.hunk !== undefined) {
    return <HunkRow index={index} text={row.hunk} />
  }

  return (
    <div data-diff-row={index} className="grid grid-cols-2 divide-x divide-border">
      {(['old', 'new'] as const).map((side) => {
        const line = side === 'old' ? row.left : row.right
        return (
          <SplitCell
            key={side}
            side={
              line && line.kind !== 'hunk'
                ? { kind: line.kind, lineNo: side === 'old' ? line.oldNo : line.newNo, spans: spansOf(line, side) }
                : null
            }
            wrapClass="whitespace-pre-wrap wrap-anywhere"
          />
        )
      })}
    </div>
  )
})
