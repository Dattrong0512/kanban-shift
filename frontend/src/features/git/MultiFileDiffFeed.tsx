import { observeElementRect, useVirtualizer } from '@tanstack/react-virtual'
import {
  AlertTriangle,
  Check,
  ChevronDown,
  ChevronRight,
  Copy,
  Loader2,
  RotateCw,
  UnfoldVertical,
  X,
} from 'lucide-react'
import {
  memo,
  useCallback,
  useEffect,
  useImperativeHandle,
  useMemo,
  useRef,
  useState,
  type Ref,
} from 'react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtime, type Realtime } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import {
  buildSplitRows,
  buildUnifiedRows,
  computeFileDiff,
  type RenderedSplitSide,
} from './diffCompute'
import {
  collapseAllDiffPaths,
  expandAllDiffPaths,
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
import { shouldAutoCollapse, sortDiffs } from './fileTreeModel'
import { FileTypeIcon } from './fileTypeIcon'
import {
  gitStage,
  gitUnstage,
  type DiffMode,
  type WorkspaceChangesDto,
  type WorkspaceFileChangeDto,
} from './gitApi'
import { setGitStatusValue, useTicketGitChanged } from './useGitStatus'
import { useScrollSync } from './useScrollSync'
import { WORD_DIFF_ADD_CLASS, WORD_DIFF_DEL_CLASS, type StyledDiffSpan } from './wordDiff'

export const PROGRESSIVE_MOUNT_BATCH_SIZE = 8
const COLLAPSED_CARD_ESTIMATE = 48
const EXPANDED_CARD_BASE_ESTIMATE = 72
const DIFF_LINE_HEIGHT_ESTIMATE = 20
const MAX_CARD_HEIGHT_ESTIMATE = 680
const FEED_GAP_PX = 12
const FEED_PADDING_PX = 12

export interface MultiFileDiffFeedHandle {
  scrollToFile: (path: string) => void
  expandAll: () => void
  collapseAll: () => void
}

export interface MultiFileDiffFeedProps {
  ref?: Ref<MultiFileDiffFeedHandle>
  projectId?: string
  ticketId: string
  /** Optional controlled changes snapshot; when omitted, fetches and stays synced via diffStore. */
  changes?: WorkspaceChangesDto | null
  diffScope?: DiffMode
  baseRef?: string
  /** Optional layout override (`'split' | 'unified'`); defaults to persisted diffStore preference. */
  viewMode?: DiffDisplayMode
  wrapText?: boolean
  ignoreWhitespace?: boolean
  disabled?: boolean
  realtime?: Realtime | null
  onToggleStage?: (file: WorkspaceFileChangeDto, nextStaged: boolean) => void | Promise<void>
  onLoadFullDiff?: (path: string) => void | Promise<void>
  onActiveFileChange?: (path: string | null) => void
  className?: string
}

/**
 * Primary Center-Right Code Changes feed rendering all changed files stacked vertically
 * in a virtualized, scroll-synced, progressive-mounted feed with sticky per-file headers.
 */
export function MultiFileDiffFeed({
  ref,
  projectId,
  ticketId,
  changes: controlledChanges,
  diffScope = 'current',
  baseRef = '',
  viewMode: viewModeProp,
  wrapText: wrapTextProp,
  ignoreWhitespace: ignoreWhitespaceProp,
  disabled = false,
  realtime,
  onToggleStage,
  onLoadFullDiff,
  onActiveFileChange,
  className,
}: MultiFileDiffFeedProps) {
  const contextRealtime = useRealtime()
  const activeRealtime = realtime !== undefined ? realtime : contextRealtime
  const prefs = useDiffViewPrefs()
  const effectiveViewMode = viewModeProp ?? prefs.mode
  const effectiveWrapText = wrapTextProp ?? prefs.wrapText
  const effectiveIgnoreWhitespace = ignoreWhitespaceProp ?? prefs.ignoreWhitespace

  const isControlled = controlledChanges !== undefined
  const storeSlice = useWorkspaceChanges(ticketId)
  const storeCollapsedPaths = useCollapsedDiffPaths(ticketId)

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
      setTicketChangesSnapshot(ticketId, controlledChanges, { immediate: true })
    }
  }, [isControlled, controlledChanges, ticketId])

  // Load initial changes when uncontrolled.
  useEffect(() => {
    if (isControlled) {
      return undefined
    }

    void loadTicketChanges(ticketId, {
      mode: diffScope,
      base: baseRef || undefined,
    })

    return undefined
  }, [isControlled, ticketId, diffScope, baseRef])

  // Ticket-scoped GitChanged incremental refresh when uncontrolled.
  const handleGitChanged = useCallback(
    (paths: readonly string[] | null) => {
      if (isControlled) {
        return
      }

      void refreshTicketChangesForPaths(ticketId, paths)
    },
    [isControlled, ticketId],
  )

  useTicketGitChanged(isControlled ? null : activeRealtime, projectId ?? null, ticketId, handleGitChanged)

  // Progressive rAF mount: reveal 8 files per animation frame so large diffs stay 60fps on open.
  const [mountState, setMountState] = useState<{ scopeKey: string; count: number }>(() => ({
    scopeKey: ticketId,
    count: Math.min(effectiveFiles.length, PROGRESSIVE_MOUNT_BATCH_SIZE),
  }))

  const activeMountedCount =
    mountState.scopeKey === ticketId
      ? Math.max(Math.min(effectiveFiles.length, PROGRESSIVE_MOUNT_BATCH_SIZE), Math.min(effectiveFiles.length, mountState.count))
      : Math.min(effectiveFiles.length, PROGRESSIVE_MOUNT_BATCH_SIZE)

  useEffect(() => {
    if (activeMountedCount >= effectiveFiles.length) {
      return undefined
    }

    const schedule =
      typeof window !== 'undefined' && typeof window.requestAnimationFrame === 'function'
        ? window.requestAnimationFrame
        : (cb: FrameRequestCallback) => globalThis.setTimeout(() => cb(Date.now()), 16) as unknown as number
    const cancel =
      typeof window !== 'undefined' && typeof window.cancelAnimationFrame === 'function'
        ? window.cancelAnimationFrame
        : (id: number) => globalThis.clearTimeout(id as unknown as ReturnType<typeof setTimeout>)

    const handle = schedule(() => {
      setMountState({
        scopeKey: ticketId,
        count: Math.min(effectiveFiles.length, activeMountedCount + PROGRESSIVE_MOUNT_BATCH_SIZE),
      })
    })

    return () => {
      cancel(handle)
    }
  }, [ticketId, activeMountedCount, effectiveFiles.length])

  const visibleCount = Math.min(effectiveFiles.length, activeMountedCount)
  const orderedPaths = useMemo(() => effectiveFiles.map((file) => file.path), [effectiveFiles])

  const scrollRef = useRef<HTMLDivElement>(null)
  const pendingScrollTargetRef = useRef<number | null>(null)

  const handleActiveFileFromScroll = useCallback(
    (path: string | null) => {
      setActiveFileInView(ticketId, path)
      onActiveFileChange?.(path)
    },
    [ticketId, onActiveFileChange],
  )

  const scrollSync = useScrollSync({
    containerRef: scrollRef,
    orderedPaths,
    onActiveFileChange: handleActiveFileFromScroll,
    enabled: effectiveFiles.length > 0,
  })

  // TanStack Virtual intentionally exposes an imperative virtualizer API bound to the scroll ref.
  // eslint-disable-next-line react-hooks/incompatible-library
  const virtualizer = useVirtualizer({
    count: visibleCount,
    getScrollElement: () => scrollRef.current,
    getItemKey: (index) => effectiveFiles[index]?.path ?? index,
    estimateSize: (index) => {
      const file = effectiveFiles[index]

      if (!file) {
        return COLLAPSED_CARD_ESTIMATE
      }

      if (collapsedPaths.has(file.path)) {
        return COLLAPSED_CARD_ESTIMATE
      }

      const estimatedLines = Math.max(4, file.additions + file.deletions + 8)
      return Math.min(MAX_CARD_HEIGHT_ESTIMATE, EXPANDED_CARD_BASE_ESTIMATE + estimatedLines * DIFF_LINE_HEIGHT_ESTIMATE)
    },
    gap: FEED_GAP_PX,
    paddingStart: FEED_PADDING_PX,
    paddingEnd: FEED_PADDING_PX,
    overscan: 3,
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

  // Complete deferred scrollToFile once progressive mount exposes the target index.
  useEffect(() => {
    const pendingIdx = pendingScrollTargetRef.current

    if (pendingIdx === null || pendingIdx >= visibleCount) {
      return
    }

    pendingScrollTargetRef.current = null
    virtualizer.scrollToIndex(pendingIdx, { align: 'start' })
  }, [visibleCount, virtualizer])

  const scrollToFile = useCallback(
    (path: string) => {
      const index = effectiveFiles.findIndex((file) => file.path === path)

      if (index < 0) {
        return
      }

      setDiffPathCollapsed(ticketId, path, false)
      scrollSync.beginProgrammaticScroll(path)
      setActiveFileInView(ticketId, path, { immediate: true })
      onActiveFileChange?.(path)

      if (index >= visibleCount) {
        pendingScrollTargetRef.current = index
        setMountState({
          scopeKey: ticketId,
          count: Math.min(effectiveFiles.length, index + 1),
        })
        return
      }

      virtualizer.scrollToIndex(index, { align: 'start' })
    },
    [effectiveFiles, ticketId, scrollSync, onActiveFileChange, visibleCount, virtualizer],
  )

  const expandAll = useCallback(() => {
    expandAllDiffPaths(ticketId)
  }, [ticketId])

  const collapseAll = useCallback(() => {
    collapseAllDiffPaths(ticketId)
  }, [ticketId])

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
  const [stageErrorState, setStageErrorState] = useState<{ ticketId: string; message: string | null }>({
    ticketId,
    message: null,
  })
  const stageError = stageErrorState.ticketId === ticketId ? stageErrorState.message : null

  const handleStageToggle = useCallback(
    async (file: WorkspaceFileChangeDto, nextStaged: boolean) => {
      if (disabled) {
        return
      }

      const targetTicketId = ticketId
      const stagePaths =
        file.oldPath && file.oldPath !== file.path ? [file.oldPath, file.path] : [file.path]

      setStageErrorState({ ticketId: targetTicketId, message: null })

      if (onToggleStage) {
        setStagingPaths((prev) => {
          const next = new Set(prev)
          next.add(file.path)
          return next
        })

        try {
          await onToggleStage(file, nextStaged)
        } catch (error: unknown) {
          const fallback = nextStaged ? `Could not stage ${file.path}.` : `Could not unstage ${file.path}.`
          setStageErrorState({
            ticketId: targetTicketId,
            message: apiErrorMessage(error, fallback) || fallback,
          })
        } finally {
          setStagingPaths((prev) => {
            const next = new Set(prev)
            next.delete(file.path)
            return next
          })
        }

        return
      }

      if (!projectId) {
        return
      }

      setStagingPaths((prev) => {
        const next = new Set(prev)
        next.add(file.path)
        return next
      })

      try {
        const updatedStatus = nextStaged
          ? await gitStage(projectId, stagePaths, targetTicketId)
          : await gitUnstage(projectId, stagePaths, targetTicketId)

        setGitStatusValue(projectId, updatedStatus, targetTicketId)

        if (!isControlled) {
          await refreshTicketChangesForPaths(targetTicketId, stagePaths)
        }
      } catch (error: unknown) {
        const fallback = nextStaged ? `Could not stage ${file.path}.` : `Could not unstage ${file.path}.`
        setStageErrorState({
          ticketId: targetTicketId,
          message: apiErrorMessage(error, fallback) || fallback,
        })
      } finally {
        setStagingPaths((prev) => {
          const next = new Set(prev)
          next.delete(file.path)
          return next
        })
      }
    },
    [disabled, onToggleStage, projectId, ticketId, isControlled],
  )

  const handleToggleCollapse = useCallback(
    (path: string) => {
      toggleDiffPathCollapsed(ticketId, path)
    },
    [ticketId],
  )

  const handleStageCard = useCallback(
    (file: WorkspaceFileChangeDto, nextStaged: boolean) => {
      void handleStageToggle(file, nextStaged)
    },
    [handleStageToggle],
  )

  const handleLoadFull = useCallback(
    (path: string) => {
      if (onLoadFullDiff) {
        void onLoadFullDiff(path)
        return
      }

      void loadOmittedFileContent(ticketId, path)
    },
    [onLoadFullDiff, ticketId],
  )

  const handleRetry = useCallback(() => {
    void loadTicketChanges(ticketId, {
      mode: diffScope,
      base: baseRef || undefined,
    })
  }, [ticketId, diffScope, baseRef])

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
        <span className="inline-flex items-center gap-2 text-sm text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading changes…</span>
        </span>
      </div>
    )
  }

  if (effectiveFiles.length === 0) {
    return (
      <div
        data-testid="diff-feed-empty"
        className={`flex min-h-0 flex-1 items-center justify-center bg-surface p-6 ${className ?? ''}`}
      >
        <p className="text-sm text-muted-foreground">No changes yet</p>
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
    lastItem && lastItem.index < visibleCount - 1
      ? Math.max(0, virtualizer.getTotalSize() - lastItem.end - FEED_PADDING_PX - FEED_GAP_PX)
      : 0

  return (
    <div className={`flex min-h-0 flex-1 flex-col bg-surface ${className ?? ''}`}>
      {stageError && (
        <div
          role="alert"
          data-testid="diff-stage-error"
          className="flex shrink-0 items-center justify-between gap-2 border-b border-border bg-danger/10 px-3 py-1.5 text-[12.5px] text-danger"
        >
          <span className="flex min-w-0 items-center gap-1.5">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">{stageError}</span>
          </span>
          <button
            type="button"
            aria-label="Dismiss stage error"
            onClick={() => setStageErrorState({ ticketId, message: null })}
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
                ignoreWhitespace={effectiveIgnoreWhitespace}
                disabled={disabled}
                canStage={Boolean(onToggleStage || projectId)}
                staging={isStaging}
                loadingFull={isLoadingFull}
                registerFileElement={scrollSync.registerFileElement}
                measureElement={virtualizer.measureElement}
                onToggleCollapse={handleToggleCollapse}
                onToggleStage={handleStageCard}
                onLoadFull={handleLoadFull}
              />
            )
          })}

          {paddingBottom > 0 && <div aria-hidden="true" style={{ height: `${paddingBottom}px` }} />}
        </div>
      </div>
    </div>
  )
}

