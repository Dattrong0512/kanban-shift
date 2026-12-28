import { Virtualizer, type FileDiffMetadata, type SelectedLineRange, type VirtualFileMetrics, type VirtualizedFileDiff } from '@pierre/diffs'
import { Editor, type EditorFactory } from '@pierre/diffs/edit'
import { EditProvider, FileDiff, VirtualizerContext, WorkerPoolContextProvider, type FileDiffOptions } from '@pierre/diffs/react'
import { useCallback, useMemo, useState, type ReactNode, type RefCallback } from 'react'
import { ensureGlobalStyleNonce } from '../agents/terminalTheme'
import type { DiffDisplayMode } from './diffStore'
import { DIFF_THEMES } from './diffTheme'

/**
 * Uses the diff colors as they are: the library would mix them with the background. The + and − signs are next to the line numbers,
 * because the library's own signs, next to the code, put the text cursor one character off.
 */
const DIFF_CSS = `
[data-gutter-buffer], [data-column-number], [data-line], [data-no-newline] { --mix-light: 0%; --mix-dark: 0%; }
[data-diff-span] { border-radius: 2px; }
[data-column-number][data-line-type]::before { width: 2ch; height: 1lh; background: none; text-align: center; }
[data-column-number][data-line-type=change-addition]::before { content: '+'; color: var(--diffs-addition-base); }
[data-column-number][data-line-type=change-deletion]::before { content: '−'; color: var(--diffs-deletion-base); }
`

/** Files up to this size (both versions, in characters) are colored in the page. Longer ones go to a worker. */
const COLOR_IN_PAGE_CHARS = 6000

/** How far above and below the viewport lines are drawn, in pixels. */
const OVERSCROLL = 300

/**
 * Lines are added and removed in blocks. The library's blocks of 50 draw far more lines than the viewport and its margin need.
 * The line height is `--diffs-line-height` of `.diff-code`; the other sizes are the library's own.
 */
const LINE_METRICS: VirtualFileMetrics = { hunkLineCount: 10, lineHeight: 19, diffHeaderHeight: 44, spacing: 8 }

const createEditor: EditorFactory<undefined, undefined> = (type, options, key) => new Editor(type, options, key)

const createWorker = () => new Worker(new URL('./diffWorker.ts', import.meta.url), { type: 'module' })

const POOL_OPTIONS = { workerFactory: createWorker, poolSize: 1, mainThreadMaxCharacters: COLOR_IN_PAGE_CHARS }
const POOL_COLORS = { theme: DIFF_THEMES, lineDiffType: 'word-alt' } as const

/** Everything the diffs below it share: coloring in the background, editing, and drawing only the lines near the viewport. */
export function DiffCodeProvider({ virtualizer, children }: { virtualizer: Virtualizer | undefined; children: ReactNode }) {
  const content = (
    <EditProvider createEditor={createEditor}>
      <VirtualizerContext value={virtualizer}>{children}</VirtualizerContext>
    </EditProvider>
  )

  return typeof Worker === 'undefined' ? (
    content
  ) : (
    <WorkerPoolContextProvider poolOptions={POOL_OPTIONS} highlighterOptions={POOL_COLORS}>
      {content}
    </WorkerPoolContextProvider>
  )
}

/** A virtualizer and the ref for the element that scrolls. Without `IntersectionObserver` every line is drawn. */
export function useDiffScrollArea(): { virtualizer: Virtualizer | undefined; attach: RefCallback<HTMLElement> } {
  const [virtualizer] = useState(() => {
    // The library adds `<style>` elements, and the content security policy only allows those with this page's nonce.
    ensureGlobalStyleNonce()
    return typeof IntersectionObserver === 'undefined' ? undefined : new Virtualizer({ overscrollSize: OVERSCROLL })
  })
  const attach = useCallback(
    (node: HTMLElement | null) => {
      if (node) {
        virtualizer?.setup(node)
      } else {
        virtualizer?.cleanUp()
      }
    },
    [virtualizer],
  )

  return { virtualizer, attach }
}

/** The drawn diff, to find where a line is. */
export type DrawnDiff = VirtualizedFileDiff

export interface DiffCodeEdit {
  /** Keeps the draft and its undo history while the diff is scrolled away. */
  stateKey: string
  /** Line to put the cursor on; without it, the first line in view. */
  line?: number
  onChange: (text: string) => void
}

export interface DiffCodeProps {
  diff: FileDiffMetadata
  mode: DiffDisplayMode
  wrap: boolean
  selectedLines?: SelectedLineRange | null
  edit?: DiffCodeEdit | null
  /** Asked when an edit ends: whether the edited text stays on screen. */
  keepResult?: () => boolean
  /** Called with the drawn diff, and with null when it goes away. */
  onDrawn?: (drawn: DrawnDiff | null) => void
}

/** The lines of one file, drawn by `@pierre/diffs`. Its styles are in `index.css` under `.diff-code`. */
export function DiffCode({ diff, mode, wrap, selectedLines, edit, keepResult, onDrawn }: DiffCodeProps) {
  const options = useMemo(
    (): FileDiffOptions<undefined, undefined> => ({
      theme: DIFF_THEMES,
      diffStyle: mode,
      overflow: wrap ? 'wrap' : 'scroll',
      diffIndicators: 'bars',
      // A patch only has the lines around a change, so there is nothing to expand.
      hunkSeparators: diff.isPartial ? 'metadata' : 'line-info-basic',
      lineDiffType: 'word-alt',
      disableFileHeader: true,
      unsafeCSS: DIFF_CSS,
      onPostRender: (_node, instance, phase) => {
        if (phase !== 'update') {
          onDrawn?.(phase === 'mount' && 'getLinePosition' in instance ? (instance as DrawnDiff) : null)
        }
      },
    }),
    [mode, wrap, diff.isPartial, onDrawn],
  )

  return (
    <FileDiff
      className="diff-code"
      fileDiff={diff}
      options={options}
      metrics={LINE_METRICS}
      selectedLines={selectedLines}
      edit={Boolean(edit)}
      editStateKey={edit?.stateKey}
      editorOptions={edit ? { onAttach: (editor) => editor.focus({ lineNumber: edit.line ?? 'first-visible' }) } : undefined}
      onEditChange={(event) => edit?.onChange(event.file.contents)}
      onEditComplete={() => (keepResult?.() ? 'accept' : 'reject')}
    />
  )
}
