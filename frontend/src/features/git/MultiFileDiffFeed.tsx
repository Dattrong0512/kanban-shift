import { observeElementRect, useVirtualizer, type Range } from '@tanstack/react-virtual'
import {
  AlertTriangle,
  ArrowDown,
  ArrowUp,
  Check,
  ChevronDown,
  ChevronRight,
  Copy,
  Info,
  Loader2,
  Minus,
  Plus,
  RotateCw,
  Undo2,
  UnfoldVertical,
  X,
} from 'lucide-react'
import {
  createContext,
  memo,
  useCallback,
  useContext,
  useEffect,
  useImperativeHandle,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type Ref,
  type RefObject,
} from 'react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import {
  buildSplitRows,
  buildUnifiedRows,
  borrowColors,
  colorFileDiff,
  computeFileDiff,
  type ComputedFileDiff,
  type RenderedGapBar,
  type RenderedSplitLine,
  type RenderedSplitRow,
  type RenderedUnifiedLine,
  type RenderedUnifiedRow,
} from './diffCompute'
import {
  canLoadPaths,
  collapseAllDiffPaths,
  expandAllDiffPaths,
  flushDiffStoreUpdates,
  hasFileDiff,
  loadOmittedFileContent,
  loadTicketChanges,
  refreshTicketChangesForPaths,
  setActiveFileInView,
  setDiffPathCollapsed,
  setTicketChangesSnapshot,
  toggleDiffPathCollapsed,
  useCollapsedDiffPaths,
  useDiffViewPrefs,
  useWorkspaceChanges,
  type DiffDisplayMode,
} from './diffStore'
import { shouldAutoCollapse, sortDiffs } from './diffFiles'
import { ChangeCounts, PathLabel, SplitCell, UnifiedRow } from './diffRows'
import { FileTypeIcon } from './fileTypeIcon'
import type { WorkspaceChangesDto, WorkspaceFileChangeDto } from './gitApi'
import { useScrollSync } from './useScrollSync'

/** A long diff is drawn in blocks of this many rows, and only the blocks near the viewport. */
export const ROWS_PER_BLOCK = 50
/** How far outside the viewport files and blocks are drawn, so scrolling does not reach an empty area. */
const DRAW_AHEAD_PX = 800
const COLLAPSED_CARD_ESTIMATE = 48
const EXPANDED_CARD_BASE_ESTIMATE = 72
const DIFF_LINE_HEIGHT_ESTIMATE = 20
const FEED_GAP_PX = 12
const FEED_PADDING_PX = 12
/** Where the arrow buttons put a change: below the header of its file, with a few lines above it. */
const CHANGE_TOP_PX = 100
/** The arrow buttons scroll through parts that are not drawn yet, at most this often per click. */
const MAX_CHANGE_SEARCH_STEPS = 60
const ACTION_CLASS =
  'inline-flex h-6 shrink-0 cursor-pointer items-center gap-1 rounded-control px-1.5 font-sans text-meta font-medium text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-50'

function canStageFile(file: WorkspaceFileChangeDto): boolean {
  return file.kind !== 'nestedRepository' && file.status !== 'conflicted' && (file.unstaged || file.untracked)
}

/** Repositories inside this one and merge conflicts are never undone from here. */
function canUndoFile(file: WorkspaceFileChangeDto): boolean {
  return file.kind !== 'nestedRepository' && file.status !== 'conflicted' && (file.staged || file.unstaged || file.untracked)
}

/** False for files that show a short notice instead of lines. */
function hasTextDiff(file: WorkspaceFileChangeDto): boolean {
  return !file.binary && !file.contentOmitted && !file.tooLarge && file.kind !== 'nestedRepository' && file.kind !== 'directory'
}

export interface MultiFileDiffFeedHandle {
  scrollToFile: (path: string) => void
  expandAll: () => void
  collapseAll: () => void
}

export interface MultiFileDiffFeedProps {
  ref?: Ref<MultiFileDiffFeedHandle>
  /** The diff store to show, from `diffViewKey`. */
  viewKey: string
  /** Optional controlled changes snapshot; when omitted, fetches and stays synced via diffStore. */
  changes?: WorkspaceChangesDto | null
  /** Optional layout override (`'split' | 'unified'`); defaults to persisted diffStore preference. */
  viewMode?: DiffDisplayMode
  wrapText?: boolean
  disabled?: boolean
  emptyText?: string
  onToggleStage?: (file: WorkspaceFileChangeDto, nextStaged: boolean) => void | Promise<void>
  onStageAll?: (files: readonly WorkspaceFileChangeDto[]) => void | Promise<void>
  /** Asks the user, then takes these files back to the last commit. */
  onUndo?: (files: readonly WorkspaceFileChangeDto[]) => void
  onLoadFullDiff?: (path: string) => void | Promise<void>
  onActiveFileChange?: (path: string | null) => void
  /** Says why a file that was picked has no diff here, after the diffs were read again. */
  explainMissing?: (path: string) => Promise<string>
  className?: string
}