export default MultiFileDiffFeed

interface VirtualizedDiffItemProps {
  index: number
  file: WorkspaceFileChangeDto
  collapsed: boolean
  viewMode: DiffDisplayMode
  wrapText: boolean
  ignoreWhitespace: boolean
  disabled: boolean
  canStage: boolean
  staging: boolean
  loadingFull: boolean
  registerFileElement: (path: string, element: HTMLElement | null) => void
  measureElement: (node: HTMLDivElement | null) => void
  onToggleCollapse: (path: string) => void
  onToggleStage: (file: WorkspaceFileChangeDto, nextStaged: boolean) => void
  onLoadFull: (path: string) => void
}

const VirtualizedDiffItem = memo(function VirtualizedDiffItem({
  index,
  file,
  collapsed,
  viewMode,
  wrapText,
  ignoreWhitespace,
  disabled,
  canStage,
  staging,
  loadingFull,
  registerFileElement,
  measureElement,
  onToggleCollapse,
  onToggleStage,
  onLoadFull,
}: VirtualizedDiffItemProps) {
  const setItemRef = useCallback(
    (el: HTMLDivElement | null) => {
      registerFileElement(file.path, el)
      measureElement(el)
    },
    [file.path, registerFileElement, measureElement],
  )

  return (
    <div ref={setItemRef} data-index={index} data-diff-file={file.path}>
      <DiffFileCard
        file={file}
        collapsed={collapsed}
        viewMode={viewMode}
        wrapText={wrapText}
        ignoreWhitespace={ignoreWhitespace}
        disabled={disabled}
        canStage={canStage}
        staging={staging}
        loadingFull={loadingFull}
        onToggleCollapse={onToggleCollapse}
        onToggleStage={onToggleStage}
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
  ignoreWhitespace: boolean
  disabled: boolean
  canStage: boolean
  staging: boolean
  loadingFull: boolean
  onToggleCollapse: (path: string) => void
  onToggleStage: (file: WorkspaceFileChangeDto, nextStaged: boolean) => void
  onLoadFull: (path: string) => void
}

const DiffFileCard = memo(function DiffFileCard({
  file,
  collapsed,
  viewMode,
  wrapText,
  ignoreWhitespace,
  disabled,
  canStage,
  staging,
  loadingFull,
  onToggleCollapse,
  onToggleStage,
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
  const stageDisabled =
    disabled ||
    staging ||
    !canStage ||
    file.kind === 'nestedRepository' ||
    file.status === 'conflicted'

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
      <header className="sticky top-0 z-10 flex min-h-[38px] items-center gap-2 border-b border-border bg-card px-3 font-mono text-[12.5px]">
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
          {pathLabel}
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
          <span className="shrink-0 font-mono text-[12px] text-muted-foreground">binary</span>
        ) : (
          <span className="flex shrink-0 items-center gap-1 font-mono text-[12px] tabular-nums">
            <span className="text-success">+{file.additions}</span>
            <span className="text-danger">-{file.deletions}</span>
          </span>
        )}

        <label className="inline-flex shrink-0 cursor-pointer items-center">
          <input
            type="checkbox"
            checked={file.staged}
            disabled={stageDisabled}
            aria-label={file.staged ? `Unstage ${file.path}` : `Stage ${file.path}`}
            title={
              file.kind === 'nestedRepository'
                ? 'Cannot stage a nested Git repository from this workspace.'
                : file.staged
                  ? `Unstage ${file.path}`
                  : `Stage ${file.path}`
            }
            onChange={(event) => onToggleStage(file, event.target.checked)}
          />
        </label>
      </header>

      {!collapsed && (
        <DiffFileCardBody
          file={file}
          viewMode={viewMode}
          wrapText={wrapText}
          ignoreWhitespace={ignoreWhitespace}
          expandedGapIds={expandedGapIds}
          loadingFull={loadingFull}
          onExpandGap={handleExpandGap}
          onLoadFull={handleLoadFullForFile}
        />
      )}
    </section>
  )
})

