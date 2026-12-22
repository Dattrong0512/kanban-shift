import { lazy, memo, Suspense, useCallback, useEffect, useMemo, useRef, useState, type KeyboardEvent } from 'react'
import {
  AlertTriangle,
  ArrowDown,
  ArrowUp,
  Check,
  CheckCircle2,
  ClipboardCopy,
  Copy,
  GitBranch,
  GitCommitHorizontal,
  GitMerge,
  Loader2,
  RefreshCw,
  Sparkles,
  Trash2,
  Undo2,
  Upload,
  X,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import type { Realtime } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { refreshWorkflowCards, useWorkflowCard } from '../board/useWorkflowCards'
import { hasActiveTicketDiffStore, loadTicketChanges } from '../git/diffStore'
import {
  changedPaths,
  gitBranches,
  gitCleanupWorkspace,
  gitGenerateCommitMessage,
  gitListCommits,
  gitPublishPreview,
  gitRevertCommit,
  gitStage,
  gitSyncBranch,
  type BranchList,
  type CommitInfo,
  type MergeResult,
  type PublishPreview,
} from '../git/gitApi'
import { useGitStatus } from '../git/useGitStatus'
import { commitDelivery, getDelivery, pushDelivery } from '../workflow/workflowApi'

const LazyMergeBranchDialog = lazy(() =>
  import('../git/MergeBranchDialog').then((m) => ({ default: m.MergeBranchDialog })),
)

type BusyAction = 'generate' | 'commit' | 'preview' | 'push' | 'pr' | 'sync' | 'commits' | 'revert' | 'cleanup' | null

export interface RightSidebarGitCardProps {
  projectId: string
  projectName?: string | null
  ticketId: string
  realtime: Realtime | null
  baseBranch?: string | null
}

/**
 * Zone 4 `Git` accordion body (`vibe-kanban` aesthetic):
 * 1. Crisp white Repo card (repo name, read-only base branch metadata, ↑ahead / ↓behind, Commit / Push / Merge / Copy PR / Sync / Revert actions).
 * 2. Crisp white Working Branch card (branch name, copy button, and explicit worktree/branch cleanup confirmation).
 */
export const RightSidebarGitCard = memo(function RightSidebarGitCard({
  projectId,
  projectName = null,
  ticketId,
  realtime,
  baseBranch: baseBranchProp = null,
}: RightSidebarGitCardProps) {
  const workflow = useWorkflowCard(projectId, ticketId)
  const hasWorkspace = Boolean(workflow && workflow.column !== 'backlog' && workflow.branch)
  const git = useGitStatus(hasWorkspace ? projectId : null, realtime, hasWorkspace ? ticketId : undefined)
  const { status, refresh, setStatus } = git

  const [branches, setBranches] = useState<BranchList | null>(null)
  const [commitMessage, setCommitMessage] = useState('')
  const [busy, setBusy] = useState<BusyAction>(null)
  const [preview, setPreview] = useState<PublishPreview | null>(null)
  const [secretsReviewed, setSecretsReviewed] = useState(false)
  const [mergeOpen, setMergeOpen] = useState(false)
  const [syncOpen, setSyncOpen] = useState(false)
  const [syncStrategy, setSyncStrategy] = useState<'merge' | 'rebase'>('merge')
  const [commitsOpen, setCommitsOpen] = useState(false)
  const [commits, setCommits] = useState<CommitInfo[] | null>(null)
  const [confirmRevertSha, setConfirmRevertSha] = useState<string | null>(null)
  const [cleanupConfirmOpen, setCleanupConfirmOpen] = useState(false)
  const [copiedBranch, setCopiedBranch] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const copyTimerRef = useRef<number | null>(null)
  const commitsAbortRef = useRef<AbortController | null>(null)

  const running = workflow?.substate === 'running'
  const workingBranch = status?.branch ?? (hasWorkspace ? workflow?.branch ?? null : null)

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }

      commitsAbortRef.current?.abort()
    }
  }, [])

  useEffect(() => {
    if (!hasWorkspace) {
      return undefined
    }

    let cancelled = false

    gitBranches(projectId, ticketId)
      .then((list) => {
        if (cancelled || !list) {
          return
        }

        setBranches(list)
      })
      .catch(() => undefined)

    return () => {
      cancelled = true
    }
  }, [hasWorkspace, projectId, ticketId])

  const effectiveBase =
    baseBranchProp ??
    branches?.defaultBase ??
    (Array.isArray(branches?.local)
      ? branches.local.find((b) => b.name === 'main' || b.name === 'master')?.name
      : undefined) ??
    branches?.current ??
    'main'

  // Working directly on the base branch: there is nothing to merge into it, sync from it or clean up (the backend refuses all three).
  const onBaseBranch = workingBranch !== null && workingBranch === effectiveBase
  const ownsWorktree = workflow?.workspaceMode !== 'localBranch'

  const filePaths = useMemo(() => (status ? changedPaths(status) : []), [status])
  const stagedCount = useMemo(
    () => (status ? status.files.filter((f) => f.kind === 'staged').length : 0),
    [status],
  )
  const hasChanges = filePaths.length > 0
  const hasRemote = status?.hasRemote !== false
  const canPush = Boolean(
    hasWorkspace &&
      status &&
      hasRemote &&
      !running &&
      !status.detached &&
      status.branch &&
      status.hasCommits &&
      (status.upstream === null || status.ahead > 0),
  )

  const loadCommits = useCallback(async () => {
    commitsAbortRef.current?.abort()
    const controller = new AbortController()
    commitsAbortRef.current = controller
    setBusy('commits')

    try {
      const list = await gitListCommits(projectId, ticketId, 8, controller.signal)

      if (!controller.signal.aborted) {
        setCommits(Array.isArray(list) ? list : [])
      }
    } catch (e: unknown) {
      if (!controller.signal.aborted) {
        setCommits([])
        setError(apiErrorMessage(e, 'Could not load recent commits.'))
      }
    } finally {
      if (!controller.signal.aborted) {
        setBusy((prev) => (prev === 'commits' ? null : prev))
      }
    }
  }, [projectId, ticketId])

  const handleCopyBranch = useCallback(() => {
    if (!workingBranch) {
      return
    }

    const clipboard = typeof navigator !== 'undefined' ? navigator.clipboard : undefined

    if (!clipboard?.writeText) {
      return
    }

    void clipboard
      .writeText(workingBranch)
      .then(() => {
        setCopiedBranch(true)

        if (copyTimerRef.current !== null) {
          window.clearTimeout(copyTimerRef.current)
        }

        copyTimerRef.current = window.setTimeout(() => {
          setCopiedBranch(false)
          copyTimerRef.current = null
        }, 1500)
      })
      .catch(() => undefined)
  }, [workingBranch])

  const handleGenerateMessage = async () => {
    if (!hasWorkspace || running || busy !== null || !hasChanges) {
      return
    }

    setBusy('generate')
    setError(null)
    setNotice(null)

    try {
      const suggestion = await gitGenerateCommitMessage(projectId, { ticketId })
      setCommitMessage(suggestion.message)
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Could not suggest a commit message.'))
    } finally {
      setBusy(null)
    }
  }

  const handleCommit = async () => {
    const trimmed = commitMessage.trim()

    if (!hasWorkspace || running || busy !== null || !trimmed || !hasChanges) {
      return
    }

    setBusy('commit')
    setError(null)
    setNotice(null)

    try {
      if (stagedCount === 0 && filePaths.length > 0) {
        const updatedStatus = await gitStage(projectId, filePaths, ticketId)
        setStatus(updatedStatus)
      }

      const result = await commitDelivery(ticketId, trimmed, null, true)
      setCommitMessage('')
      setNotice(`Committed ${result.sha ? result.sha.slice(0, 7) : 'changes'}`)
      refresh()

      if (hasActiveTicketDiffStore(ticketId)) {
        void loadTicketChanges(ticketId, { silent: true })
      }
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'The commit failed.'))
    } finally {
      setBusy(null)
    }
  }

  const handleStartPush = async () => {
    if (!hasWorkspace || running || busy !== null) {
      return
    }

    setBusy('preview')
    setError(null)
    setNotice(null)
    setSyncOpen(false)
    setCleanupConfirmOpen(false)
    setSecretsReviewed(false)

    try {
      setPreview(await gitPublishPreview(projectId, ticketId))
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Could not prepare push.'))
    } finally {
      setBusy(null)
    }
  }

  const handleConfirmPush = async () => {
    if (!preview) {
      return
    }

    setBusy('push')
    setError(null)

    try {
      const acknowledged =
        (preview.secretWarnings.length > 0 || Boolean(preview.secretScanFailed)) && secretsReviewed
      await pushDelivery(ticketId, acknowledged, preview.previewToken)
      setPreview(null)
      setNotice(`Pushed ${preview.branch}`)
      refresh()
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'The push failed.'))
    } finally {
      setBusy(null)
    }
  }

  const handleCopyPr = async () => {
    if (!hasWorkspace || busy !== null) {
      return
    }

    setBusy('pr')
    setError(null)
    setNotice(null)

    try {
      const delivery = await getDelivery(ticketId)

      if (delivery.prDescription && typeof navigator !== 'undefined' && navigator.clipboard?.writeText) {
        await navigator.clipboard.writeText(delivery.prDescription)
        setNotice('PR description copied')
      }
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Could not copy PR description.'))
    } finally {
      setBusy(null)
    }
  }

  const handleToggleSync = () => {
    setError(null)
    setNotice(null)
    setPreview(null)
    setSyncOpen((prev) => !prev)
  }

  const handleConfirmSync = async () => {
    if (!hasWorkspace || running || busy !== null) {
      return
    }

    setBusy('sync')
    setError(null)
    setNotice(null)

    try {
      const result = await gitSyncBranch(projectId, {
        ticketId,
        baseBranch: effectiveBase,
        strategy: syncStrategy,
        fetch: true,
      })
      setSyncOpen(false)
      setNotice(
        result.alreadyUpToDate
          ? `Already up to date with ${result.baseBranch}`
          : `Synced with ${result.baseBranch} (${result.strategy})`,
      )
      refresh()

      if (hasActiveTicketDiffStore(ticketId)) {
        void loadTicketChanges(ticketId, { silent: true })
      }

      if (commitsOpen) {
        void loadCommits()
      }
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Sync failed and was aborted cleanly.'))
    } finally {
      setBusy(null)
    }
  }

  const handleToggleCommits = () => {
    if (commitsOpen) {
      commitsAbortRef.current?.abort()
      setCommitsOpen(false)
      setConfirmRevertSha(null)
      return
    }

    setError(null)
    setNotice(null)
    setConfirmRevertSha(null)
    setCommitsOpen(true)
    void loadCommits()
  }

  const handleConfirmRevert = async (commit: CommitInfo) => {
    if (!hasWorkspace || running || busy !== null) {
      return
    }

    setBusy('revert')
    setError(null)
    setNotice(null)

    try {
      const result = await gitRevertCommit(projectId, commit.sha, ticketId)
      setConfirmRevertSha(null)
      setNotice(`Reverted ${commit.shortSha} (${result.newHeadSha.slice(0, 7)})`)
      refresh()

      if (hasActiveTicketDiffStore(ticketId)) {
        void loadTicketChanges(ticketId, { silent: true })
      }

      const updatedCommits = await gitListCommits(projectId, ticketId, 8).catch(() => null)

      if (Array.isArray(updatedCommits)) {
        setCommits(updatedCommits)
      }
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Could not revert the commit.'))
    } finally {
      setBusy(null)
    }
  }

  const handleConfirmCleanup = async () => {
    if (!hasWorkspace || running || busy !== null) {
      return
    }

    setBusy('cleanup')
    setError(null)
    setNotice(null)

    try {
      const result = await gitCleanupWorkspace(projectId, ticketId, true)
      setCleanupConfirmOpen(false)
      setSyncOpen(false)
      setCommitsOpen(false)
      setConfirmRevertSha(null)
      setPreview(null)

      const parts: string[] = []

      if (result.worktreeRemoved) {
        parts.push('worktree removed')
      }

      if (result.branchDeleted && result.deletedBranch) {
        parts.push(`deleted ${result.deletedBranch}`)
      } else if (result.branchDeleted) {
        parts.push('branch deleted')
      }

      setNotice(parts.length > 0 ? `Cleaned up (${parts.join(', ')})` : 'Workspace cleaned up')
      refreshWorkflowCards(projectId)

      if (!result.worktreeRemoved) {
        refresh()
      }
    } catch (e: unknown) {
      setError(apiErrorMessage(e, 'Could not clean up workspace.'))
    } finally {
      setBusy(null)
    }
  }

  const handleMerged = (result: MergeResult) => {
    setMergeOpen(false)
    setError(null)
    const cleaned = Boolean(result.cleanup && (result.cleanup.worktreeRemoved || result.cleanup.branchDeleted))
    const worktreeRemoved = Boolean(result.cleanup?.worktreeRemoved)
    setNotice(
      result.alreadyUpToDate
        ? cleaned
          ? `${result.targetBranch} is up to date & cleaned up`
          : `${result.targetBranch} is up to date`
        : cleaned
          ? `Merged into ${result.targetBranch} & cleaned up`
          : `Merged into ${result.targetBranch}`,
    )

    if (cleaned) {
      refreshWorkflowCards(projectId)
    }

    if (!worktreeRemoved) {
      refresh()

      if (hasActiveTicketDiffStore(ticketId)) {
        void loadTicketChanges(ticketId, { silent: true })
      }
    }
  }

  const handleMessageKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault()
      void handleCommit()
    }
  }

  const ahead = status?.ahead ?? 0
  const behind = status?.behind ?? 0
  const pushLabel = ahead > 0 ? `Push ↑${ahead}` : status?.upstream ? 'Push' : 'Publish'
  const needsSecretAck = Boolean(preview && (preview.secretWarnings.length > 0 || preview.secretScanFailed))

  return (
    <div className="flex flex-col gap-2.5 p-2.5">
      {/* Card 1: Crisp white Repo card */}
      <div
        data-testid="right-sidebar-git-repo-card"
        className="flex flex-col gap-2.5 rounded-md border border-border bg-card p-3"
      >
        <div className="flex items-center justify-between gap-2">
          <span className="truncate text-ui font-semibold text-foreground">
            {projectName ?? 'Repository'}
          </span>

          {hasWorkspace && status && (
            <span
              aria-label={`Ahead ${ahead}, behind ${behind}`}
              className="inline-flex shrink-0 items-center gap-1.5 font-mono text-code text-muted-foreground"
            >
              <span className="inline-flex items-center gap-0.5">
                <ArrowUp aria-hidden="true" className="size-3" />
                {ahead}
              </span>
              <span className="inline-flex items-center gap-0.5">
                <ArrowDown aria-hidden="true" className="size-3" />
                {behind}
              </span>
            </span>
          )}
        </div>

        {/* Read-only base branch metadata */}
        <div
          data-testid="right-sidebar-base-branch"
          title={`Base branch: ${effectiveBase}`}
          className="flex items-center justify-between gap-2 rounded-md bg-surface px-2 py-1 text-meta"
        >
          <span className="inline-flex shrink-0 items-center gap-1.5 text-muted-foreground">
            <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Base</span>
          </span>
          <span className="min-w-0 truncate font-mono text-foreground">{effectiveBase}</span>
        </div>

        {/* Commit message + D26 explicit user-initiated Git delivery actions */}
        {hasWorkspace ? (
          <>
            <div className="flex flex-col gap-1.5">
              <div className="relative">
                <label htmlFor={`git-commit-msg-${ticketId}`} className="sr-only">
                  Commit message
                </label>
                <textarea
                  id={`git-commit-msg-${ticketId}`}
                  rows={2}
                  value={commitMessage}
                  disabled={running || busy !== null || !hasChanges}
                  onChange={(e) => setCommitMessage(e.target.value)}
                  onKeyDown={handleMessageKeyDown}
                  placeholder={hasChanges ? 'Commit message…' : 'No uncommitted changes'}
                  className="w-full resize-none rounded-md border border-input bg-background px-2.5 py-1.5 pr-8 text-meta leading-snug text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-60"
                />
                <button
                  type="button"
                  disabled={running || busy !== null || !hasChanges}
                  onClick={() => void handleGenerateMessage()}
                  aria-label="Suggest commit message"
                  title="Suggest commit message"
                  className="absolute top-1.5 right-1.5 inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
                >
                  {busy === 'generate' ? (
                    <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                  ) : (
                    <Sparkles aria-hidden="true" className="size-3.5" />
                  )}
                </button>
              </div>

              {preview ? (
                <div className="flex flex-col gap-2 rounded-md border border-border bg-surface p-2.5 text-meta">
                  <p className="font-medium text-foreground">
                    Push {preview.branch} to {preview.remote}
                  </p>
                  {needsSecretAck && (
                    <div
                      role="alert"
                      data-testid="right-sidebar-secret-warnings"
                      className="flex flex-col gap-1.5 rounded-md border border-warning/40 bg-warning/10 p-2 text-meta text-foreground"
                    >
                      <p className="flex items-start gap-1.5 font-semibold text-foreground">
                        <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
                        <span>
                          {preview.secretScanFailed
                            ? 'Could not verify outgoing commits for secrets'
                            : 'Possible secrets in outgoing commits'}
                        </span>
                      </p>
                      {preview.secretWarnings.length > 0 && (
                        <ul className="list-disc space-y-0.5 pl-4 font-mono text-code break-all text-foreground">
                          {preview.secretWarnings.map((warning) => (
                            <li key={warning}>{warning}</li>
                          ))}
                        </ul>
                      )}
                      <label className="flex cursor-pointer items-start gap-1.5 text-meta text-foreground">
                        <input
                          type="checkbox"
                          checked={secretsReviewed}
                          onChange={(e) => setSecretsReviewed(e.target.checked)}
                          className="mt-0.5"
                        />
                        <span>I reviewed the secret scan warnings and want to push.</span>
                      </label>
                    </div>
                  )}
                  <div className="flex items-center gap-1.5">
                    <Button
                      variant="primary"
                      disabled={busy === 'push' || (needsSecretAck && !secretsReviewed)}
                      onClick={() => void handleConfirmPush()}
                      className="h-7 flex-1 rounded-md px-2 text-meta"
                    >
                      {busy === 'push' ? 'Pushing…' : 'Confirm push'}
                    </Button>
                    <Button
                      variant="secondary"
                      disabled={busy === 'push'}
                      onClick={() => setPreview(null)}
                      className="h-7 rounded-md px-2 text-meta"
                    >
                      Cancel
                    </Button>
                  </div>
                </div>
              ) : (
                <>
                  <div className="grid grid-cols-2 gap-1.5">
                    <Button
                      variant="primary"
                      disabled={running || busy !== null || !hasChanges || commitMessage.trim().length === 0}
                      onClick={() => void handleCommit()}
                      className="h-7 gap-1 rounded-md px-2 text-meta"
                    >
                      <GitCommitHorizontal aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>{busy === 'commit' ? 'Committing…' : 'Commit'}</span>
                    </Button>

                    <Button
                      variant="secondary"
                      disabled={!canPush || busy !== null}
                      onClick={() => void handleStartPush()}
                      className="h-7 gap-1 rounded-md px-2 text-meta"
                    >
                      <Upload aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>{pushLabel}</span>
                    </Button>

                    {!onBaseBranch && (
                      <Button
                        variant="secondary"
                        disabled={running || busy !== null || !workingBranch}
                        onClick={() => setMergeOpen(true)}
                        className="h-7 gap-1 rounded-md px-2 text-meta"
                      >
                        <GitMerge aria-hidden="true" className="size-3.5 shrink-0" />
                        <span>Merge</span>
                      </Button>
                    )}

                    <Button
                      variant="secondary"
                      disabled={busy !== null}
                      onClick={() => void handleCopyPr()}
                      className="h-7 gap-1 rounded-md px-2 text-meta"
                    >
                      <ClipboardCopy aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>Copy PR</span>
                    </Button>

                    {!onBaseBranch && (
                      <Button
                        variant="secondary"
                        aria-expanded={syncOpen}
                        disabled={running || busy !== null || !workingBranch}
                        onClick={handleToggleSync}
                        className="h-7 gap-1 rounded-md px-2 text-meta"
                      >
                        <RefreshCw aria-hidden="true" className="size-3.5 shrink-0" />
                        <span>Sync</span>
                      </Button>
                    )}

                    <Button
                      variant="secondary"
                      aria-expanded={commitsOpen}
                      disabled={busy === 'revert' || (!commitsOpen && (running || busy !== null || !workingBranch))}
                      onClick={handleToggleCommits}
                      className="h-7 gap-1 rounded-md px-2 text-meta"
                    >
                      <Undo2 aria-hidden="true" className="size-3.5 shrink-0" />
                      <span>Revert</span>
                    </Button>
                  </div>

                  {syncOpen && (
                    <div
                      data-testid="right-sidebar-sync-panel"
                      className="flex flex-col gap-2 rounded-md border border-border bg-surface p-2.5 text-meta"
                    >
                      <div className="flex items-center justify-between gap-2">
                        <span className="min-w-0 truncate font-medium text-foreground" title={`Sync from ${effectiveBase}`}>
                          Sync from <code className="font-mono">{effectiveBase}</code>
                        </span>
                        <div
                          role="radiogroup"
                          aria-label="Sync strategy"
                          className="inline-flex shrink-0 items-center rounded-md border border-border bg-card p-0.5"
                        >
                          {(['merge', 'rebase'] as const).map((strategy) => (
                            <button
                              key={strategy}
                              type="button"
                              role="radio"
                              aria-checked={syncStrategy === strategy}
                              disabled={busy === 'sync'}
                              onClick={() => setSyncStrategy(strategy)}
                              className={`h-6 cursor-pointer rounded px-2 text-meta transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-50 ${
                                syncStrategy === strategy
                                  ? 'bg-muted font-semibold text-foreground'
                                  : 'text-muted-foreground hover:text-foreground'
                              }`}
                            >
                              {strategy === 'merge' ? 'Merge' : 'Rebase'}
                            </button>
                          ))}
                        </div>
                      </div>
                      <div className="flex items-center gap-1.5">
                        <Button
                          variant="primary"
                          disabled={running || busy !== null}
                          onClick={() => void handleConfirmSync()}
                          className="h-7 flex-1 rounded-md px-2 text-meta"
                        >
                          {busy === 'sync' ? (
                            <>
                              <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                              <span>Syncing…</span>
                            </>
                          ) : (
                            <span>Confirm sync</span>
                          )}
                        </Button>
                        <Button
                          variant="secondary"
                          disabled={busy === 'sync'}
                          onClick={() => setSyncOpen(false)}
                          className="h-7 rounded-md px-2 text-meta"
                        >
                          Cancel
                        </Button>
                      </div>
                    </div>
                  )}

                  {commitsOpen && (
                    <div
                      data-testid="right-sidebar-commits-panel"
                      className="flex flex-col gap-1.5 rounded-md border border-border bg-surface p-2 text-meta"
                    >
                      <div className="flex items-center justify-between gap-2 px-0.5">
                        <span className="font-medium text-foreground">Recent commits</span>
                        <button
                          type="button"
                          disabled={busy === 'revert'}
                          onClick={() => {
                            commitsAbortRef.current?.abort()
                            setCommitsOpen(false)
                            setConfirmRevertSha(null)
                          }}
                          aria-label="Close recent commits"
                          className="inline-flex size-5 cursor-pointer items-center justify-center rounded text-muted-foreground hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
                        >
                          <X aria-hidden="true" className="size-3.5" />
                        </button>
                      </div>

                      {busy === 'commits' && commits === null ? (
                        <p className="flex items-center gap-1.5 px-0.5 py-1 text-muted-foreground">
                          <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                          <span>Loading commits…</span>
                        </p>
                      ) : !commits || commits.length === 0 ? (
                        <p className="px-0.5 py-1 text-muted-foreground">No commits on this branch yet.</p>
                      ) : (
                        <ul className="flex max-h-48 flex-col gap-1 overflow-y-auto">
                          {commits.map((commit) => {
                            const confirming = confirmRevertSha === commit.sha
                            return (
                              <li
                                key={commit.sha}
                                className="flex flex-col gap-1.5 rounded border border-border/70 bg-card px-2 py-1.5"
                              >
                                <div className="flex items-center gap-1.5">
                                  <code className="shrink-0 font-mono text-code text-muted-foreground">
                                    {commit.shortSha}
                                  </code>
                                  <span className="min-w-0 flex-1 truncate text-meta text-foreground" title={commit.subject}>
                                    {commit.subject}
                                  </span>
                                  {!confirming && (
                                    <button
                                      type="button"
                                      disabled={running || busy !== null || commit.isMerge}
                                      onClick={() => {
                                        setError(null)
                                        setNotice(null)
                                        setConfirmRevertSha(commit.sha)
                                      }}
                                      title={
                                        commit.isMerge
                                          ? 'Merge commits cannot be reverted automatically'
                                          : `Revert ${commit.shortSha}`
                                      }
                                      aria-label={`Revert ${commit.shortSha}`}
                                      className="inline-flex h-6 shrink-0 cursor-pointer items-center rounded border border-border bg-surface px-1.5 text-meta font-medium text-foreground transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:opacity-45"
                                    >
                                      Revert
                                    </button>
                                  )}
                                </div>
                                {confirming && (
                                  <div className="flex items-center justify-between gap-1.5 border-t border-border/60 pt-1.5">
                                    <span className="truncate font-medium text-foreground">Revert {commit.shortSha}?</span>
                                    <div className="flex shrink-0 items-center gap-1">
                                      <Button
                                        variant="primary"
                                        disabled={running || busy === 'revert'}
                                        onClick={() => void handleConfirmRevert(commit)}
                                        className="h-6 rounded px-2 text-meta"
                                      >
                                        {busy === 'revert' ? 'Reverting…' : 'Confirm'}
                                      </Button>
                                      <Button
                                        variant="secondary"
                                        disabled={busy === 'revert'}
                                        onClick={() => setConfirmRevertSha(null)}
                                        className="h-6 rounded px-2 text-meta"
                                      >
                                        Cancel
                                      </Button>
                                    </div>
                                  </div>
                                )}
                              </li>
                            )
                          })}
                        </ul>
                      )}
                    </div>
                  )}
                </>
              )}
            </div>
          </>
        ) : (
          <p className="text-meta text-muted-foreground">Start the ticket to enable Git actions.</p>
        )}

        {notice && (
          <p role="status" className="flex items-center gap-1.5 text-meta text-success">
            <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">{notice}</span>
          </p>
        )}

        {error && (
          <p role="alert" className="flex items-start gap-1.5 text-meta text-danger">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
            <span>{error}</span>
          </p>
        )}
      </div>

      {/* Card 2: Separate crisp white Working Branch card */}
      <div
        data-testid="right-sidebar-working-branch-card"
        className="flex flex-col gap-1.5 rounded-md border border-border bg-card p-3"
      >
        <div className="flex items-center justify-between gap-2">
          <div className="flex items-center gap-1.5 text-meta font-medium text-muted-foreground">
            <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Working Branch</span>
          </div>

          {hasWorkspace && ownsWorktree && workingBranch && !cleanupConfirmOpen && (
            <button
              type="button"
              disabled={running || busy !== null}
              onClick={() => {
                setError(null)
                setNotice(null)
                setCleanupConfirmOpen(true)
              }}
              title="Remove worktree & delete merged branch"
              className="inline-flex h-6 cursor-pointer items-center gap-1 rounded-md px-1.5 text-meta font-medium text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-45"
            >
              <Trash2 aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Clean up</span>
            </button>
          )}
        </div>

        <div className="flex items-center justify-between gap-1.5 rounded-md bg-surface px-2 py-1.5">
          <span
            className="min-w-0 flex-1 truncate font-mono text-code text-foreground"
            title={workingBranch ?? 'Not started'}
          >
            {workingBranch ?? 'Not started'}
          </span>

          {workingBranch && (
            <button
              type="button"
              onClick={handleCopyBranch}
              aria-label={copiedBranch ? `Copied working branch ${workingBranch}` : `Copy working branch ${workingBranch}`}
              title="Copy working branch"
              className="inline-flex size-6 shrink-0 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
            >
              {copiedBranch ? (
                <Check aria-hidden="true" className="size-3.5 text-success" />
              ) : (
                <Copy aria-hidden="true" className="size-3.5" />
              )}
            </button>
          )}
        </div>

        {cleanupConfirmOpen && (
          <div
            data-testid="right-sidebar-cleanup-confirm"
            className="flex flex-col gap-2 rounded-md border border-border bg-surface p-2 text-meta"
          >
            <p className="font-medium text-foreground">Remove worktree &amp; delete merged branch?</p>
            <div className="flex items-center gap-1.5">
              <Button
                variant="primary"
                disabled={running || busy === 'cleanup'}
                onClick={() => void handleConfirmCleanup()}
                className="h-7 flex-1 rounded-md px-2 text-meta"
              >
                {busy === 'cleanup' ? 'Cleaning up…' : 'Confirm'}
              </Button>
              <Button
                variant="secondary"
                disabled={busy === 'cleanup'}
                onClick={() => setCleanupConfirmOpen(false)}
                className="h-7 rounded-md px-2 text-meta"
              >
                Cancel
              </Button>
            </div>
          </div>
        )}
      </div>

      {mergeOpen && (
        <Suspense fallback={null}>
          <LazyMergeBranchDialog
            open={mergeOpen}
            projectId={projectId}
            ticketId={ticketId}
            currentBranch={workingBranch}
            hasUncommittedChanges={hasChanges}
            onCancel={() => setMergeOpen(false)}
            onMerged={handleMerged}
          />
        </Suspense>
      )}
    </div>
  )
})