/**
 * Primary Center-Right Code Changes feed rendering all changed files stacked vertically
 * in a virtualized, scroll-synced feed with sticky per-file headers.
 */
export function MultiFileDiffFeed({
  ref,
  viewKey,
  changes: controlledChanges,
  viewMode: viewModeProp,
  wrapText: wrapTextProp,
  disabled = false,
  emptyText = 'No changes yet',
  onToggleStage,
  onStageAll,
  onUndo,
  onLoadFullDiff,
  onActiveFileChange,
  explainMissing,
  className,
}: MultiFileDiffFeedProps) {
  const prefs = useDiffViewPrefs()
  const effectiveViewMode = viewModeProp ?? prefs.mode
  const effectiveWrapText = wrapTextProp ?? prefs.wrapText

  const isControlled = controlledChanges !== undefined
  const storeSlice = useWorkspaceChanges(viewKey)
  const storeCollapsedPaths = useCollapsedDiffPaths(viewKey)

  const effectiveChanges = isControlled ? controlledChanges : storeSlice.changes
  const effectiveFiles = useMemo(
    () => (isControlled ? sortDiffs(controlledChanges?.files ?? []) : storeSlice.files),
    [isControlled, controlledChanges, storeSlice.files],
  )

  const initialAutoCollapsed = useMemo(() => {
    const set = new Set<string>()

    for (const file of effectiveFiles) {
      if (shouldAutoCollapse(file)) {
        set.add(file.path)
      }
    }

    return set
  }, [effectiveFiles])

  const collapsedPaths =
    isControlled && storeSlice.changes === null ? initialAutoCollapsed : storeCollapsedPaths

  // Sync controlled snapshots into diffStore so imperative controls & selectors remain consistent.
  useEffect(() => {
    if (isControlled && controlledChanges) {
      setTicketChangesSnapshot(viewKey, controlledChanges, { immediate: true })
    }
  }, [isControlled, controlledChanges, viewKey])

  // Load initial changes when uncontrolled.
  useEffect(() => {
    if (isControlled) {
      return undefined
    }

    void loadTicketChanges(viewKey)

    return undefined
  }, [isControlled, viewKey])

  const orderedPaths = useMemo(() => effectiveFiles.map((file) => file.path), [effectiveFiles])

  const scrollRef = useRef<HTMLDivElement>(null)

  const handleActiveFileFromScroll = useCallback(
    (path: string | null) => {
      setActiveFileInView(viewKey, path)
      onActiveFileChange?.(path)
    },
    [viewKey, onActiveFileChange],
  )

  const scrollSync = useScrollSync({
    containerRef: scrollRef,
    orderedPaths,
    onActiveFileChange: handleActiveFileFromScroll,
    enabled: effectiveFiles.length > 0,
  })

  const fileCount = effectiveFiles.length
  const estimateHeight = useCallback(
    (index: number) => {
      const file = effectiveFiles[index]

      if (!file || collapsedPaths.has(file.path)) {
        return COLLAPSED_CARD_ESTIMATE
      }

      if (!hasTextDiff(file)) {
        return EXPANDED_CARD_BASE_ESTIMATE
      }

      const changedRows =
        effectiveViewMode === 'split' ? Math.max(file.additions, file.deletions) : file.additions + file.deletions
      return EXPANDED_CARD_BASE_ESTIMATE + Math.max(4, changedRows + 8) * DIFF_LINE_HEIGHT_ESTIMATE
    },
    [effectiveFiles, collapsedPaths, effectiveViewMode],
  )

  /** Measured heights are kept per look, so collapsing or wrapping also corrects the files that are not drawn right now. */
  const heightKey = useCallback(
    (index: number) => {
      const path = effectiveFiles[index]?.path ?? String(index)
      const look = collapsedPaths.has(path) ? 'collapsed' : `${effectiveViewMode}-${effectiveWrapText ? 'wrap' : 'long'}`
      return `${look}:${path}`
    },
    [effectiveFiles, collapsedPaths, effectiveViewMode, effectiveWrapText],
  )

  /** Adds files on both sides until `DRAW_AHEAD_PX` is covered: one long file, or several short ones. */
  const extendRange = useCallback(
    ({ startIndex, endIndex, count }: Range) => {
      let first = startIndex
      let last = endIndex

      for (let covered = 0; first > 0 && covered < DRAW_AHEAD_PX; covered += estimateHeight(first)) {
        first -= 1
      }

      for (let covered = 0; last < count - 1 && covered < DRAW_AHEAD_PX; covered += estimateHeight(last)) {
        last += 1
      }

      return Array.from({ length: last - first + 1 }, (_, offset) => first + offset)
    },
    [estimateHeight],
  )

  // TanStack Virtual intentionally exposes an imperative virtualizer API bound to the scroll ref.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: fileCount,
    getScrollElement: () => scrollRef.current,
    getItemKey: heightKey,
    estimateSize: estimateHeight,
    rangeExtractor: extendRange,
    gap: FEED_GAP_PX,
    paddingStart: FEED_PADDING_PX,
    paddingEnd: FEED_PADDING_PX,
    initialRect: { width: 900, height: 700 },
    observeElementRect: (instance, cb) =>
      observeElementRect(instance, (rect) => {
        if (rect.height === 0 && rect.width === 0) {
          cb({ width: 900, height: 700 })
          return
        }

        cb(rect)
      }),
  })

  // The browser keeps the rows on screen in place when something above them grows. Correcting it here too would jump.
  useLayoutEffect(() => {
    virtualizer.shouldAdjustScrollPositionOnItemSizeChange = () => false
  }, [virtualizer])

  /** A file that was picked but has no diff yet. */
  const waitingPathRef = useRef<string | null>(null)
  const checkingPathRef = useRef<string | null>(null)
  const [missing, setMissing] = useState<{ path: string; reason: string } | null>(null)

  const showFile = useCallback(
    (path: string): boolean => {
      const index = effectiveFiles.findIndex((file) => file.path === path)

      if (index < 0) {
        return false
      }

      waitingPathRef.current = null
      setDiffPathCollapsed(viewKey, path, false)
      scrollSync.beginProgrammaticScroll(path)
      setActiveFileInView(viewKey, path, { immediate: true })
      onActiveFileChange?.(path)

      virtualizer.scrollToIndex(index, { align: 'start' })
      return true
    },
    [effectiveFiles, viewKey, scrollSync, onActiveFileChange, virtualizer],
  )

  /** The list the file was picked from can be older or newer than the diffs. Read them once more, then say why it is not here. */
  const lookAgain = useCallback(
    async (path: string) => {
      if (checkingPathRef.current === path) {
        return
      }

      checkingPathRef.current = path

      if (!isControlled) {
        await refreshTicketChangesForPaths(viewKey, null)
        flushDiffStoreUpdates(viewKey)
      }

      const found = !isControlled && hasFileDiff(viewKey, path)
      const reason = found ? null : await (explainMissing?.(path).catch(() => null) ?? null)

      if (checkingPathRef.current === path) {
        checkingPathRef.current = null
      }

      // When it was found, the next render shows it. The user may also have picked another file by now.
      if (!found && waitingPathRef.current === path) {
        waitingPathRef.current = null
        setMissing({ path, reason: reason ?? `${path} has no changes to show here.` })
      }
    },
    [isControlled, viewKey, explainMissing],
  )

  const loaded = effectiveChanges !== null
  const scrollToFile = useCallback(
    (picked: string) => {
      // Git lists a nested repository with a slash at the end.
      const path = picked.replace(/\/+$/, '')
      setMissing(null)

      if (showFile(path)) {
        return
      }

      waitingPathRef.current = path

      if (loaded) {
        void lookAgain(path)
      }
    },
    [showFile, lookAgain, loaded],
  )

  useEffect(() => {
    const path = waitingPathRef.current

    if (path && loaded && !showFile(path)) {
      void lookAgain(path)
    }
  }, [showFile, lookAgain, loaded])

  const expandAll = useCallback(() => {
    expandAllDiffPaths(viewKey)
  }, [viewKey])

  const collapseAll = useCallback(() => {
    collapseAllDiffPaths(viewKey)
  }, [viewKey])

  useImperativeHandle(
    ref,
    () => ({
      scrollToFile,
      expandAll,
      collapseAll,
    }),
    [scrollToFile, expandAll, collapseAll],
  )

  const [stagingPaths, setStagingPaths] = useState<Set<string>>(() => new Set())
  const [stageErrorState, setStageErrorState] = useState<{ viewKey: string; message: string | null }>({
    viewKey,
    message: null,
  })
  const stageError = stageErrorState.viewKey === viewKey ? stageErrorState.message : null

  const handleStageToggle = useCallback(
    async (file: WorkspaceFileChangeDto, nextStaged: boolean) => {
      if (disabled || !onToggleStage) {
        return
      }

      setStageErrorState({ viewKey, message: null })
      setStagingPaths((prev) => new Set(prev).add(file.path))

      try {
        await onToggleStage(file, nextStaged)
      } catch (error: unknown) {
        const fallback = nextStaged ? `Could not stage ${file.path}.` : `Could not unstage ${file.path}.`
        setStageErrorState({ viewKey, message: apiErrorMessage(error, fallback) || fallback })
      } finally {
        setStagingPaths((prev) => {
          const next = new Set(prev)
          next.delete(file.path)
          return next
        })
      }
    },
    [disabled, onToggleStage, viewKey],
  )

  const handleToggleCollapse = useCallback(
    (path: string) => {
      toggleDiffPathCollapsed(viewKey, path)
    },
    [viewKey],
  )

  const handleStageCard = useCallback(
    (file: WorkspaceFileChangeDto, nextStaged: boolean) => {
      void handleStageToggle(file, nextStaged)
    },
    [handleStageToggle],
  )

  const stageAll = async () => {
    setStageErrorState({ viewKey, message: null })

    try {
      await onStageAll?.(effectiveFiles.filter(canStageFile))
    } catch (error: unknown) {
      setStageErrorState({ viewKey, message: apiErrorMessage(error, 'Could not stage the files.') })
    }
  }

  const handleUndo = useCallback((file: WorkspaceFileChangeDto) => onUndo?.([file]), [onUndo])

  /** Goes to the next change below, or the previous one above. Far away files are not drawn yet, so it scrolls until one shows up. */
  const goToChange = (step: 1 | -1, tries = 0) => {
    const area = scrollRef.current

    if (!area || tries > MAX_CHANGE_SEARCH_STEPS) {
      return
    }

    const top = area.getBoundingClientRect().top + CHANGE_TOP_PX
    const distances = [...area.querySelectorAll('[data-change-start]')].map((row) => row.getBoundingClientRect().top - top)
    const next = step > 0 ? distances.find((distance) => distance > 4) : distances.findLast((distance) => distance < -4)
    const before = area.scrollTop
    area.scrollTop += next ?? step * area.clientHeight * 0.8

    if (next === undefined && area.scrollTop !== before) {
      window.requestAnimationFrame(() => goToChange(step, tries + 1))
    }
  }

  const handleLoadFull = useCallback(
    (path: string) => {
      if (onLoadFullDiff) {
        void onLoadFullDiff(path)
        return
      }

      void loadOmittedFileContent(viewKey, path)
    },
    [onLoadFullDiff, viewKey],
  )

  const handleRetry = useCallback(() => {
    void loadTicketChanges(viewKey)
  }, [viewKey])

  if (!isControlled && storeSlice.error && effectiveChanges === null) {
    return (
      <div className={`flex min-h-0 flex-1 flex-col bg-surface p-4 ${className ?? ''}`}>
        <CalmError
          message={storeSlice.error}
          actionLabel="Retry"
          actionIcon={RotateCw}
          onAction={handleRetry}
        />
      </div>
    )
  }

  if (!isControlled && storeSlice.loading && effectiveChanges === null) {
    return (
      <div className={`flex min-h-0 flex-1 items-center justify-center bg-surface p-6 ${className ?? ''}`}>
        <span className="inline-flex items-center gap-2 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading changes…</span>
        </span>
      </div>
    )
  }

  const missingNotice = missing && !effectiveFiles.some((file) => file.path === missing.path) && (
    <div
      role="status"
      data-testid="diff-missing-file"
      className="flex shrink-0 items-start gap-1.5 border-b border-border bg-card px-3 py-1.5 text-meta text-foreground"
    >
      <Info aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-running" />
      <span className="min-w-0 flex-1 wrap-anywhere">{missing.reason}</span>
      <button
        type="button"
        aria-label="Dismiss notice"
        onClick={() => setMissing(null)}
        className="inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded text-muted-foreground hover:bg-muted"
      >
        <X aria-hidden="true" className="size-3.5" />
      </button>
    </div>
  )

  if (effectiveFiles.length === 0) {
    return (
      <div data-testid="diff-feed-empty" className={`flex min-h-0 flex-1 flex-col bg-surface ${className ?? ''}`}>
        {missingNotice}
        <div className="flex min-h-0 flex-1 items-center justify-center p-6">
          <p className="text-ui text-muted-foreground">{emptyText}</p>
        </div>
      </div>
    )
  }

  const virtualItems = virtualizer.getVirtualItems()
  const firstItem = virtualItems[0]
  const lastItem = virtualItems[virtualItems.length - 1]
  const paddingTop =
    firstItem && firstItem.index > 0
      ? Math.max(0, firstItem.start - FEED_PADDING_PX - FEED_GAP_PX)
      : 0
  const paddingBottom =
    lastItem && lastItem.index < fileCount - 1
      ? Math.max(0, virtualizer.getTotalSize() - lastItem.end - FEED_PADDING_PX - FEED_GAP_PX)
      : 0

  return (
    <div className={`flex min-h-0 flex-1 flex-col bg-surface ${className ?? ''}`}>
      <div role="toolbar" aria-label="All changes" className="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-1 border-b border-border bg-surface px-3 py-1">
        <span className="flex items-center gap-0.5">
          <Button variant="icon" aria-label="Previous change" title="Previous change" onClick={() => goToChange(-1)} className="size-6">
            <ArrowUp aria-hidden="true" className="size-3.5" />
          </Button>
          <Button variant="icon" aria-label="Next change" title="Next change" onClick={() => goToChange(1)} className="size-6">
            <ArrowDown aria-hidden="true" className="size-3.5" />
          </Button>
        </span>
        <span className="text-meta text-foreground">
          {fileCount} {fileCount === 1 ? 'file' : 'files'}
        </span>
        <ChangeCounts
          additions={effectiveFiles.reduce((sum, file) => sum + file.additions, 0)}
          deletions={effectiveFiles.reduce((sum, file) => sum + file.deletions, 0)}
        />
        <span className="ml-auto flex items-center gap-1">
          {onStageAll && (
            <button type="button" className={ACTION_CLASS} disabled={disabled || !effectiveFiles.some(canStageFile)} onClick={() => void stageAll()}>
              <Plus aria-hidden="true" className="size-3.5" />
              Stage all
            </button>
          )}
          {onUndo && (
            <button type="button" className={ACTION_CLASS} disabled={!effectiveFiles.some(canUndoFile)} onClick={() => onUndo(effectiveFiles.filter(canUndoFile))}>
              <Undo2 aria-hidden="true" className="size-3.5" />
              Undo all
            </button>
          )}
        </span>
      </div>
      {missingNotice}
      {stageError && (
        <div
          role="alert"
          data-testid="diff-stage-error"
          className="flex shrink-0 items-center justify-between gap-2 border-b border-border bg-danger/10 px-3 py-1.5 text-meta text-danger"
        >
          <span className="flex min-w-0 items-center gap-1.5">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">{stageError}</span>
          </span>
          <button
            type="button"
            aria-label="Dismiss stage error"
            onClick={() => setStageErrorState({ viewKey, message: null })}
            className="inline-flex size-5 shrink-0 cursor-pointer items-center justify-center rounded text-danger hover:bg-danger/15"
          >
            <X aria-hidden="true" className="size-3.5" />
          </button>
        </div>
      )}

      <div
        ref={scrollRef}
        data-testid="multi-file-diff-feed"
        aria-label="Code changes"
        className="min-h-0 flex-1 overflow-y-auto bg-surface"
      >
        <ScrollAreaContext value={scrollRef}>
          <div className="flex flex-col gap-3 p-3">
            {paddingTop > 0 && <div aria-hidden="true" style={{ height: `${paddingTop}px` }} />}

            {virtualItems.map((virtualItem) => {
              const file = effectiveFiles[virtualItem.index]

              if (!file) {
                return null
              }

              const isCollapsed = collapsedPaths.has(file.path)
              const isLoadingFull = storeSlice.loadingPaths.has(file.path)
              const isStaging = stagingPaths.has(file.path)

              return (
                <VirtualizedDiffItem
                  key={file.path}
                  index={virtualItem.index}
                  file={file}
                  collapsed={isCollapsed}
                  viewMode={effectiveViewMode}
                  wrapText={effectiveWrapText}
                  disabled={disabled}
                  canStage={Boolean(onToggleStage)}
                  canLoadFull={Boolean(onLoadFullDiff) || canLoadPaths(viewKey)}
                  staging={isStaging}
                  loadingFull={isLoadingFull}
                  registerFileElement={scrollSync.registerFileElement}
                  measureElement={virtualizer.measureElement}
                  onToggleCollapse={handleToggleCollapse}
                  onToggleStage={handleStageCard}
                  onUndo={onUndo ? handleUndo : undefined}
                  onLoadFull={handleLoadFull}
                />
              )
            })}

            {paddingBottom > 0 && <div aria-hidden="true" style={{ height: `${paddingBottom}px` }} />}
          </div>
        </ScrollAreaContext>
      </div>
    </div>
  )
}

