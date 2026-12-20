import { useEffect, useRef, useState } from 'react'
import { AlertTriangle, GitMerge, Loader2 } from 'lucide-react'
import { Button, FIELD_INPUT_CLASS, Field } from '../../components'
import { ApiError } from '../../lib/api'
import { gitBranches, gitMerge, type BranchList, type MergeResult } from '../../lib/git'
import { CalmError } from '../../components/CalmError'

interface MergeBranchDialogProps {
  open: boolean
  projectId: string
  ticketId?: string
  currentBranch: string | null
  hasUncommittedChanges: boolean
  onCancel: () => void
  onMerged: (result: MergeResult) => void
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
  currentBranch,
  hasUncommittedChanges,
  onCancel,
  onMerged,
}: MergeBranchDialogProps) {
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [selectedSource, setSelectedSource] = useState('')
  const [loading, setLoading] = useState(true)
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

    gitBranches(projectId, ticketId)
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
  }, [projectId, ticketId, currentBranch])

  const targetBranch = ticketId ? (branches?.current ?? null) : (currentBranch ?? branches?.current ?? null)
  const sourceBranch = ticketId ? (currentBranch ?? '') : selectedSource
  const mergeableBranches = (branches?.local ?? []).filter((b) => !b.isCurrent)
  const sameBranch = Boolean(sourceBranch && targetBranch && sourceBranch === targetBranch)
  const canConfirm = !loading && !merging && Boolean(sourceBranch) && Boolean(targetBranch) && !sameBranch

  const confirmMerge = async () => {
    if (!canConfirm) {
      return
    }

    setMerging(true)
    setError(null)

    try {
      const result = await gitMerge(projectId, sourceBranch, ticketId)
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
            <h2 id="merge-dialog-title" className="font-serif text-[18px] font-medium leading-snug text-foreground">
              Merge into {targetBranch ?? 'current branch'}?
            </h2>
            <div id="merge-dialog-body" className="flex flex-col gap-2.5 text-[13px] text-muted-foreground">
              {loading && (
                <p className="flex items-center gap-2">
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                  <span>Loading local branches…</span>
                </p>
              )}

              {!loading && ticketId && (
                <p>
                  Merge ticket branch <code className="font-mono text-[12.5px] text-foreground">{sourceBranch || '—'}</code> into{' '}
                  <code className="font-mono text-[12.5px] text-foreground">{targetBranch ?? 'current checkout'}</code>.
                </p>
              )}

              {!loading && !ticketId && (
                mergeableBranches.length === 0 ? (
                  <p>There are no other local branches available to merge into {targetBranch ?? 'this branch'}.</p>
                ) : (
                  <Field id="merge-source-branch" label="Branch to merge">
                    <select
                      value={selectedSource}
                      disabled={merging}
                      onChange={(e) => setSelectedSource(e.target.value)}
                      className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`}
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

              {hasUncommittedChanges && (
                <p className="flex items-start gap-1.5 text-warning">
                  <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
                  <span>
                    {ticketId
                      ? 'This workspace has uncommitted changes. Only committed changes on the branch will be merged.'
                      : 'The current checkout has tracked changes. Commit or discard them before merging; KanbanShift refuses dirty merges.'}
                  </span>
                </p>
              )}

              <p>If conflicts occur, KanbanShift aborts the merge cleanly so your working tree is never left half-merged.</p>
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
