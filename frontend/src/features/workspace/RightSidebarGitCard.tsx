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
  Sparkles,
  Upload,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import type { Realtime } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { useWorkflowCard } from '../board/useWorkflowCards'
import { hasActiveTicketDiffStore, loadTicketChanges } from '../git/diffStore'
import {
  changedPaths,
  gitBranches,
  gitGenerateCommitMessage,
  gitPublishPreview,
  gitStage,
  type BranchList,
  type MergeResult,
  type PublishPreview,
} from '../git/gitApi'
import { useGitStatus } from '../git/useGitStatus'
import { commitDelivery, getDelivery, pushDelivery } from '../workflow/workflowApi'

const LazyMergeBranchDialog = lazy(() =>
  import('../git/MergeBranchDialog').then((m) => ({ default: m.MergeBranchDialog })),
)

export interface RightSidebarGitCardProps {
  projectId: string
  projectName?: string | null
  ticketId: string
  realtime: Realtime | null
  baseBranch?: string | null
}

/**
 * Zone 4 `Git` accordion body (`vibe-kanban` aesthetic):
 * 1. Crisp white Repo card (repo name, read-only base branch metadata, ↑ahead / ↓behind, Commit / Push / Merge / Copy PR actions).
 * 2. Crisp white Working Branch card (branch name + copy button).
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
  const [busy, setBusy] = useState<'generate' | 'commit' | 'preview' | 'push' | 'pr' | null>(null)
  const [preview, setPreview] = useState<PublishPreview | null>(null)
  const [secretsReviewed, setSecretsReviewed] = useState(false)
  const [mergeOpen, setMergeOpen] = useState(false)
  const [copiedBranch, setCopiedBranch] = useState(false)
  const [notice, setNotice] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const copyTimerRef = useRef<number | null>(null)

  const running = workflow?.substate === 'running'
  const workingBranch = status?.branch ?? (hasWorkspace ? workflow?.branch ?? null : null)

  useEffect(() => {
    return () => {
      if (copyTimerRef.current !== null) {
        window.clearTimeout(copyTimerRef.current)
      }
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

  const handleMerged = (result: MergeResult) => {
    setMergeOpen(false)
    setError(null)
    setNotice(
      result.alreadyUpToDate
        ? `${result.targetBranch} is up to date`
        : `Merged into ${result.targetBranch}`,
    )
    refresh()

    if (hasActiveTicketDiffStore(ticketId)) {
      void loadTicketChanges(ticketId, { silent: true })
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
          <span className="truncate text-[13px] font-semibold text-foreground">
            {projectName ?? 'Repository'}
          </span>

          {hasWorkspace && status && (
            <span
              aria-label={`Ahead ${ahead}, behind ${behind}`}
              className="inline-flex shrink-0 items-center gap-1.5 font-mono text-[12px] text-muted-foreground"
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
          className="flex items-center justify-between gap-2 rounded-md bg-surface px-2 py-1 text-[12px]"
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
                  className="w-full resize-none rounded-md border border-input bg-background px-2.5 py-1.5 pr-8 text-[12.5px] leading-snug text-foreground placeholder:text-muted-foreground disabled:cursor-not-allowed disabled:opacity-60"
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
                <div className="flex flex-col gap-2 rounded-md border border-border bg-surface p-2.5 text-[12px]">
                  <p className="font-medium text-foreground">
                    Push {preview.branch} to {preview.remote}
                  </p>
                  {needsSecretAck && (
                    <div
                      role="alert"
                      data-testid="right-sidebar-secret-warnings"
                      className="flex flex-col gap-1.5 rounded-md border border-warning/40 bg-warning/10 p-2 text-[12px] text-foreground"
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
                        <ul className="list-disc space-y-0.5 pl-4 font-mono text-[12px] break-all text-foreground">
                          {preview.secretWarnings.map((warning) => (
                            <li key={warning}>{warning}</li>
                          ))}
                        </ul>
                      )}
                      <label className="flex cursor-pointer items-start gap-1.5 text-[12px] text-foreground">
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
                      className="h-7 flex-1 rounded-md px-2 text-[12px]"
                    >
                      {busy === 'push' ? 'Pushing…' : 'Confirm push'}
                    </Button>
                    <Button
                      variant="secondary"
                      disabled={busy === 'push'}
                      onClick={() => setPreview(null)}
                      className="h-7 rounded-md px-2 text-[12px]"
                    >
                      Cancel
                    </Button>
                  </div>
                </div>
              ) : (
                <div className="grid grid-cols-2 gap-1.5">
                  <Button
                    variant="primary"
                    disabled={running || busy !== null || !hasChanges || commitMessage.trim().length === 0}
                    onClick={() => void handleCommit()}
                    className="h-7 gap-1 rounded-md px-2 text-[12px]"
                  >
                    <GitCommitHorizontal aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>{busy === 'commit' ? 'Committing…' : 'Commit'}</span>
                  </Button>

                  <Button
                    variant="secondary"
                    disabled={!canPush || busy !== null}
                    onClick={() => void handleStartPush()}
                    className="h-7 gap-1 rounded-md px-2 text-[12px]"
                  >
                    <Upload aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>{pushLabel}</span>
                  </Button>

                  <Button
                    variant="secondary"
                    disabled={running || busy !== null || !workingBranch}
                    onClick={() => setMergeOpen(true)}
                    className="h-7 gap-1 rounded-md px-2 text-[12px]"
                  >
                    <GitMerge aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Merge</span>
                  </Button>

                  <Button
                    variant="secondary"
                    disabled={busy !== null}
                    onClick={() => void handleCopyPr()}
                    className="h-7 gap-1 rounded-md px-2 text-[12px]"
                  >
                    <ClipboardCopy aria-hidden="true" className="size-3.5 shrink-0" />
                    <span>Copy PR</span>
                  </Button>
                </div>
              )}
            </div>
          </>
        ) : (
          <p className="text-[12px] text-muted-foreground">Start the ticket to enable Git actions.</p>
        )}

        {notice && (
          <p role="status" className="flex items-center gap-1.5 text-[12px] text-success">
            <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">{notice}</span>
          </p>
        )}

        {error && (
          <p role="alert" className="flex items-start gap-1.5 text-[12px] text-danger">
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
        <div className="flex items-center gap-1.5 text-[12px] font-medium text-muted-foreground">
          <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
          <span>Working Branch</span>
        </div>

        <div className="flex items-center justify-between gap-1.5 rounded-md bg-surface px-2 py-1.5">
          <span
            className="min-w-0 flex-1 truncate font-mono text-[12px] text-foreground"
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