export default MultiFileDiffFeed

const ScrollAreaContext = createContext<RefObject<HTMLElement | null> | null>(null)

interface VirtualizedDiffItemProps {
  index: number
  file: WorkspaceFileChangeDto
  collapsed: boolean
  viewMode: DiffDisplayMode
  wrapText: boolean
  disabled: boolean
  canStage: boolean
  canLoadFull: boolean
  staging: boolean
  loadingFull: boolean
  registerFileElement: (path: string, element: HTMLElement | null) => void
  measureElement: (node: HTMLDivElement | null) => void
  onToggleCollapse: (path: string) => void
  onToggleStage: (file: WorkspaceFileChangeDto, nextStaged: boolean) => void
  onUndo?: (file: WorkspaceFileChangeDto) => void
  onLoadFull: (path: string) => void
}

const VirtualizedDiffItem = memo(function VirtualizedDiffItem({
  index,
  file,
  collapsed,
  viewMode,
  wrapText,
  disabled,
  canStage,
  canLoadFull,
  staging,
  loadingFull,
  registerFileElement,
  measureElement,
  onToggleCollapse,
  onToggleStage,
  onUndo,
  onLoadFull,
}: VirtualizedDiffItemProps) {
  const itemRef = useRef<HTMLDivElement | null>(null)
  const setItemRef = useCallback(
    (el: HTMLDivElement | null) => {
      itemRef.current = el
      registerFileElement(file.path, el)
      measureElement(el)
    },
    [file.path, registerFileElement, measureElement],
  )

  // Heights are kept per look. A card that looks different but keeps its size reports no change, so measure it again.
  useLayoutEffect(() => {
    measureElement(itemRef.current)
  }, [collapsed, viewMode, wrapText, measureElement])

  return (
    <div ref={setItemRef} data-index={index} data-diff-file={file.path}>
      <DiffFileCard
        file={file}
        collapsed={collapsed}
        viewMode={viewMode}
        wrapText={wrapText}
        disabled={disabled}
        canStage={canStage}
        canLoadFull={canLoadFull}
        staging={staging}
        loadingFull={loadingFull}
        onToggleCollapse={onToggleCollapse}
        onToggleStage={onToggleStage}
        onUndo={onUndo}
        onLoadFull={onLoadFull}
      />
    </div>
  )
})

