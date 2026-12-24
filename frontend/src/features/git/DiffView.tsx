import type { SelectedLineRange } from '@pierre/diffs'
import { ArrowDown, ArrowUp, Loader2 } from 'lucide-react'
import { useCallback, useEffect, useMemo, useRef, useState, type ReactNode } from 'react'
import { Button } from '../../shared/ui/Button'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { DiffCode, DiffCodeProvider, useDiffScrollArea, type DrawnDiff } from './DiffCode'
import { changeStarts, countLines, diffOfPatch } from './diffModel'
import { ChangeCounts, PathLabel } from './diffRows'
import { getDiffViewPrefs, setDiffViewMode, useDiffViewPrefs } from './diffStore'
import type { FileDiff } from './gitApi'

export interface DiffViewProps {
  diff: FileDiff
  highlightLine?: number
  onLoadAnyway?: () => void
  loadingAnyway?: boolean
  /** Buttons for this file, such as Stage and Undo. */
  actions?: ReactNode
}

/** The diff of one file from a Git patch, unified or side by side. */
export function DiffView({ diff, highlightLine, onLoadAnyway, loadingAnyway = false, actions }: DiffViewProps) {
  const [split, setSplit] = useState(() => getDiffViewPrefs().mode === 'split')
  const { wrapText } = useDiffViewPrefs()
  const fileDiff = useMemo(() => (diff.patch ? diffOfPatch(diff.path, diff.patch) : null), [diff.path, diff.patch])
  const changes = useMemo(() => (fileDiff ? changeStarts(fileDiff) : []), [fileDiff])
  const counts = useMemo(() => (fileDiff ? countLines(fileDiff) : { additions: 0, deletions: 0 }), [fileDiff])
  const { virtualizer, attach } = useDiffScrollArea()
  const scrollRef = useRef<HTMLDivElement | null>(null)
  const setScrollArea = useCallback(
    (node: HTMLDivElement | null) => {
      scrollRef.current = node
      attach(node)
    },
    [attach],
  )
  const drawnRef = useRef<DrawnDiff | null>(null)
  const changeRef = useRef(-1)
  const selectedLines = useMemo(
    (): SelectedLineRange | null => (highlightLine === undefined ? null : { start: highlightLine, end: highlightLine, side: 'additions' }),
    [highlightLine],
  )
  const handleDrawn = useCallback((drawn: DrawnDiff | null) => {
    drawnRef.current = drawn
  }, [])

  // Show the line that a finding is about.
  useEffect(() => {
    if (highlightLine !== undefined) {
      drawnRef.current?.scrollToLine(highlightLine, 'center', () => undefined)
    }
  }, [highlightLine, fileDiff, split])

  const goToChange = (step: 1 | -1) => {
    changeRef.current = Math.max(0, Math.min(changes.length - 1, changeRef.current + step))
    const change = changes[changeRef.current]
    const area = scrollRef.current
    const position = change && drawnRef.current?.getLinePosition(change.line, change.side)

    if (area && position) {
      area.scrollTop = position.top - area.clientHeight / 3
    }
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

  if (!fileDiff) {
    const message = diff.oldPath
      ? `Renamed from ${diff.oldPath}, no content changes`
      : diff.untracked || /^(?:new|deleted) file mode /m.test(diff.patch)
        ? 'Empty file'
        : diff.patch ? 'No content changes' : 'No changes.'
    return <p className="break-all p-4 text-ui text-muted-foreground">{message}</p>
  }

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
          additions={counts.additions}
          deletions={counts.deletions}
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

      <div ref={setScrollArea} role="region" aria-label={`Diff of ${diff.path}`} className="min-h-0 flex-1 overflow-y-auto bg-background">
        <DiffCodeProvider virtualizer={virtualizer}>
          <DiffCode diff={fileDiff} mode={split ? 'split' : 'unified'} wrap={wrapText} selectedLines={selectedLines} onDrawn={handleDrawn} />
        </DiffCodeProvider>
      </div>
    </div>
  )
}
