import type { FileDiffMetadata } from '@pierre/diffs'
import { observeElementRect, useVirtualizer, type Range } from '@tanstack/react-virtual'
import {
  AlertTriangle,
  Archive,
  ArrowDown,
  ArrowUp,
  Check,
  ChevronDown,
  ChevronLeft,
  ChevronRight,
  Copy,
  Files,
  FileText,
  Info,
  Loader2,
  MessageSquarePlus,
  Minus,
  Pencil,
  Plus,
  RotateCw,
  Save,
  Undo2,
  X,
} from 'lucide-react'
import {
  memo,
  useCallback,
  useEffect,
  useImperativeHandle,
  useLayoutEffect,
  useMemo,
  useRef,
  useState,
  type KeyboardEvent,
  type MouseEvent,
  type ReactNode,
  type Ref,
} from 'react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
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
  setDiffOneFile,
  setDiffPathCollapsed,
  setTicketChangesSnapshot,
  toggleDiffPathCollapsed,
  useActiveFileInView,
  useCollapsedDiffPaths,
  useDiffViewPrefs,
  useWorkspaceChanges,
  type DiffDisplayMode,
} from './diffStore'
import { shouldAutoCollapse, sortDiffs } from './diffFiles'
import { DiffCode, DiffCodeProvider, useDiffScrollArea, type DiffCodeEdit, type DrawnDiff } from './DiffCode'
import { changeStarts, diffOfFile, hasTextDiff } from './diffModel'
import { ChangeCounts, PathLabel } from './diffRows'
import {
  canEditFile,
  cancelFileEdit,
  changeFileEdit,
  editKey,
  saveFileEdit,
  startFileEdit,
  takeSaved,
  useFileEdits,
  type FileEdit,
  type SaveFile,
} from './fileEdits'
import { FileTypeIcon } from './fileTypeIcon'
import type { WorkspaceChangesDto, WorkspaceFileChangeDto } from './gitApi'
import { shortcut } from '../../lib/platform'
import { OpenWith } from './OpenWith'
import { useScrollSync } from './useScrollSync'

/** How far outside the viewport files are drawn, so scrolling does not reach an empty area. */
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
/** A narrow file card shows only the icons, so the file name always has room. */
const LABEL_CLASS = 'hidden @3xl:inline'

function canStageFile(file: WorkspaceFileChangeDto): boolean {
  return file.kind !== 'nestedRepository' && (file.unstaged || file.untracked || file.status === 'conflicted')
}