interface DiffFileCardProps {
  file: WorkspaceFileChangeDto
  collapsed: boolean
  viewMode: DiffDisplayMode
  wrapText: boolean
  disabled: boolean
  canStage: boolean
  canLoadFull: boolean
  staging: boolean
  loadingFull: boolean
  onToggleCollapse: (path: string) => void
  onToggleStage: (file: WorkspaceFileChangeDto, nextStaged: boolean) => void
  onUndo?: (file: WorkspaceFileChangeDto) => void
  onLoadFull: (path: string) => void
}

const DiffFileCard = memo(function DiffFileCard({
  file,
  collapsed,
  viewMode,
  wrapText,
  disabled,
  canStage,
  canLoadFull,
  staging,
  loadingFull,
  onToggleCollapse,
  onToggleStage,
  onUndo,
  onLoadFull,
}: DiffFileCardProps) {
  const [copied, setCopied] = useState(false)
  const [expandedGapIds, setExpandedGapIds] = useState<Set<string>>(() => new Set())
  const copyTimerRef = useRef<number | null>(null)

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }
    }
  }, [])

  const handleCopyPath = useCallback(() => {
    const clipboard = typeof navigator !== 'undefined' ? navigator.clipboard : undefined

    if (!clipboard?.writeText) {
      return
    }

    void clipboard.writeText(file.path).then(() => {
      setCopied(true)

      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }

      copyTimerRef.current = window.setTimeout(() => {
        setCopied(false)
        copyTimerRef.current = null
      }, 1500)
    }).catch(() => undefined)
  }, [file.path])

  const handleExpandGap = useCallback((gapId: string) => {
    setExpandedGapIds((prev) => {
      const next = new Set(prev)
      next.add(gapId)
      return next
    })
  }, [])

  const pathLabel = file.oldPath && file.status === 'renamed' ? `${file.oldPath} → ${file.path}` : file.path
  const computed = useFileDiff(file, collapsed)
  const toStage = file.unstaged || file.untracked
  const stageLabel = `${toStage ? 'Stage' : 'Unstage'} ${file.path}`

  const headerToneClass =
    file.status === 'deleted'
      ? 'text-danger line-through'
      : file.status === 'added' || file.status === 'untracked'
        ? 'text-success'
        : 'text-foreground'

  const handleLoadFullForFile = useCallback(() => {
    onLoadFull(file.path)
  }, [onLoadFull, file.path])

  return (
    <section
      aria-label={`Diff of ${file.path}`}
      className="overflow-clip rounded-[8px] border border-border bg-card shadow-card"
    >
      <header className="sticky top-0 z-10 flex min-h-[38px] items-center gap-2 border-b border-border bg-card px-3 font-mono text-code">
        <button
          type="button"
          onClick={() => onToggleCollapse(file.path)}
          aria-expanded={!collapsed}
          aria-label={collapsed ? `Expand ${file.path}` : `Collapse ${file.path}`}
          title={collapsed ? 'Expand file diff' : 'Collapse file diff'}
          className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-[5px] text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
        >
          {collapsed ? (
            <ChevronRight aria-hidden="true" className="size-4" />
          ) : (
            <ChevronDown aria-hidden="true" className="size-4" />
          )}
        </button>

        <FileTypeIcon path={file.path} />

        <span className={`min-w-0 flex-1 truncate ${headerToneClass}`} title={pathLabel}>
          {pathLabel === file.path ? <PathLabel path={file.path} /> : pathLabel}
        </span>

        <button
          type="button"
          onClick={handleCopyPath}
          aria-label={`Copy path ${file.path}`}
          title={copied ? 'Copied' : 'Copy path'}
          className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-[5px] text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
        >
          {copied ? (
            <Check aria-hidden="true" className="size-3.5 text-success" />
          ) : (
            <Copy aria-hidden="true" className="size-3.5" />
          )}
        </button>

        {file.binary ? (
          <span className="shrink-0 font-mono text-code text-muted-foreground">binary</span>
        ) : (
          <ChangeCounts changes={computed?.changeCount} additions={file.additions} deletions={file.deletions} />
        )}

        {canStage && (
          <button
            type="button"
            className={ACTION_CLASS}
            disabled={disabled || staging || !(canStageFile(file) || file.staged)}
            aria-label={stageLabel}
            title={file.kind === 'nestedRepository' ? 'Cannot stage a nested Git repository from this workspace.' : stageLabel}
            onClick={() => onToggleStage(file, toStage)}
          >
            {toStage ? <Plus aria-hidden="true" className="size-3.5" /> : <Minus aria-hidden="true" className="size-3.5" />}
            {toStage ? 'Stage' : 'Unstage'}
          </button>
        )}
        {onUndo && (
          <button
            type="button"
            className={ACTION_CLASS}
            disabled={!canUndoFile(file)}
            aria-label={`Undo changes in ${file.path}`}
            title={canUndoFile(file) ? `Undo changes in ${file.path}` : 'This file cannot be undone from here.'}
            onClick={() => onUndo(file)}
          >
            <Undo2 aria-hidden="true" className="size-3.5" />
            Undo
          </button>
        )}
      </header>

      {!collapsed && (
        <DiffFileCardBody
          file={file}
          computed={computed}
          viewMode={viewMode}
          wrapText={wrapText}
          expandedGapIds={expandedGapIds}
          canLoadFull={canLoadFull}
          loadingFull={loadingFull}
          onExpandGap={handleExpandGap}
          onLoadFull={handleLoadFullForFile}
        />
      )}
    </section>
  )
})

