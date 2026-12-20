import { useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import {
  AlertTriangle,
  ArrowUp,
  CheckCircle2,
  ChevronDown,
  ChevronRight,
  Folder,
  GitBranch,
  GitCommitHorizontal,
  GitMerge,
  Loader2,
  RefreshCw,
  RotateCw,
  Sparkles,
  Upload,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { Chip } from '../../components/Chip'
import { InlineCodeText } from '../../components/InlineCodeText'
import { ApiError } from '../../lib/api'
import {
  changedPaths,
  gitBranches,
  gitCommitStaged,
  gitDiff,
  gitFetch,
  gitFileDiff,
  gitGenerateCommitMessage,
  gitPublishPreview,
  gitPush,
  gitStage,
  gitUnstage,
  type BranchList,
  type DiffMode,
  type DiffSummary,
  type FileChange,
  type FileDiff,
  type MergeResult,
  type PublishPreview,
} from '../../lib/git'
import { useGitChanged, useRealtime, type Realtime } from '../../lib/realtime'
import { commitDelivery, pushDelivery } from '../../lib/workflow'
import { CalmError } from '../../components/CalmError'
import { BaseBranchCombobox } from './BaseBranchCombobox'
import { BranchMenu } from './BranchMenu'
import { DiffView } from './DiffView'
import { MergeBranchDialog } from './MergeBranchDialog'
import { buildUntrackedTree, type UntrackedTreeNode } from './untrackedTree'
import { useGitStatus, type GitStatusState } from './useGitStatus'

interface Props {
  projectId: string
  ticketId?: string
  branch?: string
  running?: boolean
  git: GitStatusState
  realtime?: Realtime | null
}

interface Failure {
  message: string
  detail?: string | null
  retry?: () => void
}

type DiffRequestState =
  | { key: null; status: 'idle' }
  | { key: string; status: 'loading' }
  | { key: string; status: 'ready'; diff: FileDiff }
  | { key: string; status: 'error'; message: string; detail?: string | null }

const IDLE_DIFF_STATE: DiffRequestState = { key: null, status: 'idle' }
const DIFF_SLOW_THRESHOLD_MS = 10_000
const NESTED_REPO_STAGE_TOOLTIP = 'Cannot stage a nested Git repository from this workspace.'

function normalizeRepoPathKey(path: string): string {
  return path.replace(/\\/g, '/').replace(/\/+$/, '')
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

function statusLetterTone(kind: FileChange['kind'], letter: string): string {
  if (kind === 'conflicted' || letter === 'D') {
    return 'text-danger'
  }

  if (kind === 'untracked') {
    return 'text-running'
  }

  if (letter === 'A') {
    return 'text-success'
  }

  if (letter === 'M' || letter === 'R') {
    return 'text-warning'
  }

  return 'text-muted-foreground'
}

function toFailure(e: unknown, fallback: string, retry?: () => void): Failure {
  if (e instanceof ApiError) {
    return { message: e.message, detail: e.detail, retry }
  }

  return { message: fallback, retry }
}

export const BASE_REF_DEBOUNCE_MS = 400

function flattenVisibleUntracked(nodes: readonly UntrackedTreeNode[], collapsedFolders: ReadonlySet<string>): string[] {
  const out: string[] = []

  for (const node of nodes) {
    if (node.kind === 'folder') {
      if (!collapsedFolders.has(node.path)) {
        out.push(...flattenVisibleUntracked(node.children, collapsedFolders))
      }

      continue
    }

    out.push(node.path)
  }

  return out
}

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

/**
 * Changes view (D26):
 * - Left column (360px): branch switcher pill, Working tree / Branch vs base toggle,
 *   Staged changes / Changes / Untracked (expandable folder tree) with stage/unstage checkboxes,
 *   and Commit & Delivery footer (Generate commit message, monospace textarea, Commit N files, Push ↑n, Merge into current…).
 * - Right column: unified diff viewer (with Unified / Split toggle).
 */
export function ChangesPanel({ projectId, git, ticketId, branch, running, realtime }: Props) {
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
  const [diffState, setDiffState] = useState<DiffRequestState>(IDLE_DIFF_STATE)
  const [slowDiffKey, setSlowDiffKey] = useState<string | null>(null)
  const [diffRetryTick, setDiffRetryTick] = useState(0)
  const [discoveredNested, setDiscoveredNested] = useState<Set<string>>(() => new Set())
  const [forcedRequestKey, setForcedRequestKey] = useState<string | null>(null)
  const [loadingAnyway, setLoadingAnyway] = useState(false)
  const diffAbortRef = useRef<AbortController | null>(null)
  const [collapsedFolders, setCollapsedFolders] = useState<Set<string>>(new Set())
  const [message, setMessage] = useState('')
  const [busy, setBusy] = useState<'stage' | 'generate' | 'commit' | 'preview' | 'push' | null>(null)
  const [failure, setFailure] = useState<Failure | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [preview, setPreview] = useState<PublishPreview | null>(null)
  const [secretsReviewed, setSecretsReviewed] = useState(false)
  const [mergeOpen, setMergeOpen] = useState(false)
  const [retryTick, setRetryTick] = useState(0)
  const fileListRef = useRef<HTMLDivElement>(null)

  const paths = useMemo(() => (status ? changedPaths(status) : []), [status])
  const stagedFiles = useMemo(() => (status ? status.files.filter((f) => f.kind === 'staged') : []), [status])
  const unstagedFiles = useMemo(() => (status ? status.files.filter((f) => f.kind === 'unstaged') : []), [status])
  const untrackedFiles = useMemo(() => (status ? status.files.filter((f) => f.kind === 'untracked') : []), [status])
  const conflictedFiles = useMemo(() => (status ? status.files.filter((f) => f.kind === 'conflicted') : []), [status])
  const untrackedTree = useMemo(() => buildUntrackedTree(untrackedFiles), [untrackedFiles])
  const stagedCount = stagedFiles.length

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

    const seen = new Set<string>()
    const result: string[] = []
    const add = (p: string) => {
      if (!seen.has(p)) {
        seen.add(p)
        result.push(p)
      }
    }

    for (const f of conflictedFiles) {
      add(f.path)
    }

    for (const f of stagedFiles) {
      add(f.path)
    }

    for (const f of unstagedFiles) {
      add(f.path)
    }

    for (const p of flattenVisibleUntracked(untrackedTree, collapsedFolders)) {
      add(p)
    }

    return result
  }, [mode, basePaths, conflictedFiles, stagedFiles, unstagedFiles, untrackedTree, collapsedFolders])

  // Auto-select the first changed file on open (unless the user explicitly cancelled selection),
  // and drop a file that leaves the working-tree list after commit or revert.
  const allModePaths = mode === 'current' ? paths : basePaths
  const openFile =
    selectedFile === null
      ? null
      : selectedFile !== undefined && allModePaths.includes(selectedFile)
        ? selectedFile
        : (visibleFiles[0] ?? null)

  // File contents can change even when their Git status stays identical.
  const refreshOpenDiff = useCallback((paths: readonly string[] | null) => {
    if (!openFile) {
      return
    }

    const selectedPath = normalizeRepoPathKey(openFile).toLowerCase()
    if (paths === null || paths.some((path) => {
      const changedPath = normalizeRepoPathKey(path).toLowerCase()
      return selectedPath === changedPath || selectedPath.startsWith(`${changedPath}/`)
    })) {
      setDiffRetryTick((version) => version + 1)
    }
  }, [openFile])
  useGitChanged(activeRealtime, projectId, refreshOpenDiff, ticketId)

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

  const diffRequestKey = openFile ? `${projectId}|${ticketId ?? ''}|${mode}|${committedBaseRef}|${openFile}` : null
  const forceScopeKey = `${diffRequestKey ?? ''}|${version}|${retryTick}|${diffRetryTick}`
  const forceLoad = forcedRequestKey === forceScopeKey

  const effectiveDiffState: DiffRequestState = !diffRequestKey
    ? IDLE_DIFF_STATE
    : diffState.key === diffRequestKey
      ? diffState
      : { key: diffRequestKey, status: 'loading' }

  const isDiffSlow = effectiveDiffState.status === 'loading' && slowDiffKey === diffRequestKey

  // Diff of the open file; keyed by request identity, aborts on rapid file switch/cancel, and supports Load anyway (force=true).
  useEffect(() => {
    if (!openFile || !diffRequestKey) {
      diffAbortRef.current?.abort()
      diffAbortRef.current = null
      return undefined
    }

    let cancelled = false
    const controller = new AbortController()
    diffAbortRef.current = controller
    const requestKey = diffRequestKey

    const slowTimer = window.setTimeout(() => {
      if (!cancelled) {
        setSlowDiffKey(requestKey)
      }
    }, DIFF_SLOW_THRESHOLD_MS)

    gitFileDiff(projectId, mode, openFile, committedBaseRef || undefined, ticketId, {
      force: forceLoad,
      signal: controller.signal,
    })
      .then((d) => {
        if (cancelled || controller.signal.aborted) {
          return
        }

        window.clearTimeout(slowTimer)
        setSlowDiffKey((prev) => (prev === requestKey ? null : prev))
        setLoadingAnyway(false)
        setDiffState({ key: requestKey, status: 'ready', diff: d })

        if (d.kind === 'nestedRepository') {
          const normalized = normalizeRepoPathKey(openFile)
          setDiscoveredNested((prev) => {
            if (prev.has(normalized)) {
              return prev
            }

            const next = new Set(prev)
            next.add(normalized)
            return next
          })
        }
      })
      .catch((e: unknown) => {
        if (cancelled || controller.signal.aborted) {
          return
        }

        window.clearTimeout(slowTimer)
        setSlowDiffKey((prev) => (prev === requestKey ? null : prev))
        setLoadingAnyway(false)
        const err = toFailure(e, 'Could not read the file diff.')
        setDiffState({ key: requestKey, status: 'error', message: err.message, detail: err.detail })
      })

    return () => {
      cancelled = true
      window.clearTimeout(slowTimer)
      controller.abort()

      if (diffAbortRef.current === controller) {
        diffAbortRef.current = null
      }
    }
  }, [projectId, ticketId, mode, committedBaseRef, openFile, diffRequestKey, version, retryTick, diffRetryTick, forceLoad])

  const retryDiff = () => {
    if (!diffRequestKey) {
      return
    }

    setSlowDiffKey(null)
    setDiffState({ key: diffRequestKey, status: 'loading' })
    setDiffRetryTick((t) => t + 1)
  }

  const cancelDiff = () => {
    diffAbortRef.current?.abort()
    diffAbortRef.current = null
    setSlowDiffKey(null)
    setSelectedFile(null)
    setDiffState(IDLE_DIFF_STATE)
  }

  const handleLoadAnyway = useCallback(() => {
    if (!openFile) {
      return
    }

    setLoadingAnyway(true)
    setForcedRequestKey(forceScopeKey)
  }, [openFile, forceScopeKey])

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

  const toggleFolder = (folderPath: string) => {
    setCollapsedFolders((prev) => {
      const next = new Set(prev)

      if (next.has(folderPath)) {
        next.delete(folderPath)
      } else {
        next.add(folderPath)
      }

      return next
    })
  }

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
      <p className="flex items-center gap-2 p-4 text-[13px] text-muted-foreground">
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
                className="inline-flex h-8 max-w-[200px] items-center gap-1.5 rounded-pill border border-border bg-card px-2.5 font-mono text-[12.5px] text-foreground"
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
                  className={`h-7 cursor-pointer rounded-pill border px-2.5 text-[12px] transition-colors duration-150 ease-out ${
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
              <Chip tone="warning" icon={Loader2} spin className="text-[12px]">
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
            aria-label="Changed files"
            className="min-h-24 flex-1 overflow-y-auto outline-none focus-visible:ring-1 focus-visible:ring-inset focus-visible:ring-ring"
          >
            {mode === 'current' ? (
              <WorkingTreeGroups
                conflicted={conflictedFiles}
                staged={stagedFiles}
                unstaged={unstagedFiles}
                untrackedCount={untrackedFiles.length}
                untrackedTree={untrackedTree}
                collapsedFolders={collapsedFolders}
                selectedFile={openFile}
                discoveredNested={discoveredNested}
                disabled={Boolean(running) || busy !== null}
                onStage={(p) => void stagePaths([p])}
                onUnstage={(p) => void unstagePaths([p])}
                onToggleFolder={toggleFolder}
                onOpen={setSelectedFile}
              />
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
              <p role="status" className="flex items-center gap-1.5 text-[13px] text-success">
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
                    className="h-8 px-3 text-[12.5px]"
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
                  placeholder="Commit message (Ctrl+Enter to commit)"
                  className="resize-none rounded-input border border-input bg-card px-2.5 py-2 font-mono text-[12.5px] text-foreground placeholder:text-muted-foreground"
                />

                <div className="flex flex-wrap items-center gap-2">
                  <Button
                    variant="primary"
                    onClick={() => void commit()}
                    disabled={Boolean(running) || busy !== null || stagedCount === 0 || !message.trim()}
                    className="h-8 px-3 text-[12.5px]"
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
                    className="h-8 px-3 text-[12.5px]"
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
                    className="ml-auto h-8 px-3 text-[12.5px]"
                  >
                    <GitMerge aria-hidden="true" className="size-3.5" />
                    <span>Merge into current…</span>
                  </Button>
                </div>

                {noRemoteBlocked && (
                  <p className="flex flex-wrap items-center gap-1.5 text-[12px] text-muted-foreground">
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
            <p className="p-4 text-[13px] text-muted-foreground">Select a file to see its diff.</p>
          ) : effectiveDiffState.status === 'loading' ? (
            <div className="flex flex-wrap items-center gap-3 p-4 text-[13px] text-muted-foreground">
              <span className="inline-flex items-center gap-2">
                <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                <span>{isDiffSlow ? 'Still reading the diff…' : 'Loading diff…'}</span>
              </span>
              {isDiffSlow && (
                <Button variant="secondary" onClick={cancelDiff} className="h-7 px-2.5 text-[12px]">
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
            <DiffView diff={effectiveDiffState.diff} onLoadAnyway={handleLoadAnyway} loadingAnyway={loadingAnyway} />
          )}
        </div>
      </div>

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

function WorkingTreeGroups(props: {
  conflicted: FileChange[]
  staged: FileChange[]
  unstaged: FileChange[]
  untrackedCount: number
  untrackedTree: UntrackedTreeNode[]
  collapsedFolders: Set<string>
  selectedFile: string | null
  discoveredNested: ReadonlySet<string>
  disabled: boolean
  onStage: (path: string) => void
  onUnstage: (path: string) => void
  onToggleFolder: (folderPath: string) => void
  onOpen: (path: string) => void
}) {
  const {
    conflicted,
    staged,
    unstaged,
    untrackedCount,
    untrackedTree,
    collapsedFolders,
    selectedFile,
    discoveredNested,
    disabled,
    onStage,
    onUnstage,
    onToggleFolder,
    onOpen,
  } = props

  if (conflicted.length === 0 && staged.length === 0 && unstaged.length === 0 && untrackedCount === 0) {
    return (
      <p className="flex items-center gap-2 p-3 text-[13px] text-muted-foreground">
        <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
        <span>Working tree is clean.</span>
      </p>
    )
  }

  return (
    <div className="flex flex-col gap-1 py-1">
      {conflicted.length > 0 && (
        <section aria-label="Conflicts" className="px-3 py-1">
          <h3 className="flex items-center justify-between py-1 text-[13px] font-semibold text-danger">
            <span>Conflicts</span>
            <span className="font-mono text-[12px]">{conflicted.length}</span>
          </h3>
          <ul>
            {conflicted.map((f) => {
              const isSelected = selectedFile === f.path
              return (
                <li
                  key={`conflicted:${f.path}`}
                  className={`flex items-center gap-2 rounded-[8px] px-1 transition-colors duration-150 ease-out hover:bg-muted/60 ${
                    isSelected ? 'bg-muted' : ''
                  }`}
                >
                  <button
                    type="button"
                    data-file-path={f.path}
                    onClick={() => onOpen(f.path)}
                    aria-current={isSelected ? 'true' : undefined}
                    className="flex min-w-0 flex-1 cursor-pointer items-center gap-2 py-1 text-left"
                  >
                    <span className="w-4 shrink-0 font-mono text-[12.5px] font-semibold text-danger">U</span>
                    <span className="truncate font-mono text-[12.5px] text-foreground" title={f.path}>
                      {f.path}
                    </span>
                  </button>
                </li>
              )
            })}
          </ul>
        </section>
      )}

      {staged.length > 0 && (
        <section aria-label="Staged changes" className="px-3 py-1">
          <h3 className="flex items-center justify-between py-1 text-[13px] font-semibold text-muted-foreground">
            <span>Staged changes</span>
            <span className="font-mono text-[12px]">{staged.length}</span>
          </h3>
          <ul>
            {staged.map((f) => {
              const letter = f.indexStatus
              const isSelected = selectedFile === f.path
              return (
                <li
                  key={`staged:${f.path}`}
                  className={`flex items-center gap-2 rounded-[8px] px-1 transition-colors duration-150 ease-out hover:bg-muted/60 ${
                    isSelected ? 'bg-muted' : ''
                  }`}
                >
                  <input
                    type="checkbox"
                    checked
                    disabled={disabled}
                    aria-label={`Unstage ${f.path}`}
                    onChange={() => onUnstage(f.path)}
                  />
                  <button
                    type="button"
                    data-file-path={f.path}
                    onClick={() => onOpen(f.path)}
                    aria-current={isSelected ? 'true' : undefined}
                    className="flex min-w-0 flex-1 cursor-pointer items-center gap-2 py-1 text-left"
                  >
                    <span className={`w-4 shrink-0 font-mono text-[12.5px] font-semibold ${statusLetterTone('staged', letter)}`}>{letter}</span>
                    <span
                      className={`truncate font-mono text-[12.5px] ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}
                      title={f.originalPath ? `${f.originalPath} → ${f.path}` : f.path}
                    >
                      {f.path}
                    </span>
                  </button>
                </li>
              )
            })}
          </ul>
        </section>
      )}

      {unstaged.length > 0 && (
        <section aria-label="Changes" className="px-3 py-1">
          <h3 className="flex items-center justify-between py-1 text-[13px] font-semibold text-muted-foreground">
            <span>Changes</span>
            <span className="font-mono text-[12px]">{unstaged.length}</span>
          </h3>
          <ul>
            {unstaged.map((f) => {
              const letter = f.worktreeStatus
              const isSelected = selectedFile === f.path
              const isNestedRepo = isNestedRepositoryEntry(f, discoveredNested)
              return (
                <li
                  key={`unstaged:${f.path}`}
                  className={`flex items-center gap-2 rounded-[8px] px-1 transition-colors duration-150 ease-out hover:bg-muted/60 ${
                    isSelected ? 'bg-muted' : ''
                  }`}
                >
                  <span title={isNestedRepo ? NESTED_REPO_STAGE_TOOLTIP : undefined} className="inline-flex items-center">
                    <input
                      type="checkbox"
                      checked={false}
                      disabled={disabled || isNestedRepo}
                      title={isNestedRepo ? NESTED_REPO_STAGE_TOOLTIP : undefined}
                      aria-label={`Stage ${f.path}`}
                      onChange={() => onStage(f.path)}
                    />
                  </span>
                  <button
                    type="button"
                    data-file-path={f.path}
                    onClick={() => onOpen(f.path)}
                    aria-current={isSelected ? 'true' : undefined}
                    className="flex min-w-0 flex-1 cursor-pointer items-center gap-2 py-1 text-left"
                  >
                    <span className={`w-4 shrink-0 font-mono text-[12.5px] font-semibold ${statusLetterTone('unstaged', letter)}`}>{letter}</span>
                    <span
                      className={`truncate font-mono text-[12.5px] ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}
                      title={f.originalPath ? `${f.originalPath} → ${f.path}` : f.path}
                    >
                      {f.path}
                    </span>
                  </button>
                </li>
              )
            })}
          </ul>
        </section>
      )}

      {untrackedCount > 0 && (
        <section aria-label="Untracked" className="px-3 py-1">
          <h3 className="flex items-center justify-between py-1 text-[13px] font-semibold text-muted-foreground">
            <span>Untracked</span>
            <span className="font-mono text-[12px]">{untrackedCount}</span>
          </h3>
          <UntrackedNodeList
            nodes={untrackedTree}
            depth={0}
            collapsedFolders={collapsedFolders}
            selectedFile={selectedFile}
            discoveredNested={discoveredNested}
            disabled={disabled}
            onStage={onStage}
            onToggleFolder={onToggleFolder}
            onOpen={onOpen}
          />
        </section>
      )}
    </div>
  )
}

function UntrackedNodeList(props: {
  nodes: readonly UntrackedTreeNode[]
  depth: number
  collapsedFolders: Set<string>
  selectedFile: string | null
  discoveredNested: ReadonlySet<string>
  disabled: boolean
  onStage: (path: string) => void
  onToggleFolder: (folderPath: string) => void
  onOpen: (path: string) => void
}) {
  const { nodes, depth, collapsedFolders, selectedFile, discoveredNested, disabled, onStage, onToggleFolder, onOpen } = props

  return (
    <ul className={depth > 0 ? 'pl-5' : undefined}>
      {nodes.map((node) => {
        if (node.kind === 'folder') {
          const expanded = !collapsedFolders.has(node.path)
          return (
            <li key={`folder:${node.path}`}>
              <div className="flex items-center gap-2 rounded-[8px] px-1 transition-colors duration-150 ease-out hover:bg-muted/60">
                <input
                  type="checkbox"
                  checked={false}
                  disabled={disabled}
                  aria-label={`Stage folder ${node.path}/`}
                  onChange={() => onStage(node.path)}
                />
                <button
                  type="button"
                  aria-expanded={expanded}
                  aria-label={`Toggle folder ${node.path}/`}
                  onClick={() => onToggleFolder(node.path)}
                  className="flex min-w-0 flex-1 cursor-pointer items-center gap-1.5 py-1 text-left"
                >
                  <span className="w-4 shrink-0 font-mono text-[12.5px] font-semibold text-running">U</span>
                  <Folder aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
                  <span className="min-w-0 truncate font-mono text-[12.5px] text-foreground" title={`${node.path}/ (${node.fileCount} files)`}>
                    {node.name}/
                  </span>
                  {expanded ? (
                    <ChevronDown aria-hidden="true" className="ml-auto size-3.5 shrink-0 text-muted-foreground" />
                  ) : (
                    <ChevronRight aria-hidden="true" className="ml-auto size-3.5 shrink-0 text-muted-foreground" />
                  )}
                </button>
              </div>
              {expanded && (
                <UntrackedNodeList
                  nodes={node.children}
                  depth={depth + 1}
                  collapsedFolders={collapsedFolders}
                  selectedFile={selectedFile}
                  discoveredNested={discoveredNested}
                  disabled={disabled}
                  onStage={onStage}
                  onToggleFolder={onToggleFolder}
                  onOpen={onOpen}
                />
              )}
            </li>
          )
        }

        const isSelected = selectedFile === node.path
        const isNestedRepo = isNestedRepositoryEntry(node.file, discoveredNested)
        return (
          <li
            key={`untracked:${node.path}`}
            className={`flex items-center gap-2 rounded-[8px] px-1 transition-colors duration-150 ease-out hover:bg-muted/60 ${
              isSelected ? 'bg-muted' : ''
            }`}
          >
            <span title={isNestedRepo ? NESTED_REPO_STAGE_TOOLTIP : undefined} className="inline-flex items-center">
              <input
                type="checkbox"
                checked={false}
                disabled={disabled || isNestedRepo}
                title={isNestedRepo ? NESTED_REPO_STAGE_TOOLTIP : undefined}
                aria-label={`Stage ${node.path}`}
                onChange={() => onStage(node.path)}
              />
            </span>
            <button
              type="button"
              data-file-path={node.path}
              onClick={() => onOpen(node.path)}
              aria-current={isSelected ? 'true' : undefined}
              className="flex min-w-0 flex-1 cursor-pointer items-center gap-2 py-1 text-left"
            >
              <span className="w-4 shrink-0 font-mono text-[12.5px] font-semibold text-running">U</span>
              <span
                className={`truncate font-mono text-[12.5px] ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}
                title={node.path}
              >
                {node.name}
              </span>
            </button>
          </li>
        )
      })}
    </ul>
  )
}

