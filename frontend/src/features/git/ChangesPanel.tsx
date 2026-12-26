import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import {
  AlertTriangle,
  ArrowUp,
  CheckCircle2,
  ClipboardCopy,
  GitBranch,
  GitCommitHorizontal,
  GitMerge,
  Loader2,
  RefreshCw,
  RotateCw,
  Sparkles,
  Undo2,
  Upload,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Chip } from '../../shared/ui/Chip'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { ApiError } from '../../lib/api'
import {
  changedPaths,
  gitBranches,
  gitCommitStaged,
  gitDiff,
  gitFetch,
  gitGenerateCommitMessage,
  gitPublishPreview,
  gitPush,
  gitStage,
  gitUnstage,
  normalizeRepoPathKey,
  type BranchList,
  type DiffMode,
  type DiffSummary,
  type FileChange,
  type MergeResult,
  type PublishPreview,
} from './gitApi'
import { useRealtime, type Realtime } from '../../lib/realtime'
import { commitDelivery, getDelivery, pushDelivery } from '../workflow/workflowApi'
import { Disclosure } from '../../shared/ui/Disclosure'
import { CalmError } from '../../shared/ui/CalmError'
import { BaseBranchCombobox } from './BaseBranchCombobox'
import { BranchMenu } from './BranchMenu'
import { listCheckouts, type GitCheckout } from './checkoutApi'
import type { UndoRequest } from './checkoutStore'
import { sortDiffs } from './diffFiles'
import { DiffView } from './DiffView'
import { statusLetterTone } from './fileStatus'
import { UndoDialog } from './GitDialogs'
import { GitFileList } from './GitFileList'
import { MergeBranchDialog } from './MergeBranchDialog'
import { useGitStatus, type GitStatusState } from './useGitStatus'
import { useOpenFileDiff } from './useOpenFileDiff'
import { shortcut } from '../../lib/platform'

interface Props {
  projectId: string
  ticketId?: string
  branch?: string
  running?: boolean
  git: GitStatusState
  realtime?: Realtime | null
  /** The project folder, shown as the root of the file tree. */
  rootPath?: string
}

interface Failure {
  message: string
  detail?: string | null
  retry?: () => void
}

function isNestedRepositoryEntry(file: FileChange, discoveredNested: ReadonlySet<string>): boolean {
  if (file.isNestedRepository) {
    return true
  }

  if (file.kind === 'untracked' && file.path.endsWith('/')) {
    return true
  }

  return discoveredNested.has(normalizeRepoPathKey(file.path))
}

function toFailure(e: unknown, fallback: string, retry?: () => void): Failure {
  if (e instanceof ApiError) {
    return { message: e.message, detail: e.detail, retry }
  }

  return { message: fallback, retry }
}

export const BASE_REF_DEBOUNCE_MS = 400

function isInteractiveInputTarget(target: EventTarget | null): boolean {
  if (!(target instanceof HTMLElement)) {
    return false
  }

  if (target.closest('[role="dialog"], [role="alertdialog"]')) {
    return true
  }

  if (target.isContentEditable) {
    return true
  }

  const tag = target.tagName

  if (tag === 'TEXTAREA' || tag === 'SELECT') {
    return true
  }

  if (tag === 'INPUT') {
    const type = (target as HTMLInputElement).type.toLowerCase()
    return type !== 'checkbox' && type !== 'radio' && type !== 'button'
  }

  return false
}

/** Changes tab (D26) for a started ticket workspace. */
export function TicketChanges({
  projectId,
  ticketId,
  branch,
  running,
  realtime,
}: {
  projectId: string
  ticketId: string
  branch: string
  running: boolean
  realtime?: Realtime | null
}) {
  const contextRealtime = useRealtime()
  const activeRealtime = realtime !== undefined ? realtime : contextRealtime
  const git = useGitStatus(projectId, activeRealtime, ticketId)
  return <ChangesPanel projectId={projectId} ticketId={ticketId} branch={branch} git={git} running={running} realtime={activeRealtime} />
}