/** Diffs that were drawn before, so scrolling back to a file does not compute it again. */
const knownDiffs = new WeakMap<WorkspaceFileChangeDto, ComputedFileDiff>()

/**
 * The diff of a file, or null when it has no text to compare. Long files appear at once and get their colors a moment later.
 * A collapsed file is not compared until it opens.
 */
function useFileDiff(file: WorkspaceFileChangeDto, collapsed: boolean): ComputedFileDiff | null {
  const latest = useMemo(() => {
    if (!hasTextDiff(file) || (collapsed && !knownDiffs.has(file))) {
      return null
    }

    const diff = knownDiffs.get(file) ?? computeFileDiff(file)
    knownDiffs.set(file, diff)
    return diff
  }, [file, collapsed])
  const [colored, setColored] = useState(() => (latest && !latest.colorsPending ? { from: latest, diff: latest } : null))

  useEffect(() => {
    if (latest?.colorsPending) {
      void colorFileDiff(file, latest).then((diff) => {
        knownDiffs.set(file, diff)
        setColored({ from: latest, diff })
      })
    }
  }, [file, latest])

  return useMemo(() => {
    if (!latest?.colorsPending || !colored) {
      return latest
    }

    return colored.from === latest ? colored.diff : borrowColors(latest, colored.diff)
  }, [latest, colored])
}

