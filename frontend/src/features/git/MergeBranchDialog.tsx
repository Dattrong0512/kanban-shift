import { useEffect, useRef, useState } from 'react'
import { AlertTriangle, CheckCircle2, GitMerge, Info, Loader2 } from 'lucide-react'
import { Button, FIELD_INPUT_CLASS, Field } from '../../shared/ui'
import { ApiError } from '../../lib/api'
import {
  gitBranches,
  gitMerge,
  gitMergePreview,
  type BranchList,
  type MergePreview,
  type MergeResult,
} from './gitApi'
import { CalmError } from '../../shared/ui/CalmError'

import { checkoutBranches, listCheckouts, mergeLocal, previewLocalMerge, startResolution } from './checkoutApi'

interface MergeBranchDialogProps {
  checkoutId?: string
  onResolution?: () => void
  open: boolean
  projectId: string
  ticketId?: string
  currentBranch: string | null
  hasUncommittedChanges: boolean
  onCancel: () => void
  onMerged: (result: MergeResult) => void
}

function isValidMergePreview(value: unknown): value is MergePreview {
  if (!value || typeof value !== 'object' || Array.isArray(value)) {
    return false
  }

  const candidate = value as Partial<MergePreview>
  return (
    typeof candidate.canMerge === 'boolean' &&
    typeof candidate.hasConflicts === 'boolean' &&
    typeof candidate.alreadyUpToDate === 'boolean' &&
    typeof candidate.targetDirty === 'boolean' &&
    Array.isArray(candidate.conflictingFiles)
  )
}

/**
 * Confirmation dialog for explicit Git branch merges (D26).
 * In ticket mode, merges the ticket branch into the main repository's current branch.
 * In project mode, lets the user pick a local branch to merge into the current branch.
 */
export function MergeBranchDialog(props: MergeBranchDialogProps) {
  if (!props.open) {
    return null
  }

  return <MergeBranchDialogBody {...props} />
}