/** Repositories inside this one and merge conflicts are never undone from here. */
function canUndoFile(file: WorkspaceFileChangeDto): boolean {
  return file.kind !== 'nestedRepository' && file.status !== 'conflicted' && (file.staged || file.unstaged || file.untracked)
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
  /** Puts all changes aside. Returns the reason when it failed. */
  onStash?: () => Promise<string | null>
  /** Opens a file in another application of this computer. */
  onOpenWith?: (path: string, app: string) => Promise<void>
  /** Opens a file with its review comments in its own tab. */
  onReviewFile?: (path: string) => void
  /** Asks the user, then takes these files back to the last commit. */
  onUndo?: (files: readonly WorkspaceFileChangeDto[]) => void
  /** Lets the user edit files in the diff. Writes the text, or throws with the reason. */
  onSaveFile?: SaveFile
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
  onStash,
  onOpenWith,
  onReviewFile,
  onUndo,
  onSaveFile,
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
  const edits = useFileEdits(viewKey)
  const allFiles = useMemo(() => {
    const files = isControlled ? (controlledChanges?.files ?? []) : storeSlice.files
    // A file that somebody else reverted meanwhile stays here while the user edits it.
    const gone = [...edits.values()].map((edit) => edit.base).filter((base) => !files.some((file) => file.path === base.path))
    return isControlled || gone.length > 0 ? sortDiffs([...files, ...gone]) : storeSlice.files
  }, [isControlled, controlledChanges, storeSlice.files, edits])

  /** With one file at a time: the file that was picked, else the one that was in view. */
  const { oneFile } = prefs
  const [picked, setPicked] = useState<string | null>(null)
  const activePath = useActiveFileInView(viewKey)
  const pickedIndex = allFiles.findIndex((file) => file.path === picked)
  const oneIndex = Math.max(0, pickedIndex >= 0 ? pickedIndex : allFiles.findIndex((file) => file.path === activePath))
  const effectiveFiles = useMemo(() => (oneFile ? allFiles.slice(oneIndex, oneIndex + 1) : allFiles), [oneFile, allFiles, oneIndex])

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
  const { virtualizer: lineVirtualizer, attach: attachLines } = useDiffScrollArea()
  const setScrollArea = useCallback(
    (node: HTMLDivElement | null) => {
      scrollRef.current = node
      attachLines(node)
    },
    [attachLines],
  )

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
      const index = allFiles.findIndex((file) => file.path === path)

      if (index < 0) {
        return false
      }

      waitingPathRef.current = null
      setDiffPathCollapsed(viewKey, path, false)
      scrollSync.beginProgrammaticScroll(path)
      setActiveFileInView(viewKey, path, { immediate: true })
      onActiveFileChange?.(path)
      setPicked(path)

      if (!oneFile) {
        virtualizer.scrollToIndex(index, { align: 'start' })
      }

      return true
    },
    [allFiles, oneFile, viewKey, scrollSync, onActiveFileChange, virtualizer],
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
      await onStageAll?.(allFiles.filter(canStageFile))
    } catch (error: unknown) {
      setStageErrorState({ viewKey, message: apiErrorMessage(error, 'Could not stage the files.') })
    }
  }

  const stash = async () => {
    setStageErrorState({ viewKey, message: (await onStash?.()) ?? null })
  }

  const handleOpenWith = useCallback(
    (path: string, app: string) => {
      setStageErrorState({ viewKey, message: null })
      onOpenWith?.(path, app).catch((error: unknown) => {
        setStageErrorState({ viewKey, message: apiErrorMessage(error, 'Could not open the file.') })
      })
    },
    [onOpenWith, viewKey],
  )

  const toggleOneFile = useCallback(
    (path: string | null) => {
      setPicked(path)
      setDiffOneFile(!oneFile)

      if (oneFile && path) {
        waitingPathRef.current = path
      }
    },
    [oneFile],
  )

  const handleUndo = useCallback((file: WorkspaceFileChangeDto) => onUndo?.([file]), [onUndo])

  /** The diffs on the page. They know where each of their lines is, also the ones that are not drawn. */
  const drawnRef = useRef(new Map<string, DrawnDiff>())
  const handleDrawn = useCallback((path: string, drawn: DrawnDiff | null) => {
    if (drawn) {
      drawnRef.current.set(path, drawn)
    } else {
      drawnRef.current.delete(path)
    }
  }, [])

  /** Goes to the next change below, or the previous one above. Far away files are not on the page yet, so it scrolls until one is. */
  const goToChange = (step: 1 | -1, tries = 0) => {
    const area = scrollRef.current

    if (!area || tries > MAX_CHANGE_SEARCH_STEPS) {
      return
    }

    const top = area.getBoundingClientRect().top + CHANGE_TOP_PX
    const distances = effectiveFiles.flatMap((file) => {
      const drawn = drawnRef.current.get(file.path)
      const code = area.querySelector(`[data-diff-file="${CSS.escape(file.path)}"] .diff-code`)

      if (!drawn || !code) {
        return []
      }

      const start = code.getBoundingClientRect().top - top
      return changeStarts(diffOfFile(edits.get(file.path)?.base ?? file)).map((change) => start + (drawn.getLinePosition(change.line, change.side)?.top ?? 0))
    })
    const next = step > 0 ? distances.find((distance) => distance > 4) : distances.findLast((distance) => distance < -4)
    const before = area.scrollTop
    area.scrollTop += next ?? step * area.clientHeight * 0.8

    if (next === undefined && area.scrollTop !== before) {
      window.requestAnimationFrame(() => goToChange(step, tries + 1))
    }
  }

  const handleEdit = useCallback((file: WorkspaceFileChangeDto, line?: number) => startFileEdit(viewKey, file, line), [viewKey])
  const handleCancelEdit = useCallback((path: string) => cancelFileEdit(viewKey, path), [viewKey])
  const handleSave = useCallback(
    (path: string) => {
      if (onSaveFile) {
        void saveFileEdit(viewKey, path, onSaveFile)
      }
    },
    [viewKey, onSaveFile],
  )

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

  if (allFiles.length === 0) {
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
          {allFiles.length} {allFiles.length === 1 ? 'file' : 'files'}
        </span>
        <ChangeCounts
          additions={allFiles.reduce((sum, file) => sum + file.additions, 0)}
          deletions={allFiles.reduce((sum, file) => sum + file.deletions, 0)}
        />
        <button
          type="button"
          className={`${ACTION_CLASS} aria-pressed:bg-muted aria-pressed:text-foreground`}
          aria-pressed={oneFile}
          title={oneFile ? 'Show all files again' : 'Show one file at a time'}
          onClick={() => toggleOneFile(effectiveFiles[0] && oneFile ? effectiveFiles[0].path : activePath)}
        >
          {oneFile ? <Files aria-hidden="true" className="size-3.5" /> : <FileText aria-hidden="true" className="size-3.5" />}
          {oneFile ? 'All files' : 'One file'}
        </button>
        {oneFile && (
          <span className="flex items-center gap-0.5 text-meta text-foreground">
            <Button variant="icon" aria-label="Previous file" title="Previous file" disabled={oneIndex === 0} onClick={() => showFile(allFiles[oneIndex - 1]!.path)} className="size-6">
              <ChevronLeft aria-hidden="true" className="size-3.5" />
            </Button>
            <span className="tabular-nums">
              {oneIndex + 1} of {allFiles.length}
            </span>
            <Button variant="icon" aria-label="Next file" title="Next file" disabled={oneIndex >= allFiles.length - 1} onClick={() => showFile(allFiles[oneIndex + 1]!.path)} className="size-6">
              <ChevronRight aria-hidden="true" className="size-3.5" />
            </Button>
          </span>
        )}
        <span className="ml-auto flex items-center gap-1">
          {onStageAll && (
            <button type="button" className={ACTION_CLASS} disabled={disabled || !allFiles.some(canStageFile)} onClick={() => void stageAll()}>
              <Plus aria-hidden="true" className="size-3.5" />
              Stage all
            </button>
          )}
          {onStash && (
            <button
              type="button"
              className={ACTION_CLASS}
              disabled={disabled || edits.size > 0}
              title={edits.size > 0 ? 'Save or cancel your edits first.' : 'Put all changes aside, also new files. Apply them again under Stashes.'}
              onClick={() => void stash()}
            >
              <Archive aria-hidden="true" className="size-3.5" />
              Stash
            </button>
          )}
          {onUndo && (
            <button type="button" className={ACTION_CLASS} disabled={!allFiles.some(canUndoFile)} onClick={() => onUndo(allFiles.filter(canUndoFile))}>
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
        ref={setScrollArea}
        data-testid="multi-file-diff-feed"
        aria-label="Code changes"
        className="min-h-0 flex-1 overflow-y-auto bg-surface"
      >
        <DiffCodeProvider virtualizer={lineVirtualizer}>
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
                  viewKey={viewKey}
                  file={file}
                  fileEdit={edits.get(file.path)}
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
                  onOpenWith={onOpenWith ? handleOpenWith : undefined}
                  onReview={onReviewFile}
                  onShowOnly={oneFile || allFiles.length === 1 ? undefined : toggleOneFile}
                  onEdit={onSaveFile ? handleEdit : undefined}
                  onCancelEdit={handleCancelEdit}
                  onSave={handleSave}
                  onDrawn={handleDrawn}
                  onLoadFull={handleLoadFull}
                />
              )
            })}

            {paddingBottom > 0 && <div aria-hidden="true" style={{ height: `${paddingBottom}px` }} />}
          </div>
        </DiffCodeProvider>
      </div>
    </div>
  )
}

