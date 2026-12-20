import { observeElementRect, useVirtualizer } from '@tanstack/react-virtual'
import { Loader2 } from 'lucide-react'
import { useEffect, useMemo, useRef, useState, type ClipboardEvent, type MouseEvent } from 'react'
import { Button } from '../../components/Button'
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

export interface DiffViewProps {
  diff: FileDiff
  highlightLine?: number
  onLoadAnyway?: () => void
  loadingAnyway?: boolean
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

/** Text-only diff (never HTML) with +/− marks, soft 10% status tints, and line numbers. Unified or side by side. */
export function DiffView({ diff, highlightLine, onLoadAnyway, loadingAnyway = false }: DiffViewProps) {
  const [split, setSplit] = useState(false)
  const lines = useMemo(() => (diff.patch ? parsePatch(diff.patch) : []), [diff.patch])
  const splitRows = useMemo(() => (split ? toSplit(lines) : []), [split, lines])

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
    return (
      <div className="flex flex-wrap items-center gap-3 p-4 text-[13px] text-muted-foreground">
        <span>
          File is too large to show by default (over 1 MB or 5 000 lines{diff.lines > 0 ? `, ${diff.lines.toLocaleString()} lines` : ''}).
        </span>
        {onLoadAnyway && (
          <Button variant="secondary" onClick={onLoadAnyway} disabled={loadingAnyway} className="h-8 px-3 text-[12.5px]">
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
    return <p className="break-all p-4 text-[13px] text-muted-foreground">{message}</p>
  }

  const shouldVirtualize = lines.length > VIRTUALIZE_LINE_THRESHOLD

  return (
    <div className="flex h-full min-h-0 min-w-0 flex-1 flex-col bg-surface">
      <div className="flex shrink-0 items-center gap-2 border-b border-border bg-surface px-3 py-1.5">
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

      {shouldVirtualize ? (
        <VirtualizedDiffBody
          path={diff.path}
          lines={lines}
          splitRows={splitRows}
          split={split}
          highlightLine={highlightLine}
        />
      ) : (
        <PlainDiffBody
          path={diff.path}
          lines={lines}
          splitRows={splitRows}
          split={split}
          highlightLine={highlightLine}
        />
      )}
    </div>
  )
}

function PlainDiffBody({
  path,
  lines,
  splitRows,
  split,
  highlightLine,
}: {
  path: string
  lines: readonly DiffLine[]
  splitRows: readonly SplitRow[]
  split: boolean
  highlightLine?: number
}) {
  return (
    <div className="min-h-0 flex-1 overflow-auto">
      <pre aria-label={`Diff of ${path}`} className="min-w-full font-mono text-[12.5px] leading-[1.55] text-foreground">
        {split
          ? splitRows.map((row, i) => <SplitDiffRow key={i} index={i} row={row} />)
          : lines.map((line, i) => <UnifiedDiffRow key={i} index={i} line={line} highlightLine={highlightLine} autoScrollHighlight />)}
      </pre>
    </div>
  )
}

function VirtualizedDiffBody({
  path,
  lines,
  splitRows,
  split,
  highlightLine,
}: {
  path: string
  lines: readonly DiffLine[]
  splitRows: readonly SplitRow[]
  split: boolean
  highlightLine?: number
}) {
  const scrollRef = useRef<HTMLDivElement>(null)
  const dragStartRowRef = useRef<number | null>(null)
  const rowCount = split ? splitRows.length : lines.length

  // TanStack Virtual intentionally exposes an imperative virtualizer API bound to the scroll ref.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: rowCount,
    getScrollElement: () => scrollRef.current,
    estimateSize: () => DIFF_ROW_HEIGHT,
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
        className="min-w-full font-mono text-[12.5px] leading-[1.55] text-foreground"
      >
        {paddingTop > 0 && <div aria-hidden="true" style={{ height: `${paddingTop}px` }} />}
        {virtualItems.map((item) =>
          split ? (
            <SplitDiffRow key={item.index} index={item.index} row={splitRows[item.index]!} />
          ) : (
            <UnifiedDiffRow
              key={item.index}
              index={item.index}
              line={lines[item.index]!}
              highlightLine={highlightLine}
              autoScrollHighlight={false}
            />
          ),
        )}
        {paddingBottom > 0 && <div aria-hidden="true" style={{ height: `${paddingBottom}px` }} />}
      </pre>
    </div>
  )
}

function UnifiedDiffRow({
  index,
  line,
  highlightLine,
  autoScrollHighlight,
}: {
  index: number
  line: DiffLine
  highlightLine?: number
  autoScrollHighlight: boolean
}) {
  if (line.kind === 'hunk') {
    return (
      <div data-diff-row={index} className={`whitespace-pre px-3 py-0.5 ${TONE.hunk}`}>
        {line.text}
      </div>
    )
  }

  const isHighlighted = line.newNo === highlightLine
  return (
    <div
      data-diff-row={index}
      ref={autoScrollHighlight && isHighlighted ? (el) => el?.scrollIntoView?.({ block: 'center' }) : undefined}
      aria-current={isHighlighted ? 'true' : undefined}
      className={`flex whitespace-pre px-2 ${TONE[line.kind]} ${isHighlighted ? 'outline outline-1 outline-ring' : ''}`}
    >
      <span className={num}>{line.oldNo ?? ''}</span>
      <span className={num}>{line.newNo ?? ''}</span>
      <span aria-hidden="true" className={`w-4 shrink-0 select-none ${MARK_TONE[line.kind]}`}>
        {MARK[line.kind]}
      </span>
      <span>{line.text}</span>
    </div>
  )
}

function SplitDiffRow({ index, row }: { index: number; row: SplitRow }) {
  if (row.hunk !== undefined) {
    return (
      <div data-diff-row={index} className={`whitespace-pre px-3 py-0.5 ${TONE.hunk}`}>
        {row.hunk}
      </div>
    )
  }

  return (
    <div data-diff-row={index} className="grid grid-cols-2 divide-x divide-border">
      <Cell line={row.left} side="old" />
      <Cell line={row.right} side="new" />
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