function MergeBranchDialogBody({
  projectId,
  ticketId,
  checkoutId,
  onResolution,
  currentBranch,
  hasUncommittedChanges,
  onCancel,
  onMerged,
}: MergeBranchDialogProps) {
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [selectedSource, setSelectedSource] = useState('')
  const [loading, setLoading] = useState(true)
  const [previewState, setPreviewState] = useState<{ key: string; data: MergePreview | null }>({
    key: '',
    data: null,
  })
  const [cleanupAfterMerge, setCleanupAfterMerge] = useState(false)
  const [merging, setMerging] = useState(false)
  const [error, setError] = useState<{ message: string; detail?: string | null } | null>(null)
  const cancelRef = useRef<HTMLButtonElement>(null)
  const onCancelRef = useRef(onCancel)
  const mergingRef = useRef(merging)

  useEffect(() => {
    onCancelRef.current = onCancel
    mergingRef.current = merging
  }, [onCancel, merging])

  useEffect(() => {
    let cancelled = false
    cancelRef.current?.focus()

    const request = checkoutId ? checkoutBranches(projectId, checkoutId) : gitBranches(projectId, ticketId)
    request
      .then((list) => {
        if (cancelled) {
          return
        }

        setBranches(list)

        if (ticketId) {
          setSelectedSource(currentBranch ?? '')
        } else {
          const candidates = list.local.filter((b) => !b.isCurrent)
          setSelectedSource((prev) => (candidates.some((b) => b.name === prev) ? prev : (candidates[0]?.name ?? '')))
        }
      })
      .catch((e: unknown) => {
        if (cancelled) {
          return
        }

        if (e instanceof ApiError) {
          setError({ message: e.message, detail: e.detail })
        } else {
          setError({ message: 'Could not load local branches.' })
        }
      })
      .finally(() => {
        if (!cancelled) {
          setLoading(false)
        }
      })

    const onKey = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !mergingRef.current) {
        e.preventDefault()
        onCancelRef.current()
      }
    }

    window.addEventListener('keydown', onKey)
    return () => {
      cancelled = true
      window.removeEventListener('keydown', onKey)
    }
  }, [projectId, ticketId, currentBranch, checkoutId])

  const targetBranch = ticketId ? (branches?.current ?? null) : (currentBranch ?? branches?.current ?? null)
  const sourceBranch = selectedSource
  const mergeableBranches = (branches?.local ?? []).filter((b) => !b.isCurrent)
  const sameBranch = Boolean(sourceBranch && targetBranch && sourceBranch === targetBranch)
  const shouldPreview = !loading && Boolean(sourceBranch) && Boolean(targetBranch) && !sameBranch
  const previewKey = shouldPreview ? `${projectId}:${ticketId ?? ''}:${sourceBranch}:${targetBranch ?? ''}` : ''

  useEffect(() => {
    if (!shouldPreview || !previewKey) {
      return undefined
    }

    const controller = new AbortController()
    let cancelled = false

    const request = checkoutId ? previewLocalMerge(projectId, checkoutId, sourceBranch, controller.signal) : gitMergePreview(projectId, sourceBranch, ticketId, controller.signal)
    request
      .then((result) => {
        if (cancelled || controller.signal.aborted) {
          return
        }

        setPreviewState({
          key: previewKey,
          data: isValidMergePreview(result) ? result : null,
        })
      })
      .catch((e: unknown) => {
        if (cancelled || controller.signal.aborted) {
          return
        }

        if (e instanceof ApiError && (e.status === 404 || e.status === 405 || e.status === 501)) {
          setPreviewState({ key: previewKey, data: null })
          return
        }

        setPreviewState({ key: previewKey, data: null })
      })

    return () => {
      cancelled = true
      controller.abort()
    }
  }, [shouldPreview, previewKey, projectId, sourceBranch, ticketId, checkoutId])

  const previewLoading = shouldPreview && previewState.key !== previewKey
  const preview = shouldPreview && previewState.key === previewKey ? previewState.data : null
  const blockedByPreview = Boolean(
    preview && (preview.hasConflicts || preview.targetDirty || (!preview.canMerge && !preview.alreadyUpToDate)),
  )
  const canConfirm =
    !loading &&
    !previewLoading &&
    !merging &&
    Boolean(sourceBranch) &&
    Boolean(targetBranch) &&
    !sameBranch &&
    Boolean(preview?.previewToken && preview.canMerge && preview.targetBranch === targetBranch && preview.sourceBranch === sourceBranch) &&
    !blockedByPreview

  const confirmMerge = async () => {
    if (!canConfirm) {
      return
    }

    setMerging(true)
    setError(null)

    try {
      const result = checkoutId ? await mergeLocal(projectId, checkoutId, sourceBranch, preview?.previewToken) : await gitMerge(
        projectId,
        sourceBranch,
        ticketId,
        { previewToken: preview?.previewToken, ...(ticketId && sourceBranch === currentBranch && cleanupAfterMerge ? { cleanupAfterMerge: true, deleteBranch: true } : {}) },
      )
      onMerged(result)
    } catch (e: unknown) {
      if (e instanceof ApiError) {
        setError({ message: e.message, detail: e.detail })
      } else {
        setError({ message: 'Could not merge the branch.' })
      }
    } finally {
      setMerging(false)
    }
  }

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        role="alertdialog"
        aria-modal="true"
        aria-labelledby="merge-dialog-title"
        aria-describedby="merge-dialog-body"
        className="flex w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag"
      >
        <div className="flex items-start gap-2.5">
          <GitMerge aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
          <div className="flex min-w-0 flex-1 flex-col gap-2">
            <h2 id="merge-dialog-title" className="font-serif text-title font-medium leading-snug text-foreground">
              Merge into {targetBranch ?? 'current branch'}?
            </h2>
            <div id="merge-dialog-body" className="flex flex-col gap-2.5 text-ui text-muted-foreground">
              {loading && (
                <p className="flex items-center gap-2">
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  <span>Loading local branches…</span>
                </p>
              )}

              {!loading && (
                mergeableBranches.length === 0 ? (
                  <p>There are no other local branches available to merge into {targetBranch ?? 'this branch'}.</p>
                ) : (
                  <Field id="merge-source-branch" label="Branch to merge">
                    <select
                      value={selectedSource}
                      disabled={merging}
                      onChange={(e) => setSelectedSource(e.target.value)}
                      className={`${FIELD_INPUT_CLASS} font-mono text-code`}
                    >
                      {mergeableBranches.map((branch) => (
                        <option key={branch.name} value={branch.name}>
                          {branch.name}
                        </option>
                      ))}
                    </select>
                  </Field>
                )
              )}

              {sameBranch && (
                <p className="flex items-start gap-1.5 text-warning">
                  <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                  <span>The repository is already on {targetBranch}. Switch the main checkout to the target branch before merging.</span>
                </p>
              )}

              {previewLoading && (
                <div
                  role="status"
                  data-testid="merge-preview-checking"
                  className="flex items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-meta text-muted-foreground"
                >
                  <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin motion-reduce:animate-none" />
                  <span>Checking for merge conflicts…</span>
                </div>
              )}

              {shouldPreview && !previewLoading && !preview && (
                <p role="alert">Could not verify this merge. Reopen the dialog to retry.</p>
              )}

              {preview && preview.hasConflicts && (
                <div
                  role="alert"
                  data-testid="merge-preview-conflicts"
                  className="flex flex-col gap-1.5 rounded-card border border-danger/40 bg-danger/10 px-3 py-2.5 text-meta text-foreground"
                >
                  <p className="flex items-center gap-1.5 font-semibold text-danger">
                    <AlertTriangle aria-hidden="true" className="size-4 shrink-0" />
                    <span>Conflicts detected</span>
                  </p>
                  <p className="text-meta text-muted-foreground">
                    Resolve these conflicts before merging into{' '}
                    <code className="font-mono text-foreground">{preview.targetBranch}</code>:
                  </p>
                  {!preview.targetDirty && preview.previewToken && (
                    <Button variant="secondary" disabled={merging} onClick={async () => {
                      setMerging(true)
                      try {
                        const id = checkoutId ?? (await listCheckouts(projectId)).find((item) => item.primary)?.id
                        if (!id) {
                          throw new Error('Could not locate the target checkout.')
                        }
                        await startResolution(projectId, id, sourceBranch, preview.previewToken!)
                        onResolution?.()
                        setError({ message: 'Resolution started. In Git changes, open the target checkout to resolve, continue or abort.' })
                      } catch (e) {
                        setError({ message: e instanceof Error ? e.message : 'Could not start resolution.' })
                      } finally {
                        setMerging(false)
                      }
                    }}>Start conflict resolution</Button>
                  )}
                  {preview.conflictingFiles.length > 0 && (
                    <ul className="max-h-32 list-disc space-y-0.5 overflow-y-auto pl-5 font-mono text-code break-all text-foreground">
                      {preview.conflictingFiles.map((file) => (
                        <li key={file}>{file}</li>
                      ))}
                    </ul>
                  )}
                </div>
              )}

              {preview && preview.targetDirty && (
                <div
                  role="alert"
                  data-testid="merge-preview-dirty"
                  className="flex items-start gap-2 rounded-card border border-warning/40 bg-warning/10 px-3 py-2 text-meta text-foreground"
                >
                  <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
                  <span>
                    Target checkout <code className="font-mono text-code text-foreground">{preview.targetBranch}</code> has uncommitted tracked changes, untracked files or a pending merge. Clear the checkout before merging.
                  </span>
                </div>
              )}

              {preview && !preview.hasConflicts && !preview.targetDirty && preview.alreadyUpToDate && (
                <div
                  role="status"
                  data-testid="merge-preview-uptodate"
                  className="flex items-center gap-2 rounded-card border border-border bg-surface px-3 py-2 text-meta text-foreground"
                >
                  <Info aria-hidden="true" className="size-4 shrink-0 text-running" />
                  <span>
                    Already up to date with <code className="font-mono text-code">{preview.targetBranch}</code>
                  </span>
                </div>
              )}

              {preview && !preview.hasConflicts && !preview.targetDirty && preview.canMerge && !preview.alreadyUpToDate && (
                <div
                  role="status"
                  data-testid="merge-preview-ready"
                  className="flex items-center gap-2 rounded-card border border-success/35 bg-success/10 px-3 py-2 text-meta text-foreground"
                >
                  <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
                  <span>
                    Ready to merge ({preview.aheadCommits} {preview.aheadCommits === 1 ? 'commit' : 'commits'} ahead, no conflicts)
                  </span>
                </div>
              )}

              {hasUncommittedChanges && (
                <p className="flex items-start gap-1.5 text-warning">
                  <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                  <span>
                    {ticketId
                      ? 'This workspace has uncommitted changes. Only committed changes on the branch will be merged.'
                      : 'The current checkout has changes. Commit or move them before merging.'}
                  </span>
                </p>
              )}

              {!loading && ticketId && sourceBranch === currentBranch && (
                <label className="flex cursor-pointer items-start gap-2 rounded-card border border-border bg-surface px-3 py-2 text-meta text-foreground">
                  <input
                    type="checkbox"
                    checked={cleanupAfterMerge}
                    disabled={merging}
                    onChange={(e) => setCleanupAfterMerge(e.target.checked)}
                    className="mt-0.5 shrink-0"
                  />
                  <span>Remove worktree &amp; merged branch after merge</span>
                </label>
              )}

              <p>If Git leaves a pending merge, you can continue or abort it from Git Changes.</p>
            </div>
          </div>
        </div>

        {error && <CalmError message={error.message} detail={error.detail} />}

        <div className="flex justify-end gap-2 pt-1">
          <Button ref={cancelRef} variant="secondary" disabled={merging} onClick={onCancel}>
            Cancel
          </Button>
          <Button variant="primary" disabled={!canConfirm} onClick={() => void confirmMerge()}>
            {merging ? (
              <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            ) : (
              <GitMerge aria-hidden="true" className="size-4" />
            )}
            <span>Merge branch</span>
          </Button>
        </div>
      </section>
    </div>
  )
}