function DiffFileCardBody({
  file,
  computed,
  viewMode,
  wrapText,
  expandedGapIds,
  canLoadFull,
  loadingFull,
  onExpandGap,
  onLoadFull,
}: {
  file: WorkspaceFileChangeDto
  computed: ComputedFileDiff | null
  viewMode: DiffDisplayMode
  wrapText: boolean
  expandedGapIds: ReadonlySet<string>
  canLoadFull: boolean
  loadingFull: boolean
  onExpandGap: (gapId: string) => void
  onLoadFull: () => void
}) {
  const sections = useMemo(() => {
    if (!computed) {
      return []
    }

    const rows = viewMode === 'split' ? buildSplitRows(computed, expandedGapIds) : buildUnifiedRows(computed, expandedGapIds)
    return splitIntoBlocks(rows)
  }, [computed, viewMode, expandedGapIds])

  if (file.kind === 'nestedRepository') {
    const displayPath = file.path.replace(/\/+$/, '')
    return (
      <p className="p-3.5 text-ui text-muted-foreground">
        <InlineCodeText
          text={`\`${displayPath}\` is a separate Git repository inside this workspace, so its files are not shown here.`}
        />
      </p>
    )
  }

  if (file.kind === 'directory') {
    const displayPath = file.path.replace(/\/+$/, '')
    return (
      <p className="p-3.5 text-ui text-muted-foreground">
        <InlineCodeText text={`\`${displayPath}\` is a directory, so no file diff is shown.`} />
      </p>
    )
  }

  if (file.binary) {
    return <p className="p-3.5 text-ui text-muted-foreground">Binary file — no text diff.</p>
  }

  if (file.contentOmitted || file.tooLarge) {
    return (
      <div className="flex flex-wrap items-center justify-between gap-3 bg-surface/60 px-3.5 py-3 text-ui text-muted-foreground">
        <span>
          Diff content omitted by default to keep the workspace fast (+{file.additions} -{file.deletions}).
        </span>
        {canLoadFull && (
          <Button
            variant="secondary"
            onClick={onLoadFull}
            disabled={loadingFull}
            className="h-7 rounded-[6px] px-2.5 text-meta"
          >
            {loadingFull && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
            <span>Load full diff</span>
          </Button>
        )}
      </div>
    )
  }

  if (!computed || computed.sections.length === 0) {
    const onlyWhitespace = file.additions + file.deletions > 0
    const message =
      file.status === 'renamed' && file.oldPath
        ? `Renamed from ${file.oldPath}, ${onlyWhitespace ? 'only whitespace changed' : 'no content changes'}`
        : onlyWhitespace
          ? 'Only whitespace changed'
          : file.status === 'added' || file.status === 'untracked' || file.status === 'deleted'
            ? 'Empty file'
            : 'No content changes'
    return <p className="break-all p-3.5 text-ui text-muted-foreground">{message}</p>
  }

  return (
    <div className={wrapText ? 'overflow-x-clip bg-background' : 'overflow-x-auto bg-background'}>
      <div
        data-diff-mode={viewMode}
        data-diff-wrap={wrapText ? 'on' : 'off'}
        className={`${wrapText ? 'w-full' : 'w-max min-w-full'} font-mono text-code text-foreground`}
      >
        {sections.map((section) =>
          section.type === 'gap' ? (
            <GapRow key={section.key} hiddenCount={section.gap.hiddenCount} onExpand={() => onExpandGap(section.gap.id)} />
          ) : (
            <DiffBlock
              key={section.key}
              rows={section.rows}
              changeStarts={section.changeStarts}
              first={section.start < ROWS_PER_BLOCK}
              wrapText={wrapText}
            />
          ),
        )}
      </div>
    </div>
  )
}

type DiffLineRow = RenderedUnifiedLine | RenderedSplitLine

interface DiffBlockSection {
  type: 'block'
  key: string
  /** How many rows come before it in the file. */
  start: number
  rows: DiffLineRow[]
  /** The rows where a change begins, for the arrow buttons. */
  changeStarts: Set<string>
}

const isChanged = (row: DiffLineRow) => (row.type === 'line' ? row.kind !== 'ctx' : row.left?.kind === 'del' || row.right?.kind === 'add')

/** Cuts the lines between two gaps into blocks. Gap rows stay outside, so Tab reaches them before the lines are drawn. */
function splitIntoBlocks(rows: readonly (RenderedUnifiedRow | RenderedSplitRow)[]): (DiffBlockSection | RenderedGapBar)[] {
  const sections: (DiffBlockSection | RenderedGapBar)[] = []
  let blocks = 0
  let start = 0
  let inChange = false

  for (const row of rows) {
    if (row.type === 'gap') {
      sections.push(row)
      inChange = false
      continue
    }

    let block = sections.at(-1)

    if (block?.type !== 'block' || block.rows.length === ROWS_PER_BLOCK) {
      block = { type: 'block', key: `block-${blocks}`, start, rows: [], changeStarts: new Set() }
      sections.push(block)
      blocks += 1
    }

    if (isChanged(row) && !inChange) {
      block.changeStarts.add(row.key)
    }

    inChange = isChanged(row)
    block.rows.push(row)
    start += 1
  }

  return sections
}

/** Rows far from the viewport only keep their place, and are drawn once they come near. */
const DiffBlock = memo(function DiffBlock({
  rows,
  changeStarts,
  first,
  wrapText,
}: {
  rows: readonly DiffLineRow[]
  changeStarts: ReadonlySet<string>
  first: boolean
  wrapText: boolean
}) {
  const scrollArea = useContext(ScrollAreaContext)
  const blockRef = useRef<HTMLDivElement>(null)
  const [near, setNear] = useState(() => first || typeof IntersectionObserver === 'undefined')

  useEffect(() => {
    const block = blockRef.current

    if (near || !block) {
      return undefined
    }

    const observer = new IntersectionObserver(
      (entries) => {
        if (entries.some((entry) => entry.isIntersecting)) {
          setNear(true)
        }
      },
      { root: scrollArea?.current ?? null, rootMargin: `${DRAW_AHEAD_PX}px 0px` },
    )
    observer.observe(block)
    return () => {
      observer.disconnect()
    }
  }, [near, scrollArea])

  if (!near) {
    const height = rows.length * DIFF_LINE_HEIGHT_ESTIMATE
    return <div ref={blockRef} data-diff-pending={rows.length} style={{ height: `${height}px` }} />
  }

  const wrapClass = wrapText ? 'whitespace-pre-wrap break-words [overflow-wrap:anywhere]' : 'whitespace-pre'

  return rows.map((row) =>
    row.type === 'line' ? (
      <UnifiedRow key={row.key} row={row} wrapClass={wrapClass} changeStart={changeStarts.has(row.key)} />
    ) : (
      <div
        key={row.key}
        data-change-start={changeStarts.has(row.key) || undefined}
        className={
          wrapText
            ? 'grid grid-cols-2 divide-x divide-border'
            : 'grid grid-cols-[minmax(max-content,1fr)_minmax(max-content,1fr)] divide-x divide-border'
        }
      >
        <SplitCell side={row.left} wrapClass={wrapClass} />
        <SplitCell side={row.right} wrapClass={wrapClass} />
      </div>
    ),
  )
})

function GapRow({ hiddenCount, onExpand }: { hiddenCount: number; onExpand: () => void }) {
  return (
    <div className="flex items-center border-y border-border/70 bg-surface px-2 py-0.5">
      <button
        type="button"
        onClick={onExpand}
        className="inline-flex cursor-pointer items-center gap-1.5 rounded-[5px] px-2 py-0.5 font-sans text-meta font-medium text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
      >
        <UnfoldVertical aria-hidden="true" className="size-3.5 shrink-0" />
        <span>
          Expand {hiddenCount} hidden {hiddenCount === 1 ? 'line' : 'lines'}
        </span>
      </button>
    </div>
  )
}