export default MultiFileDiffFeed

interface DiffFileCardProps {
  viewKey: string
  file: WorkspaceFileChangeDto
  /** Set while the user edits this file. */
  fileEdit: FileEdit | undefined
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
  onOpenWith?: (path: string, app: string) => void
  onReview?: (path: string) => void
  /** Hides the other files. */
  onShowOnly?: (path: string) => void
  onEdit?: (file: WorkspaceFileChangeDto, line?: number) => void
  onCancelEdit: (path: string) => void
  onSave: (path: string) => void
  onDrawn: (path: string, drawn: DrawnDiff | null) => void
  onLoadFull: (path: string) => void
}

interface VirtualizedDiffItemProps extends DiffFileCardProps {
  index: number
  registerFileElement: (path: string, element: HTMLElement | null) => void
  measureElement: (node: HTMLDivElement | null) => void
}

const VirtualizedDiffItem = memo(function VirtualizedDiffItem({
  index,
  registerFileElement,
  measureElement,
  ...card
}: VirtualizedDiffItemProps) {
  const { file, collapsed, viewMode, wrapText } = card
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
      <DiffFileCard {...card} />
    </div>
  )
})

/** The line of the new version under the mouse, or undefined on a removed line, a gap or a button. */
function editableLineAt(event: MouseEvent): number | undefined {
  const path = event.nativeEvent.composedPath().filter((node): node is HTMLElement => node instanceof HTMLElement)
  const row = path.find((node) => node.dataset.line !== undefined)
  const onOldVersion = path.some((node) => node.dataset.deletions !== undefined)
  return row && !onOldVersion && row.dataset.lineType !== 'change-deletion' ? Number(row.dataset.line) : undefined
}