export function ChangesPanel({ projectId, git, ticketId, branch, running, realtime, rootPath = 'Repository' }: Props) {
  const contextRealtime = useRealtime()
  const activeRealtime = realtime !== undefined ? realtime : contextRealtime
  const { status, error: statusError, version, refresh, setStatus } = git
  const [mode, setMode] = useState<DiffMode>('current')
  const [baseInput, setBaseInput] = useState('')
  const [committedBaseRef, setCommittedBaseRef] = useState('')
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [fetchingBranches, setFetchingBranches] = useState(false)
  const [summary, setSummary] = useState<DiffSummary | null>(null)
  // undefined = untouched (auto-select first changed file); null = explicitly unselected/cancelled; string = chosen path.
  const [selectedFile, setSelectedFile] = useState<string | null | undefined>(undefined)
  const [undo, setUndo] = useState<{ checkout: GitCheckout; request: UndoRequest } | null>(null)
  const [message, setMessage] = useState('')
  const [busy, setBusy] = useState<'stage' | 'generate' | 'commit' | 'preview' | 'push' | null>(null)
  const [failure, setFailure] = useState<Failure | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [preview, setPreview] = useState<PublishPreview | null>(null)
  const [secretsReviewed, setSecretsReviewed] = useState(false)
  const [mergeOpen, setMergeOpen] = useState(false)
  const [prDescription, setPrDescription] = useState<string | null>(null)
  const [loadingPr, setLoadingPr] = useState(false)
  const [prPreviewOpen, setPrPreviewOpen] = useState(false)
  const [retryTick, setRetryTick] = useState(0)
  const fileListRef = useRef<HTMLDivElement>(null)

  const paths = useMemo(() => (status ? changedPaths(status) : []), [status])
  const stagedCount = useMemo(() => (status ? status.files.filter((f) => f.kind === 'staged').length : 0), [status])

  const basePaths = useMemo(() => {
    if (!summary) {
      return []
    }

    const seen = new Set<string>()
    const result: string[] = []

    for (const f of summary.files) {
      if (!seen.has(f.path)) {
        seen.add(f.path)
        result.push(f.path)
      }
    }

    for (const p of summary.untracked) {
      if (!seen.has(p)) {
        seen.add(p)
        result.push(p)
      }
    }

    return result
  }, [summary])

  const visibleFiles = useMemo(() => {
    if (mode === 'base') {
      return basePaths
    }

    // The same order as the sections of the file list.
    const groups: FileChange['kind'][][] = [['conflicted'], ['staged'], ['unstaged', 'untracked']]
    const files = groups.flatMap((kinds) => sortDiffs(status?.files.filter((f) => kinds.includes(f.kind)) ?? []))
    return [...new Set(files.map((f) => f.path))]
  }, [mode, basePaths, status])

  // Auto-select the first changed file on open (unless the user explicitly cancelled selection),
  // and drop a file that leaves the working-tree list after commit or revert.
  const allModePaths = mode === 'current' ? paths : basePaths
  const openFile =
    selectedFile === null
      ? null
      : selectedFile !== undefined && allModePaths.includes(selectedFile)
        ? selectedFile
        : (visibleFiles[0] ?? null)

  const {
    effectiveDiffState,
    isDiffSlow,
    retryDiff,
    cancelDiff: cancelOpenFileDiff,
    handleLoadAnyway,
    loadingAnyway,
    discoveredNested,
  } = useOpenFileDiff({ projectId, ticketId, mode, committedBaseRef, openFile, version, retryTick, realtime: activeRealtime })

  function cancelDiff() {
    cancelOpenFileDiff()
    setSelectedFile(null)
  }

  // Lazily load branch options when the user switches to Branch vs base mode.
  useEffect(() => {
    if (mode !== 'base') {
      return undefined
    }

    let cancelled = false

    gitBranches(projectId, ticketId)
      .then((list) => {
        if (!cancelled && list && (Array.isArray(list.local) || Array.isArray(list.remote))) {
          setBranches(list)
        }
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [mode, projectId, ticketId])

  const handleFetchBranches = useCallback(async () => {
    setFetchingBranches(true)

    try {
      await gitFetch(projectId)
      const list = await gitBranches(projectId, ticketId)
      setBranches(list)
    } catch {
      // Keep current branch options if fetch fails.
    } finally {
      setFetchingBranches(false)
    }
  }, [projectId, ticketId])

  // Debounce free-text edits to the Base branch input so typing does not spam diff requests.
  useEffect(() => {
    if (mode !== 'base') {
      return undefined
    }

    const trimmed = baseInput.trim()

    if (trimmed === committedBaseRef) {
      return undefined
    }

    const timer = window.setTimeout(() => {
      setCommittedBaseRef(trimmed)
    }, BASE_REF_DEBOUNCE_MS)

    return () => {
      window.clearTimeout(timer)
    }
  }, [mode, baseInput, committedBaseRef])

  const commitBaseRef = useCallback((value: string) => {
    setBaseInput(value)
    setCommittedBaseRef(value.trim())
  }, [])

  // Base mode: list of everything the branch changes vs. the merge base.
  useEffect(() => {
    if (mode !== 'base') {
      return undefined
    }

    const controller = new AbortController()

    gitDiff(projectId, 'base', committedBaseRef || undefined, ticketId, controller.signal)
      .then((s) => {
        if (!controller.signal.aborted) {
          setSummary(s)
          setFailure(null)
        }
      })
      .catch((e: unknown) => {
        if (!controller.signal.aborted) {
          setSummary(null)
          setFailure(toFailure(e, 'Could not compute the diff.', () => setRetryTick((t) => t + 1)))
        }
      })

    return () => {
      controller.abort()
    }
  }, [projectId, ticketId, mode, committedBaseRef, version, retryTick])

  const listedFiles = useMemo(
    () => status?.files.map((f) => (isNestedRepositoryEntry(f, discoveredNested) ? { ...f, isNestedRepository: true } : f)) ?? [],
    [status, discoveredNested],
  )

  const handlePanelKeyDown = useCallback(
    (e: KeyboardEvent<HTMLDivElement>) => {
      if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') {
        return
      }

      if (e.altKey || e.ctrlKey || e.metaKey || isInteractiveInputTarget(e.target)) {
        return
      }

      if (visibleFiles.length === 0) {
        return
      }

      e.preventDefault()
      const currentIndex = openFile !== null ? visibleFiles.indexOf(openFile) : -1
      const delta = e.key === 'ArrowDown' ? 1 : -1
      const nextIndex =
        currentIndex < 0
          ? 0
          : Math.max(0, Math.min(visibleFiles.length - 1, currentIndex + delta))
      const nextPath = visibleFiles[nextIndex]!
      setSelectedFile(nextPath)

      const listEl = fileListRef.current

      if (listEl) {
        const buttons = listEl.querySelectorAll<HTMLButtonElement>('button[data-file-path]')

        for (const button of buttons) {
          if (button.dataset.filePath === nextPath) {
            if (listEl.contains(document.activeElement)) {
              button.focus()
            }

            button.scrollIntoView?.({ block: 'nearest' })
            break
          }
        }
      }
    },
    [openFile, visibleFiles],
  )

  const stagePaths = async (targetPaths: string[]) => {
    if (running || busy !== null || targetPaths.length === 0) {
      return
    }

    setBusy('stage')
    setFailure(null)
    setNotice(null)

    try {
      const updated = await gitStage(projectId, targetPaths, ticketId)
      setStatus(updated)
    } catch (e) {
      setFailure(toFailure(e, 'Could not stage the selected path.', () => void stagePaths(targetPaths)))
    } finally {
      setBusy(null)
    }
  }

  const unstagePaths = async (targetPaths: string[]) => {
    if (running || busy !== null || targetPaths.length === 0) {
      return
    }

    setBusy('stage')
    setFailure(null)
    setNotice(null)

    try {
      const updated = await gitUnstage(projectId, targetPaths, ticketId)
      setStatus(updated)
    } catch (e) {
      setFailure(toFailure(e, 'Could not unstage the selected path.', () => void unstagePaths(targetPaths)))
    } finally {
      setBusy(null)
    }
  }

  const askUndo = async (request: UndoRequest) => {
    setFailure(null)
    setNotice(null)

    try {
      const checkout = (await listCheckouts(projectId)).find((c) => (ticketId ? c.ticketId === ticketId : c.primary))

      if (!checkout) {
        setFailure({ message: 'Git does not list this checkout any more.' })
        return
      }

      setUndo({ checkout, request })
    } catch (e) {
      setFailure(toFailure(e, 'Could not read the checkout.', () => void askUndo(request)))
    }
  }

  const stageBlocked = running ? 'Wait for the running step.' : busy !== null ? 'Wait for the current operation.' : null
  const openChange = mode === 'current' && openFile !== null ? listedFiles.filter((f) => f.path === openFile) : []

  const generateMessage = async () => {
    if (running || busy !== null || paths.length === 0) {
      return
    }

    setBusy('generate')
    setFailure(null)
    setNotice(null)

    try {
      const suggestion = await gitGenerateCommitMessage(projectId, { ticketId })
      setMessage(suggestion.message)
      setNotice(
        suggestion.fromStaged
          ? `Suggested commit message from ${suggestion.fileCount} staged file${suggestion.fileCount === 1 ? '' : 's'}.`
          : `Suggested commit message from ${suggestion.fileCount} changed file${suggestion.fileCount === 1 ? '' : 's'}.`,
      )
    } catch (e) {
      setFailure(toFailure(e, 'Could not generate a commit message.', () => void generateMessage()))
    } finally {
      setBusy(null)
    }
  }

  const commit = async () => {
    if (running || busy !== null || !message.trim() || stagedCount === 0) {
      return
    }

    setBusy('commit')
    setFailure(null)
    setNotice(null)

    try {
      const result = ticketId ? await commitDelivery(ticketId, message, null, true) : await gitCommitStaged(projectId, message)
      setMessage('')
      setNotice(`Committed ${result.sha?.slice(0, 7) ?? ''} — ${message.trim().split('\n')[0]}`)
      refresh()
    } catch (e) {
      setFailure(toFailure(e, 'The commit failed.', () => void commit()))
    } finally {
      setBusy(null)
    }
  }

  const startPush = async () => {
    if (running || busy !== null) {
      return
    }

    setBusy('preview')
    setFailure(null)
    setNotice(null)
    setSecretsReviewed(false)

    try {
      setPreview(await gitPublishPreview(projectId, ticketId))
    } catch (e) {
      setFailure(toFailure(e, 'Could not prepare the push.', () => void startPush()))
    } finally {
      setBusy(null)
    }
  }

  const confirmPush = async () => {
    if (!preview) {
      return
    }

    setBusy('push')
    setFailure(null)

    try {
      const acknowledged = (preview.secretWarnings.length > 0 || Boolean(preview.secretScanFailed)) && secretsReviewed

      if (ticketId) {
        await pushDelivery(ticketId, acknowledged, preview.previewToken)
      } else {
        await gitPush(projectId, acknowledged, preview.previewToken)
      }

      setPreview(null)
      setNotice(`Pushed ${preview.branch} to ${preview.remote}.`)
      refresh()
    } catch (e) {
      setFailure(toFailure(e, 'The push failed.', () => void confirmPush()))
    } finally {
      setBusy(null)
    }
  }

  const handleMerged = (result: MergeResult) => {
    setMergeOpen(false)
    setFailure(null)
    setNotice(
      result.alreadyUpToDate
        ? `${result.targetBranch} is already up to date with ${result.sourceBranch}.`
        : `Merged ${result.sourceBranch} into ${result.targetBranch} (${result.headSha.slice(0, 7)}).`,
    )
    refresh()
  }

  const loadPrDescription = async (): Promise<string | null> => {
    if (!ticketId) {
      return null
    }

    setLoadingPr(true)
    setFailure(null)

    try {
      const delivery = await getDelivery(ticketId)
      setPrDescription(delivery.prDescription)
      return delivery.prDescription
    } catch (e) {
      setFailure(toFailure(e, 'Could not load PR description.'))
      return null
    } finally {
      setLoadingPr(false)
    }
  }

  const copyPrDescription = async () => {
    if (!ticketId) {
      return
    }

    const description = prDescription ?? (await loadPrDescription())

    if (!description) {
      return
    }

    try {
      await navigator.clipboard.writeText(description)
      setNotice('PR description copied')
    } catch {
      setFailure({ message: 'Could not copy to the clipboard.' })
    }
  }

  const handlePrPreviewToggle = (open: boolean) => {
    setPrPreviewOpen(open)

    if (open && prDescription === null && !loadingPr) {
      void loadPrDescription()
    }
  }

  const onMessageKey = (e: KeyboardEvent<HTMLTextAreaElement>) => {
    if (e.key === 'Enter' && (e.ctrlKey || e.metaKey)) {
      e.preventDefault()
      void commit()
    }
  }

  if (statusError) {
    return (
      <div className="p-3">
        <CalmError message={statusError} actionLabel="Retry" actionIcon={RotateCw} onAction={refresh} />
      </div>
    )
  }

  if (!status) {
    return (
      <p className="flex items-center gap-2 p-4 text-ui text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Reading Git status…
      </p>
    )
  }

  const activeBranch = status.branch ?? branch ?? null
  const hasRemote = status.hasRemote !== false
  const hasPushableCommits = !running && !status.detached && status.branch !== null && status.hasCommits && (status.upstream === null || status.ahead > 0)
  const canPush = hasRemote && hasPushableCommits
  const noRemoteBlocked = !hasRemote && hasPushableCommits
  const hasFiles = paths.length > 0
  const pushLabel = status.ahead > 0 ? `Push ↑${status.ahead}` : status.upstream ? 'Push' : 'Publish'

  return (
    <div className="@container flex min-h-0 flex-1 flex-col bg-surface" onKeyDown={handlePanelKeyDown}>
      <div className="grid min-h-0 flex-1 grid-cols-1 grid-rows-[minmax(160px,2fr)_minmax(180px,3fr)] overflow-y-auto @[720px]:grid-cols-[360px_minmax(0,1fr)] @[720px]:grid-rows-[minmax(0,1fr)] @[720px]:overflow-hidden">
        {/* Keep the controls reachable even when an expanded dock leaves little height. */}
        <div className="flex min-h-0 flex-col overflow-y-auto border-b border-border bg-surface @[720px]:border-r @[720px]:border-b-0">
          <div className="flex shrink-0 flex-wrap items-center gap-2 border-b border-border px-3 py-2">
            {ticketId ? (
              <span
                className="inline-flex h-8 max-w-[200px] items-center gap-1.5 rounded-control border border-border bg-card px-2.5 font-mono text-code text-foreground"
                title={activeBranch ?? 'Detached HEAD'}
              >
                <GitBranch aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                <span className="truncate">{activeBranch ?? `detached ${status.headSha?.slice(0, 7) ?? ''}`}</span>
              </span>
            ) : (
              <BranchMenu projectId={projectId} git={git} compact />
            )}

            <div role="radiogroup" aria-label="Diff mode" className="inline-flex items-center rounded-pill border border-border bg-card p-0.5">
              {(['current', 'base'] as const).map((m) => (
                <button
                  key={m}
                  type="button"
                  role="radio"
                  aria-checked={mode === m}
                  onClick={() => setMode(m)}
                  className={`h-7 cursor-pointer rounded-control border px-2.5 text-meta transition-colors duration-150 ease-out ${
                    mode === m
                      ? 'border-border bg-muted font-semibold text-foreground'
                      : 'border-transparent text-muted-foreground hover:text-foreground'
                  }`}
                >
                  {m === 'current' ? 'Working tree' : 'Branch vs base'}
                </button>
              ))}
            </div>

            {running && (
              <Chip tone="warning" icon={Loader2} spin className="text-meta">
                Step running
              </Chip>
            )}

            <Button
              variant="icon"
              onClick={refresh}
              aria-label="Refresh changes"
              title="Refresh changes"
              className="ml-auto size-8"
            >
              <RefreshCw aria-hidden="true" className="size-3.5" />
            </Button>

            {mode === 'base' && (
              <div className="w-full pt-0.5">
                <BaseBranchCombobox
                  id="diff-base"
                  label="Base"
                  compact
                  value={baseInput}
                  recommendedBase={branches?.defaultBase ?? summary?.baseRef ?? null}
                  branches={branches}
                  fetching={fetchingBranches}
                  placeholder={summary?.baseRef ?? 'main'}
                  onChange={setBaseInput}
                  onCommit={commitBaseRef}
                  onFetch={handleFetchBranches}
                />
              </div>
            )}
          </div>

          <div
            ref={fileListRef}
            tabIndex={0}
            className="min-h-24 flex-1 overflow-y-auto outline-none focus-visible:ring-1 focus-visible:ring-inset focus-visible:ring-ring"
          >
            {mode === 'current' ? (
              status.files.length === 0 ? (
                <p className="flex items-center gap-2 p-3 text-ui text-muted-foreground">
                  <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
                  <span>Working tree is clean.</span>
                </p>
              ) : (
                <GitFileList
                  rootPath={rootPath}
                  files={listedFiles}
                  branchFiles={null}
                  baseRef={null}
                  activePath={openFile}
                  ownArrowKeys={false}
                  stageBlocked={stageBlocked}
                  onStage={(files, stage) => void (stage ? stagePaths(files) : unstagePaths(files))}
                  undoBlocked={busy !== null ? 'Wait for the current operation.' : null}
                  onUndo={(request) => void askUndo(request)}
                  onOpen={setSelectedFile}
                />
              )
            ) : (
              <BaseList summary={summary} selectedFile={openFile} onOpen={setSelectedFile} />
            )}
          </div>

          {/* Commit & Delivery footer */}
          <div className="mt-auto flex shrink-0 flex-col gap-2 border-t border-border bg-surface p-3">
            {failure && (
              <CalmError
                message={failure.message}
                detail={failure.detail}
                actionLabel={failure.retry ? 'Retry' : undefined}
                actionIcon={RotateCw}
                actionDisabled={busy !== null}
                onAction={failure.retry}
              />
            )}

            {notice && (
              <p role="status" className="flex items-center gap-1.5 text-ui text-success">
                <CheckCircle2 aria-hidden="true" className="size-4 shrink-0" />
                <span>{notice}</span>
              </p>
            )}

            {preview ? (
              <PushConfirm
                preview={preview}
                reviewed={secretsReviewed}
                onReviewed={setSecretsReviewed}
                busy={Boolean(running) || busy === 'push'}
                onCancel={() => setPreview(null)}
                onConfirm={() => void confirmPush()}
              />
            ) : (
              <>
                <div className="flex items-center gap-2">
                  <Button
                    variant="secondary"
                    onClick={() => void generateMessage()}
                    disabled={Boolean(running) || busy !== null || !hasFiles}
                    className="h-8 px-3 text-meta"
                  >
                    {busy === 'generate' ? (
                      <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <Sparkles aria-hidden="true" className="size-3.5" />
                    )}
                    <span>Generate commit message</span>
                  </Button>
                </div>

                <label htmlFor="commit-message" className="sr-only">
                  Commit message
                </label>
                <textarea
                  id="commit-message"
                  value={message}
                  onChange={(e) => setMessage(e.target.value)}
                  onKeyDown={onMessageKey}
                  rows={3}
                  placeholder={`Commit message (${shortcut('Ctrl+Enter')} to commit)`}
                  className="resize-none rounded-input border border-input bg-card px-2.5 py-2 font-mono text-code text-foreground placeholder:text-muted-foreground"
                />

                <div className="flex flex-wrap items-center gap-2">
                  <Button
                    variant="primary"
                    onClick={() => void commit()}
                    disabled={Boolean(running) || busy !== null || stagedCount === 0 || !message.trim()}
                    className="h-8 px-3 text-meta"
                  >
                    {busy === 'commit' ? (
                      <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <GitCommitHorizontal aria-hidden="true" className="size-3.5" />
                    )}
                    <span>
                      Commit {stagedCount} file{stagedCount === 1 ? '' : 's'}
                    </span>
                  </Button>

                  <Button
                    variant="secondary"
                    onClick={() => void startPush()}
                    disabled={busy !== null || !canPush}
                    title={
                      !hasRemote
                        ? 'No remote configured for this repository'
                        : status.upstream
                          ? `Push to ${status.upstream}`
                          : 'Publish branch'
                    }
                    className="h-8 px-3 text-meta"
                  >
                    {busy === 'preview' ? (
                      <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                    ) : (
                      <Upload aria-hidden="true" className="size-3.5" />
                    )}
                    <span>{pushLabel}</span>
                  </Button>

                  <Button
                    variant="secondary"
                    onClick={() => setMergeOpen(true)}
                    disabled={Boolean(running) || busy !== null || !activeBranch}
                    className="ml-auto h-8 px-3 text-meta"
                  >
                    <GitMerge aria-hidden="true" className="size-3.5" />
                    <span>Merge into current…</span>
                  </Button>
                </div>

                {ticketId && (
                  <div className="flex flex-col gap-1.5 border-t border-border/70 pt-2">
                    <div className="flex items-center gap-2">
                      <Button
                        variant="ghost"
                        onClick={() => void copyPrDescription()}
                        disabled={loadingPr}
                        className="h-8 px-2.5 text-meta"
                      >
                        {loadingPr ? (
                          <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                        ) : (
                          <ClipboardCopy aria-hidden="true" className="size-3.5" />
                        )}
                        <span>Copy PR description</span>
                      </Button>
                    </div>
                    <Disclosure
                      title="Preview PR description"
                      open={prPreviewOpen}
                      onOpenChange={handlePrPreviewToggle}
                    >
                      {loadingPr ? (
                        <p className="text-meta text-muted-foreground">Loading PR description…</p>
                      ) : prDescription ? (
                        <pre className="max-h-56 overflow-auto whitespace-pre-wrap rounded-card bg-muted p-2.5 font-mono text-code text-foreground">
                          {prDescription}
                        </pre>
                      ) : (
                        <p className="text-meta text-muted-foreground">No PR description available yet.</p>
                      )}
                    </Disclosure>
                  </div>
                )}

                {noRemoteBlocked && (
                  <p className="flex flex-wrap items-center gap-1.5 text-meta text-muted-foreground">
                    <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
                    <span>
                      <InlineCodeText text="No remote configured. Add one with `git remote add origin <url>`." />
                    </span>
                  </p>
                )}
              </>
            )}
          </div>
        </div>

        {/* Right column: unified diff viewer with explicit unselected / loading / error / ready states */}
        <div className="flex min-h-0 flex-1 flex-col overflow-hidden bg-card">
          {effectiveDiffState.status === 'idle' ? (
            <p className="p-4 text-ui text-muted-foreground">Select a file to see its diff.</p>
          ) : effectiveDiffState.status === 'loading' ? (
            <div className="flex flex-wrap items-center gap-3 p-4 text-ui text-muted-foreground">
              <span className="inline-flex items-center gap-2">
                <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                <span>{isDiffSlow ? 'Still reading the diff…' : 'Loading diff…'}</span>
              </span>
              {isDiffSlow && (
                <Button variant="secondary" onClick={cancelDiff} className="h-7 px-2.5 text-meta">
                  Cancel
                </Button>
              )}
            </div>
          ) : effectiveDiffState.status === 'error' ? (
            <div className="p-4">
              <CalmError
                message={effectiveDiffState.message}
                detail={effectiveDiffState.detail}
                actionLabel="Retry"
                actionIcon={RotateCw}
                onAction={retryDiff}
              />
            </div>
          ) : (
            <DiffView
              key={effectiveDiffState.diff.path}
              diff={effectiveDiffState.diff}
              onLoadAnyway={handleLoadAnyway}
              loadingAnyway={loadingAnyway}
              actions={
                openChange.length > 0 &&
                openFile !== null &&
                !openChange.some((f) => f.isNestedRepository || f.kind === 'conflicted') && (
                  <Button
                    variant="ghost"
                    aria-label={`Undo all changes in ${openFile}`}
                    title="Back to the last commit"
                    onClick={() => {
                      const created = openChange.some((f) => f.kind === 'untracked' || f.indexStatus === 'A')
                      void askUndo({ tracked: created ? [] : [openFile], created: created ? [openFile] : [], includeStaged: true })
                    }}
                    className="h-6 gap-1 px-1.5 text-meta"
                  >
                    <Undo2 aria-hidden="true" className="size-3.5" />
                    Undo
                  </Button>
                )
              }
            />
          )}
        </div>
      </div>

      {undo && (
        <UndoDialog
          projectId={projectId}
          checkout={undo.checkout}
          request={undo.request}
          onClose={() => {
            setUndo(null)
            refresh()
          }}
        />
      )}

      <MergeBranchDialog
        open={mergeOpen}
        projectId={projectId}
        ticketId={ticketId}
        currentBranch={activeBranch}
        hasUncommittedChanges={status.hasTrackedChanges}
        onCancel={() => setMergeOpen(false)}
        onMerged={handleMerged}
      />
    </div>
  )
}

function BaseList({ summary, selectedFile, onOpen }: { summary: DiffSummary | null; selectedFile: string | null; onOpen: (p: string) => void }) {
  if (!summary) {
    return <p className="p-3 text-ui text-muted-foreground">Computing diff…</p>
  }

  if (summary.files.length === 0 && summary.untracked.length === 0) {
    return <p className="p-3 text-ui text-muted-foreground">No differences from {summary.baseRef}.</p>
  }

  return (
    <div className="py-1">
      <p className="px-3 py-1 text-meta text-muted-foreground">
        vs <code className="font-mono text-code text-foreground">{summary.baseRef}</code>
        {summary.mergeBase && <span className="font-mono text-code"> ({summary.mergeBase.slice(0, 7)})</span>}
      </p>
      <ul>
        {summary.files.map((f) => {
          const isSelected = selectedFile === f.path
          return (
            <li key={f.path} className={`transition-colors duration-150 ease-out hover:bg-muted/60 ${isSelected ? 'bg-muted' : ''}`}>
              <button
                type="button"
                data-file-path={f.path}
                onClick={() => onOpen(f.path)}
                aria-current={isSelected ? 'true' : undefined}
                className="flex w-full cursor-pointer items-center gap-2 px-3 py-1 text-left"
              >
                <span className={`w-4 shrink-0 font-mono text-code font-medium ${statusLetterTone('unstaged', f.status)}`}>{f.status}</span>
                <span className={`min-w-0 flex-1 truncate font-mono text-code ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}>
                  {f.path}
                </span>
                {f.binary ? (
                  <span className="text-meta text-muted-foreground">binary</span>
                ) : (
                  <span className="shrink-0 font-mono text-code tabular-nums">
                    <span className="text-success">+{f.additions}</span> <span className="text-danger">−{f.deletions}</span>
                  </span>
                )}
              </button>
            </li>
          )
        })}
        {summary.untracked.map((p) => {
          const isSelected = selectedFile === p
          return (
            <li key={`u:${p}`} className={`transition-colors duration-150 ease-out hover:bg-muted/60 ${isSelected ? 'bg-muted' : ''}`}>
              <button
                type="button"
                data-file-path={p}
                onClick={() => onOpen(p)}
                aria-current={isSelected ? 'true' : undefined}
                className="flex w-full cursor-pointer items-center gap-2 px-3 py-1 text-left"
              >
                <span className="w-4 shrink-0 font-mono text-code font-medium text-running">U</span>
                <span className={`min-w-0 flex-1 truncate font-mono text-code ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}>
                  {p}
                </span>
                <span className="text-meta text-muted-foreground">untracked</span>
              </button>
            </li>
          )
        })}
      </ul>
    </div>
  )
}

function PushConfirm(props: {
  preview: PublishPreview
  reviewed: boolean
  busy: boolean
  onReviewed: (v: boolean) => void
  onCancel: () => void
  onConfirm: () => void
}) {
  const { preview, reviewed, busy, onReviewed, onCancel, onConfirm } = props
  const hasSecretAlert = preview.secretWarnings.length > 0 || Boolean(preview.secretScanFailed)
  const blocked = hasSecretAlert && !reviewed

  return (
    <div role="alertdialog" aria-labelledby="push-title" className="flex flex-col gap-2.5 rounded-[16px] border border-border bg-card p-3.5 shadow-card">
      <h3 id="push-title" className="flex items-center gap-2 text-ui font-semibold text-foreground">
        <ArrowUp aria-hidden="true" className="size-4 text-primary" />
        <span>
          {preview.hasUpstream ? 'Push' : 'Publish branch'} — {preview.commitsToPush} commit{preview.commitsToPush === 1 ? '' : 's'}
        </span>
      </h3>
      <code className="rounded-input bg-muted px-2.5 py-1.5 font-mono text-code text-foreground">{preview.command}</code>
      <p className="text-meta text-muted-foreground">Never forced. If the remote has new commits, the push is rejected.</p>
      {hasSecretAlert && (
        <div className="flex flex-col gap-1.5 rounded-card border border-warning/40 bg-warning/10 p-2.5 text-ui text-foreground">
          <p className="flex items-center gap-1.5 font-semibold text-foreground">
            <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
            <span>{preview.secretScanFailed ? 'Could not verify outgoing commits for secrets' : 'Possible secrets in outgoing commits'}</span>
          </p>
          {preview.secretWarnings.length > 0 && (
            <ul className="list-disc pl-5 font-mono text-code text-foreground">
              {preview.secretWarnings.map((w) => (
                <li key={w}>{w}</li>
              ))}
            </ul>
          )}
          <label className="flex cursor-pointer items-center gap-2 text-ui text-foreground">
            <input type="checkbox" checked={reviewed} onChange={(e) => onReviewed(e.target.checked)} />
            <span>I reviewed these and they are not real secrets</span>
          </label>
        </div>
      )}
      <div className="flex justify-end gap-2">
        <Button variant="secondary" onClick={onCancel}>
          Cancel
        </Button>
        <Button variant="primary" onClick={onConfirm} disabled={busy || blocked}>
          {busy && <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />}
          <span>{preview.hasUpstream ? 'Push' : 'Publish'}</span>
        </Button>
      </div>
    </div>
  )
}