function DiffFileCardBody({
  file,
  viewMode,
  wrapText,
  ignoreWhitespace,
  expandedGapIds,
  loadingFull,
  onExpandGap,
  onLoadFull,
}: {
  file: WorkspaceFileChangeDto
  viewMode: DiffDisplayMode
  wrapText: boolean
  ignoreWhitespace: boolean
  expandedGapIds: ReadonlySet<string>
  loadingFull: boolean
  onExpandGap: (gapId: string) => void
  onLoadFull: () => void
}) {
  const computed = useMemo(() => {
    if (file.binary || file.contentOmitted || file.tooLarge || file.kind === 'nestedRepository' || file.kind === 'directory') {
      return null
    }

    return computeFileDiff(file, ignoreWhitespace)
  }, [file, ignoreWhitespace])

  const unifiedRows = useMemo(
    () => (computed && viewMode === 'unified' ? buildUnifiedRows(computed, expandedGapIds, ignoreWhitespace) : []),
    [computed, viewMode, expandedGapIds, ignoreWhitespace],
  )

  const splitRows = useMemo(
    () => (computed && viewMode === 'split' ? buildSplitRows(computed, expandedGapIds, ignoreWhitespace) : []),
    [computed, viewMode, expandedGapIds, ignoreWhitespace],
  )

  if (file.kind === 'nestedRepository') {
    const displayPath = file.path.replace(/\/+$/, '')
    return (
      <p className="p-3.5 text-[13px] text-muted-foreground">
        <InlineCodeText
          text={`\`${displayPath}\` is a separate Git repository inside this workspace, so its files are not shown here.`}
        />
      </p>
    )
  }

  if (file.kind === 'directory') {
    const displayPath = file.path.replace(/\/+$/, '')
    return (
      <p className="p-3.5 text-[13px] text-muted-foreground">
        <InlineCodeText text={`\`${displayPath}\` is a directory, so no file diff is shown.`} />
      </p>
    )
  }

  if (file.binary) {
    return <p className="p-3.5 text-[13px] text-muted-foreground">Binary file — no text diff.</p>
  }

  if (file.contentOmitted || file.tooLarge) {
    return (
      <div className="flex flex-wrap items-center justify-between gap-3 bg-surface/60 px-3.5 py-3 text-[13px] text-muted-foreground">
        <span>
          Diff content omitted by default to keep the workspace fast (+{file.additions} -{file.deletions}).
        </span>
        <Button
          variant="secondary"
          onClick={onLoadFull}
          disabled={loadingFull}
          className="h-7 rounded-[6px] px-2.5 text-[12.5px]"
        >
          {loadingFull && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
          <span>Load full diff</span>
        </Button>
      </div>
    )
  }

  if (!computed || computed.sections.length === 0) {
    const message =
      file.status === 'renamed' && file.oldPath
        ? `Renamed from ${file.oldPath}, no content changes`
        : file.status === 'added' || file.status === 'untracked' || file.status === 'deleted'
          ? 'Empty file'
          : 'No content changes'
    return <p className="break-all p-3.5 text-[13px] text-muted-foreground">{message}</p>
  }

  const textWrapClass = wrapText ? 'whitespace-pre-wrap break-words [overflow-wrap:anywhere]' : 'whitespace-pre'

  return (
    <div className={wrapText ? 'overflow-x-clip bg-background' : 'overflow-x-auto bg-background'}>
      <div
        data-diff-mode={viewMode}
        data-diff-wrap={wrapText ? 'on' : 'off'}
        className={`${wrapText ? 'w-full' : 'w-max min-w-full'} font-mono text-[12.5px] leading-[1.55] text-foreground`}
      >
        {viewMode === 'split'
          ? splitRows.map((row) => {
              if (row.type === 'gap') {
                return <GapRow key={row.key} hiddenCount={row.gap.hiddenCount} onExpand={() => onExpandGap(row.gap.id)} />
              }

              if (row.type === 'hunk') {
                return (
                  <div key={row.key} className="border-y border-border/60 bg-muted/60 px-3 py-0.5 text-[12px] text-muted-foreground">
                    {row.text}
                  </div>
                )
              }

              return (
                <div
                  key={row.key}
                  className={
                    wrapText
                      ? 'grid grid-cols-2 divide-x divide-border'
                      : 'grid grid-cols-[minmax(max-content,1fr)_minmax(max-content,1fr)] divide-x divide-border'
                  }
                >
                  <SplitCell side={row.left} wrapClass={textWrapClass} />
                  <SplitCell side={row.right} wrapClass={textWrapClass} />
                </div>
              )
            })
          : unifiedRows.map((row) => {
              if (row.type === 'gap') {
                return <GapRow key={row.key} hiddenCount={row.gap.hiddenCount} onExpand={() => onExpandGap(row.gap.id)} />
              }

              if (row.type === 'hunk') {
                return (
                  <div key={row.key} className="border-y border-border/60 bg-muted/60 px-3 py-0.5 text-[12px] text-muted-foreground">
                    {row.text}
                  </div>
                )
              }

              const rowBg =
                row.kind === 'add'
                  ? 'bg-[var(--diff-add-bg)]'
                  : row.kind === 'del'
                    ? 'bg-[var(--diff-del-bg)]'
                    : 'bg-background'
              const gutterBg =
                row.kind === 'add'
                  ? 'bg-[var(--diff-add-gutter)] text-success'
                  : row.kind === 'del'
                    ? 'bg-[var(--diff-del-gutter)] text-danger'
                    : 'bg-surface/60 text-muted-foreground'
              const marker = row.kind === 'add' ? '+' : row.kind === 'del' ? '−' : ' '
              const markerTone =
                row.kind === 'add'
                  ? 'text-success font-semibold'
                  : row.kind === 'del'
                    ? 'text-danger font-semibold'
                    : 'text-muted-foreground'

              return (
                <div key={row.key} data-diff-line={row.kind} className={`flex min-w-0 ${rowBg}`}>
                  <span className={`w-10 shrink-0 select-none pr-2 text-right tabular-nums ${gutterBg}`}>
                    {row.oldNo ?? ''}
                  </span>
                  <span className={`w-10 shrink-0 select-none border-r border-border/60 pr-2 text-right tabular-nums ${gutterBg}`}>
                    {row.newNo ?? ''}
                  </span>
                  <span aria-hidden="true" className={`w-5 shrink-0 select-none text-center ${markerTone}`}>
                    {marker}
                  </span>
                  <span className={`min-w-0 flex-1 pr-3 ${textWrapClass}`}>
                    <HighlightedCodeSpans spans={row.spans} kind={row.kind} />
                  </span>
                </div>
              )
            })}
      </div>
    </div>
  )
}

function GapRow({ hiddenCount, onExpand }: { hiddenCount: number; onExpand: () => void }) {
  return (
    <div className="flex items-center border-y border-border/70 bg-surface px-2 py-0.5">
      <button
        type="button"
        onClick={onExpand}
        className="inline-flex cursor-pointer items-center gap-1.5 rounded-[5px] px-2 py-0.5 font-sans text-[12px] font-medium text-muted-foreground transition-colors duration-150 ease-out hover:bg-muted hover:text-foreground"
      >
        <UnfoldVertical aria-hidden="true" className="size-3.5 shrink-0" />
        <span>
          Expand {hiddenCount} hidden {hiddenCount === 1 ? 'line' : 'lines'}
        </span>
      </button>
    </div>
  )
}

function SplitCell({ side, wrapClass }: { side: RenderedSplitSide | null; wrapClass: string }) {
  if (!side) {
    return <div className="min-h-[20px] bg-surface/55" />
  }

  const rowBg =
    side.kind === 'add'
      ? 'bg-[var(--diff-add-bg)]'
      : side.kind === 'del'
        ? 'bg-[var(--diff-del-bg)]'
        : 'bg-background'
  const gutterBg =
    side.kind === 'add'
      ? 'bg-[var(--diff-add-gutter)] text-success'
      : side.kind === 'del'
        ? 'bg-[var(--diff-del-gutter)] text-danger'
        : 'bg-surface/60 text-muted-foreground'
  const marker = side.kind === 'add' ? '+' : side.kind === 'del' ? '−' : ' '
  const markerTone =
    side.kind === 'add'
      ? 'text-success font-semibold'
      : side.kind === 'del'
        ? 'text-danger font-semibold'
        : 'text-muted-foreground'

  return (
    <div data-diff-line={side.kind} className={`flex min-w-0 ${rowBg}`}>
      <span className={`w-10 shrink-0 select-none border-r border-border/60 pr-2 text-right tabular-nums ${gutterBg}`}>
        {side.lineNo ?? ''}
      </span>
      <span aria-hidden="true" className={`w-5 shrink-0 select-none text-center ${markerTone}`}>
        {marker}
      </span>
      <span className={`min-w-0 flex-1 pr-2 ${wrapClass}`}>
        <HighlightedCodeSpans spans={side.spans} kind={side.kind} />
      </span>
    </div>
  )
}

function HighlightedCodeSpans({
  spans,
  kind,
}: {
  spans: readonly StyledDiffSpan[]
  kind: 'ctx' | 'del' | 'add'
}) {
  if (spans.length === 0) {
    return <>&nbsp;</>
  }

  const wordClass = kind === 'add' ? WORD_DIFF_ADD_CLASS : kind === 'del' ? WORD_DIFF_DEL_CLASS : ''

  return (
    <>
      {spans.map((span, idx) => {
        const classes = [span.syntaxClass ?? '', span.changed ? wordClass : ''].filter(Boolean).join(' ')

        if (!classes) {
          return <span key={idx}>{span.text}</span>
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