function DiffFileCard({
  viewKey,
  file,
  fileEdit,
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
  onOpenWith,
  onReview,
  onShowOnly,
  onEdit,
  onCancelEdit,
  onSave,
  onDrawn,
  onLoadFull,
}: DiffFileCardProps) {
  const [copied, setCopied] = useState(false)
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

  const pathLabel = file.oldPath && file.status === 'renamed' ? `${file.oldPath} → ${file.path}` : file.path
  // While editing, the diff stays on the version the user started from.
  const shown = fileEdit?.base ?? file
  // A collapsed file is not compared until it opens.
  const diff = useMemo(() => (collapsed || !hasTextDiff(shown) ? null : diffOfFile(shown)), [collapsed, shown])
  const editing = fileEdit !== undefined
  const canEdit = onEdit !== undefined && canEditFile(file)
  const changedOnDisk = fileEdit !== undefined && !fileEdit.saving && file !== fileEdit.base && (file.newContent ?? '') !== fileEdit.onDisk
  const toStage = file.unstaged || file.untracked || file.status === 'conflicted'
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

  const startLine = fileEdit?.line
  const codeEdit = useMemo(
    (): DiffCodeEdit | null =>
      editing
        ? {
            stateKey: editKey(viewKey, file.path),
            line: startLine,
            onChange: (text) => changeFileEdit(viewKey, file.path, text),
          }
        : null,
    [editing, viewKey, file.path, startLine],
  )
  const keepResult = useCallback(() => takeSaved(viewKey, file.path), [viewKey, file.path])
  const handleDrawn = useCallback((drawn: DrawnDiff | null) => onDrawn(file.path, drawn), [onDrawn, file.path])

  const handleKeyDown = (event: KeyboardEvent) => {
    if (!fileEdit) {
      return
    }

    if ((event.ctrlKey || event.metaKey) && event.key.toLowerCase() === 's') {
      event.preventDefault()
      onSave(file.path)
    } else if (event.key === 'Escape') {
      // Never close the ticket or lose an edit by accident: with unsaved text, only the Cancel button ends it.
      event.stopPropagation()

      if (!fileEdit.dirty) {
        onCancelEdit(file.path)
      }
    }
  }

  const handleDoubleClick = (event: MouseEvent) => {
    const line = canEdit && !editing ? editableLineAt(event) : undefined

    if (line !== undefined) {
      onEdit?.(file, line)
    }
  }

  return (
    <section
      aria-label={`Diff of ${file.path}`}
      onKeyDown={handleKeyDown}
      className={`@container overflow-clip rounded-[8px] border bg-card shadow-card ${editing ? 'border-primary' : 'border-border'}`}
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

        <span className={`min-w-24 flex-1 truncate ${headerToneClass}`} title={pathLabel}>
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
          <ChangeCounts changes={diff ? changeStarts(diff).length : undefined} additions={file.additions} deletions={file.deletions} />
        )}

        {onShowOnly && (
          <button type="button" className={ACTION_CLASS} aria-label={`Show only ${file.path}`} title="Show only this file" onClick={() => onShowOnly(file.path)}>
            <FileText aria-hidden="true" className="size-3.5" />
            <span className={LABEL_CLASS}>Only this</span>
          </button>
        )}
        {onReview && file.kind === 'file' && !file.binary && file.status !== 'deleted' && (
          <button type="button" className={ACTION_CLASS} aria-label={`Review ${file.path}`} title="Open in a tab to edit it and comment on lines" onClick={() => onReview(file.path)}>
            <MessageSquarePlus aria-hidden="true" className="size-3.5" />
            <span className={LABEL_CLASS}>Review</span>
          </button>
        )}
        {onOpenWith && file.kind !== 'nestedRepository' && file.status !== 'deleted' && <OpenWith path={file.path} onOpen={onOpenWith} />}

        {fileEdit ? (
          <>
            {fileEdit.dirty && <span className="shrink-0 font-sans text-meta font-medium text-warning">Unsaved</span>}
            <button type="button" className={ACTION_CLASS} disabled={fileEdit.saving} aria-label={`Cancel editing ${file.path}`} onClick={() => onCancelEdit(file.path)}>
              <X aria-hidden="true" className="size-3.5" />
              Cancel
            </button>
            <button
              type="button"
              disabled={fileEdit.saving}
              aria-label={`Save ${file.path}`}
              title={`Save (${shortcut('Ctrl+S')})`}
              onClick={() => onSave(file.path)}
              className="inline-flex h-6 shrink-0 cursor-pointer items-center gap-1 rounded-control bg-primary px-2 font-sans text-meta font-medium text-primary-foreground disabled:cursor-not-allowed disabled:opacity-50"
            >
              {fileEdit.saving ? (
                <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
              ) : (
                <Save aria-hidden="true" className="size-3.5" />
              )}
              Save
            </button>
          </>
        ) : (
          canEdit &&
          !collapsed && (
            <button
              type="button"
              className={ACTION_CLASS}
              aria-label={`Edit ${file.path}`}
              title="Edit this file here. You can also double-click a line."
              onClick={() => onEdit(file)}
            >
              <Pencil aria-hidden="true" className="size-3.5" />
              <span className={LABEL_CLASS}>Edit</span>
            </button>
          )
        )}
        {canStage && !editing && (
          <button
            type="button"
            className={ACTION_CLASS}
            disabled={disabled || staging || !(canStageFile(file) || file.staged)}
            aria-label={stageLabel}
            title={file.kind === 'nestedRepository' ? 'Cannot stage a nested Git repository from this workspace.' : stageLabel}
            onClick={() => onToggleStage(file, toStage)}
          >
            {toStage ? <Plus aria-hidden="true" className="size-3.5" /> : <Minus aria-hidden="true" className="size-3.5" />}
            <span className={LABEL_CLASS}>{toStage ? 'Stage' : 'Unstage'}</span>
          </button>
        )}
        {onUndo && !editing && (
          <button
            type="button"
            className={ACTION_CLASS}
            disabled={!canUndoFile(file)}
            aria-label={`Undo changes in ${file.path}`}
            title={canUndoFile(file) ? `Undo changes in ${file.path}` : 'This file cannot be undone from here.'}
            onClick={() => onUndo(file)}
          >
            <Undo2 aria-hidden="true" className="size-3.5" />
            <span className={LABEL_CLASS}>Undo</span>
          </button>
        )}
      </header>

      {fileEdit && (fileEdit.error || changedOnDisk) && (
        <p role="alert" className="flex items-start gap-1.5 border-b border-border bg-danger/10 px-3 py-1.5 text-meta text-danger">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
          <span className="min-w-0 wrap-anywhere">
            {fileEdit.error ?? 'This file changed on disk while you edited it. Copy your text, then choose Cancel to see the new version.'}
          </span>
        </p>
      )}

      {!collapsed && (
        <DiffFileCardBody file={shown} diff={diff} canLoadFull={canLoadFull} loadingFull={loadingFull} onLoadFull={handleLoadFullForFile}>
          {diff && (
            <div data-diff-mode={viewMode} data-diff-wrap={wrapText ? 'on' : 'off'} onDoubleClick={handleDoubleClick}>
              <DiffCode diff={diff} mode={viewMode} wrap={wrapText} edit={codeEdit} keepResult={keepResult} onDrawn={handleDrawn} />
            </div>
          )}
        </DiffFileCardBody>
      )}
    </section>
  )
}

function DiffFileCardBody({
  file,
  diff,
  canLoadFull,
  loadingFull,
  onLoadFull,
  children,
}: {
  file: WorkspaceFileChangeDto
  diff: FileDiffMetadata | null
  canLoadFull: boolean
  loadingFull: boolean
  onLoadFull: () => void
  children: ReactNode
}) {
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

  if (!diff || diff.hunks.length === 0) {
    const message =
      file.status === 'renamed' && file.oldPath
        ? `Renamed from ${file.oldPath}, no content changes`
        : file.status === 'added' || file.status === 'untracked' || file.status === 'deleted'
          ? 'Empty file'
          : 'No content changes'
    return <p className="break-all p-3.5 text-ui text-muted-foreground">{message}</p>
  }

  return children
}