function BaseList({ summary, selectedFile, onOpen }: { summary: DiffSummary | null; selectedFile: string | null; onOpen: (p: string) => void }) {
  if (!summary) {
    return <p className="p-3 text-[13px] text-muted-foreground">Computing diff…</p>
  }

  if (summary.files.length === 0 && summary.untracked.length === 0) {
    return <p className="p-3 text-[13px] text-muted-foreground">No differences from {summary.baseRef}.</p>
  }

  return (
    <div className="py-1">
      <p className="px-3 py-1 text-[12px] text-muted-foreground">
        vs <code className="font-mono text-[12.5px] text-foreground">{summary.baseRef}</code>
        {summary.mergeBase && <span className="font-mono text-[12.5px]"> ({summary.mergeBase.slice(0, 7)})</span>}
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
                <span className={`w-4 shrink-0 font-mono text-[12.5px] font-medium ${statusLetterTone('unstaged', f.status)}`}>{f.status}</span>
                <span className={`min-w-0 flex-1 truncate font-mono text-[12.5px] ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}>
                  {f.path}
                </span>
                {f.binary ? (
                  <span className="text-[12px] text-muted-foreground">binary</span>
                ) : (
                  <span className="shrink-0 font-mono text-[12.5px] tabular-nums">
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
                <span className="w-4 shrink-0 font-mono text-[12.5px] font-medium text-running">U</span>
                <span className={`min-w-0 flex-1 truncate font-mono text-[12.5px] ${isSelected ? 'font-medium text-foreground' : 'text-foreground'}`}>
                  {p}
                </span>
                <span className="text-[12px] text-muted-foreground">untracked</span>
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
      <h3 id="push-title" className="flex items-center gap-2 text-[14px] font-semibold text-foreground">
        <ArrowUp aria-hidden="true" className="size-4 text-primary" />
        <span>
          {preview.hasUpstream ? 'Push' : 'Publish branch'} — {preview.commitsToPush} commit{preview.commitsToPush === 1 ? '' : 's'}
        </span>
      </h3>
      <code className="rounded-input bg-muted px-2.5 py-1.5 font-mono text-[12.5px] text-foreground">{preview.command}</code>
      <p className="text-[12px] text-muted-foreground">Never forced. If the remote has new commits, the push is rejected.</p>
      {hasSecretAlert && (
        <div className="flex flex-col gap-1.5 rounded-card border border-warning/40 bg-warning/10 p-2.5 text-[13px] text-foreground">
          <p className="flex items-center gap-1.5 font-semibold text-foreground">
            <AlertTriangle aria-hidden="true" className="size-4 shrink-0 text-warning" />
            <span>{preview.secretScanFailed ? 'Could not verify outgoing commits for secrets' : 'Possible secrets in outgoing commits'}</span>
          </p>
          {preview.secretWarnings.length > 0 && (
            <ul className="list-disc pl-5 font-mono text-[12.5px] text-foreground">
              {preview.secretWarnings.map((w) => (
                <li key={w}>{w}</li>
              ))}
            </ul>
          )}
          <label className="flex cursor-pointer items-center gap-2 text-[13px] text-foreground">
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
