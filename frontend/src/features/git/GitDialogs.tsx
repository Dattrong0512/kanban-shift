import { useEffect, useId, useState, type ReactNode } from 'react'
import { AlertTriangle, ArrowUp, FolderMinus, GitBranch, History, Link2, Loader2, LockOpen, RefreshCw, Undo2, Unlink, type LucideIcon } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { FIELD_INPUT_CLASS, Field } from '../../shared/ui/Field'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import { previewTrack, type GitCheckout, type SyncPreview, type TrackPreview } from './checkoutApi'
import { undoChanges, useCheckoutEntry, type UndoRequest } from './checkoutStore'
import { gitBranches, gitListCommits, type CommitInfo, type PublishPreview, type RemoteBranchInfo } from './gitApi'
import { recycleBin } from '../../lib/platform'

const count = (n: number, noun: string) => `${n} ${noun}${n === 1 ? '' : 's'}`

function Code({ children }: { children: ReactNode }) {
  return <code className="font-mono text-code break-all text-foreground">{children}</code>
}

interface GitDialogProps {
  title: string
  icon: LucideIcon
  /** Left out when there is nothing to confirm; the dialog then only explains why. */
  confirmLabel?: string
  confirmDisabled?: boolean
  onConfirm?: () => void
  onClose: () => void
  children: ReactNode
}

export function GitDialog({ title, icon: Icon, confirmLabel, confirmDisabled = false, onConfirm, onClose, children }: GitDialogProps) {
  const id = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, onCancel: onClose })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-4 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="alertdialog"
        aria-modal="true"
        aria-labelledby={`${id}-title`}
        aria-describedby={`${id}-body`}
        className="flex max-h-full w-full max-w-md flex-col gap-3 rounded-dialog border border-border bg-card p-5 shadow-card-drag focus:outline-none"
      >
        <h2 id={`${id}-title`} className="flex items-start gap-2.5 font-serif text-title font-medium text-foreground">
          <Icon aria-hidden="true" className="mt-0.5 size-5 shrink-0 text-primary" />
          <span className="min-w-0 break-words">{title}</span>
        </h2>
        <div id={`${id}-body`} className="flex min-h-0 flex-col gap-2.5 overflow-y-auto text-ui text-muted-foreground">
          {children}
        </div>
        <div className="flex justify-end gap-2 pt-1">
          <Button ref={initialFocusRef} variant="secondary" onClick={onClose}>
            {confirmLabel ? 'Cancel' : 'Close'}
          </Button>
          {confirmLabel && (
            <Button variant="primary" disabled={confirmDisabled} onClick={onConfirm}>
              {confirmLabel}
            </Button>
          )}
        </div>
      </section>
    </div>
  )
}

function Warning({ children }: { children: ReactNode }) {
  return (
    <div className="flex items-start gap-2 rounded-card border border-warning/40 bg-warning/10 px-3 py-2 text-foreground">
      <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
      <div className="flex min-w-0 flex-col gap-1">{children}</div>
    </div>
  )
}

function FileNames({ files }: { files: readonly string[] }) {
  return (
    <ul className="max-h-40 list-disc overflow-y-auto pl-5 font-mono text-code break-all text-foreground">
      {files.map((file) => (
        <li key={file}>{file}</li>
      ))}
    </ul>
  )
}

/** Where a push goes, and what the secret scan found. With `committing`, the push runs right after that commit. */
export function PushDialog({
  preview,
  destination,
  committing,
  remotes,
  onRemote,
  onConfirm,
  onClose,
}: {
  preview: PublishPreview
  destination: string
  /** The remotes a first push can go to. */
  remotes?: readonly string[]
  onRemote?: (remote: string) => void
  committing: { scope: 'staged' | 'all'; files: number } | null
  onConfirm: (acknowledgeSecrets: boolean) => void
  onClose: () => void
}) {
  const [reviewed, setReviewed] = useState(false)
  const hasWarnings = preview.secretWarnings.length > 0 || Boolean(preview.secretScanFailed)
  const files = committing ? count(committing.files, committing.scope === 'staged' ? 'staged file' : 'file') : null

  return (
    <GitDialog
      title={files ? `Commit ${files} and push?` : preview.hasUpstream ? 'Push this branch?' : 'Publish this branch?'}
      icon={ArrowUp}
      confirmLabel={files ? 'Commit and push' : preview.hasUpstream ? 'Push' : 'Publish'}
      confirmDisabled={hasWarnings && !reviewed}
      onConfirm={() => onConfirm(hasWarnings && reviewed)}
      onClose={onClose}
    >
      <p>
        <Code>{preview.branch}</Code> → <Code>{destination}</Code>
        {!preview.remoteBranchExists && ' (new remote branch)'}
      </p>
      <p>
        {committing
          ? preview.commitsToPush > 0
            ? `Pushes the new commit and ${count(preview.commitsToPush, 'earlier commit')}.`
            : 'Pushes the new commit.'
          : `Pushes ${count(preview.commitsToPush, 'commit')}.`}{' '}
        Never forced.
      </p>
      {!preview.hasUpstream && onRemote && remotes && remotes.length > 1 && (
        <Field label="Remote">
          <select value={preview.remote} onChange={(e) => onRemote(e.target.value)} className={FIELD_INPUT_CLASS}>
            {remotes.map((remote) => (
              <option key={remote}>{remote}</option>
            ))}
          </select>
        </Field>
      )}
      {hasWarnings && (
        <Warning>
          <p className="font-semibold">
            {preview.secretScanFailed ? 'Could not check the outgoing commits for secrets' : 'Possible secrets in outgoing commits'}
          </p>
          {preview.secretWarnings.length > 0 && <FileNames files={preview.secretWarnings} />}
          <label className="flex cursor-pointer items-start gap-2">
            <input type="checkbox" checked={reviewed} onChange={(e) => setReviewed(e.target.checked)} className="mt-1" />
            <span>I checked this and want to push</span>
          </label>
        </Warning>
      )}
    </GitDialog>
  )
}

export function SyncDialog({ preview, onConfirm, onClose }: { preview: SyncPreview; onConfirm: () => void; onClose: () => void }) {
  if (preview.diverged) {
    return (
      <GitDialog title="Both sides changed" icon={RefreshCw} confirmLabel="Merge and push" onConfirm={onConfirm} onClose={onClose}>
        <p>
          This branch has {count(preview.outgoing, 'commit')} that <Code>{preview.upstream}</Code> does not have, and it has{' '}
          {count(preview.incoming, 'commit')} missing here.
        </p>
        <p>Sync merges them here, then pushes. With a conflict, the merge is undone and nothing is pushed.</p>
      </GitDialog>
    )
  }

  const steps = [
    preview.incoming > 0 ? `pull ${count(preview.incoming, 'commit')}` : null,
    preview.outgoing > 0 ? `push ${count(preview.outgoing, 'commit')}` : null,
  ].filter((step) => step !== null)

  return (
    <GitDialog title="Sync this branch?" icon={RefreshCw} confirmLabel="Sync" onConfirm={onConfirm} onClose={onClose}>
      <p>
        With <Code>{preview.upstream}</Code>: {steps.join(', then ')}.
      </p>
    </GitDialog>
  )
}

export function OpenMainDialog({
  base,
  folder,
  onConfirm,
  onClose,
}: {
  base: string
  folder: GitCheckout | null
  onConfirm: () => void
  onClose: () => void
}) {
  return (
    <GitDialog title={`Switch the main folder to ${base}?`} icon={GitBranch} confirmLabel={`Switch to ${base}`} onConfirm={onConfirm} onClose={onClose}>
      <p>
        No checkout has <Code>{base}</Code> open.
        {folder && (
          <>
            {' '}
            This switches <Code>{folder.path}</Code> from <Code>{folder.branch ?? 'a detached commit'}</Code>.
          </>
        )}
      </p>
      <p>It is refused with unsaved work or while an agent works there.</p>
    </GitDialog>
  )
}

/** Picks the remote branch to follow, and shows what that means before anything changes. */
export function TrackDialog({
  projectId,
  checkout,
  suggestion,
  current,
  onConfirm,
  onClose,
}: {
  projectId: string
  checkout: GitCheckout
  suggestion: string | null
  /** The upstream now, when this changes it. */
  current: string | null
  onConfirm: (preview: TrackPreview) => void
  onClose: () => void
}) {
  const [remotes, setRemotes] = useState<RemoteBranchInfo[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [picked, setPicked] = useState('')
  const [preview, setPreview] = useState<TrackPreview | null>(null)
  const suggested = remotes?.find((r) => r.name === suggestion) ?? remotes?.find((r) => r.shortName === checkout.branch)
  const value = picked || (suggested && suggested.name !== current ? suggested.name : '')
  const shown = preview?.remoteBranch === value ? preview : null

  useEffect(() => {
    let closed = false

    gitBranches(projectId)
      .then((list) => {
        if (!closed) {
          setRemotes(list.remote)
        }
      })
      .catch((e: unknown) => {
        if (!closed) {
          setError(apiErrorMessage(e, 'Could not list the remote branches.'))
        }
      })

    return () => {
      closed = true
    }
  }, [projectId])

  useEffect(() => {
    if (!value) {
      return undefined
    }

    let closed = false

    previewTrack(projectId, checkout.id, value)
      .then((next) => {
        if (!closed) {
          setPreview(next)
          setError(null)
        }
      })
      .catch((e: unknown) => {
        if (!closed) {
          setError(apiErrorMessage(e, 'Could not compare the branches.'))
        }
      })

    return () => {
      closed = true
    }
  }, [projectId, checkout.id, value])

  return (
    <GitDialog
      title={current ? 'Change the upstream' : 'Track a remote branch'}
      icon={Link2}
      confirmLabel={current ? 'Change upstream' : 'Track'}
      confirmDisabled={!shown || value === current}
      onConfirm={() => shown && onConfirm(shown)}
      onClose={onClose}
    >
      <p>
        <Code>{checkout.branch}</Code> pulls from and pushes to the branch you pick. No file changes, and nothing is pushed now.
      </p>
      {current && (
        <p>
          Now: <Code>{current}</Code>
        </p>
      )}
      {remotes?.length === 0 ? (
        <p>There are no remote branches yet. Fetch first, or publish this branch.</p>
      ) : (
        <Field label="Remote branch">
          <select
            value={value}
            disabled={!remotes}
            onChange={(e) => {
              setError(null)
              setPicked(e.target.value)
            }}
            className={`${FIELD_INPUT_CLASS} font-mono text-code`}
          >
            <option value="">{remotes ? 'Choose a branch' : 'Loading…'}</option>
            {remotes?.map((r) => (
              <option key={r.name} value={r.name}>
                {r.name}
              </option>
            ))}
          </select>
        </Field>
      )}
      {error ? (
        <CalmError message={error} />
      ) : (
        value && (
          <p role="status">
            {shown ? `${count(shown.ahead, 'commit')} to push, ${count(shown.behind, 'commit')} to pull.` : 'Comparing…'}
          </p>
        )
      )}
    </GitDialog>
  )
}

export function StopTrackingDialog({ branch, upstream, onConfirm, onClose }: {
  branch: string | null
  upstream: string
  onConfirm: () => void
  onClose: () => void
}) {
  return (
    <GitDialog title="Stop tracking the remote branch?" icon={Unlink} confirmLabel="Stop tracking" onConfirm={onConfirm} onClose={onClose}>
      <p>
        <Code>{branch}</Code> no longer follows <Code>{upstream}</Code>. Both keep all their commits.
      </p>
    </GitDialog>
  )
}

/** Asks before it undoes edits, and stays open with the reason when Git refuses. */
export function UndoDialog({ projectId, checkout, request, onClose }: {
  projectId: string
  checkout: GitCheckout
  request: UndoRequest
  onClose: () => void
}) {
  const { working, failure } = useCheckoutEntry(projectId, checkout.id)
  const [failed, setFailed] = useState(false)
  const { tracked, created, includeStaged } = request
  const files = [...tracked, ...created]

  const undo = async () => {
    setFailed(false)

    if (await undoChanges(projectId, checkout, request)) {
      onClose()
    } else {
      setFailed(true)
    }
  }

  return (
    <GitDialog
      title={files.length === 1 ? 'Undo the changes in this file?' : `Undo the changes in ${files.length} files?`}
      icon={Undo2}
      confirmLabel="Undo changes"
      confirmDisabled={working !== null}
      onConfirm={() => void undo()}
      onClose={onClose}
    >
      <p>
        {count(files.length, 'file')} in <Code>{checkout.name}</Code>:
      </p>
      <FileNames files={files} />
      {tracked.length > 0 && (
        <Warning>
          <p>
            {includeStaged ? 'All edits' : 'Unstaged edits'} in {count(tracked.length, 'tracked file')} are lost. This cannot be undone.{' '}
            {includeStaged ? 'Staged changes go too.' : 'Staged changes stay.'}
          </p>
        </Warning>
      )}
      {created.length > 0 && <p>{count(created.length, 'new file')} will move to {recycleBin}.</p>}
      {checkout.busy && <p>{checkout.busy} It can write these files again.</p>}
      {failed && failure && <CalmError message={failure.message} detail={failure.detail} />}
    </GitDialog>
  )
}

export function RemoveLockDialog({ checkout, age, onConfirm, onClose }: { checkout: GitCheckout; age: string; onConfirm: () => void; onClose: () => void }) {
  return (
    <GitDialog title="Remove the Git lock?" icon={LockOpen} confirmLabel="Remove lock" onConfirm={onConfirm} onClose={onClose}>
      <p>
        <Code>index.lock</Code> in <Code>{checkout.name}</Code> is {age} old. A stopped Git command can leave it behind.
      </p>
      <Warning>
        <p>First make sure that no Git command is running in this folder, for example a commit in a terminal or an editor.</p>
      </Warning>
    </GitDialog>
  )
}

export function RemoveWorktreeDialog({
  checkout,
  base,
  merged,
  onConfirm,
  onClose,
}: {
  checkout: GitCheckout
  base: string | null
  merged: boolean
  onConfirm: (deleteMergedBranch: boolean) => void
  onClose: () => void
}) {
  const [deleteBranch, setDeleteBranch] = useState(false)

  return (
    <GitDialog
      title="Remove this worktree?"
      icon={FolderMinus}
      confirmLabel="Remove worktree"
      onConfirm={() => onConfirm(deleteBranch)}
      onClose={onClose}
    >
      <dl className="grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1">
        <dt>Folder</dt>
        <dd>
          <Code>{checkout.path}</Code>
        </dd>
        <dt>Branch</dt>
        <dd>
          <Code>{checkout.branch ?? 'none (detached)'}</Code>
        </dd>
      </dl>
      <p>The folder is deleted from disk. It is refused with unsaved work or while something uses it.</p>
      {checkout.branch &&
        (merged ? (
          <label className="flex cursor-pointer items-start gap-2 text-foreground">
            <input type="checkbox" checked={deleteBranch} onChange={(e) => setDeleteBranch(e.target.checked)} className="mt-1" />
            <span>
              Also delete the branch. Its commits are in <Code>{base ?? 'the base branch'}</Code>.
            </span>
          </label>
        ) : (
          <p>The branch is kept, because it is not merged into {base ?? 'the base branch'}.</p>
        ))}
    </GitDialog>
  )
}

export function HistoryDialog({
  projectId,
  ticketId,
  revertBlocked,
  onRevert,
  onClose,
}: {
  projectId: string
  ticketId: string | null
  /** Why nothing can be reverted now. */
  revertBlocked: string | null
  onRevert: (commit: CommitInfo) => void
  onClose: () => void
}) {
  const [commits, setCommits] = useState<CommitInfo[] | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [confirming, setConfirming] = useState<string | null>(null)

  useEffect(() => {
    let closed = false

    gitListCommits(projectId, ticketId ?? undefined)
      .then((list) => {
        if (!closed) {
          setCommits(list)
        }
      })
      .catch((e: unknown) => {
        if (!closed) {
          setError(apiErrorMessage(e, 'Could not load the commits.'))
        }
      })

    return () => {
      closed = true
    }
  }, [projectId, ticketId])

  return (
    <GitDialog title="Recent commits" icon={History} onClose={onClose}>
      <p>Revert adds a new commit that undoes the old one. {revertBlocked}</p>
      {error ? (
        <CalmError message={error} />
      ) : !commits ? (
        <p className="flex items-center gap-2">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading commits…</span>
        </p>
      ) : commits.length === 0 ? (
        <p>No commits on this branch yet.</p>
      ) : (
        <ul className="flex flex-col divide-y divide-border">
          {commits.map((commit) => (
            <li key={commit.sha} className="flex flex-col gap-1.5 py-1.5">
              <div className="flex items-center gap-2">
                <code className="shrink-0 font-mono text-code">{commit.shortSha}</code>
                <span className="min-w-0 flex-1 truncate text-foreground" title={commit.subject}>
                  {commit.subject}
                </span>
                <Button
                  variant="secondary"
                  disabled={revertBlocked !== null || commit.isMerge}
                  title={commit.isMerge ? 'A merge commit cannot be reverted here' : undefined}
                  aria-label={confirming === commit.sha ? `Keep ${commit.shortSha}` : `Revert ${commit.shortSha}`}
                  onClick={() => setConfirming(confirming === commit.sha ? null : commit.sha)}
                  className="h-7 px-2.5 text-meta"
                >
                  {confirming === commit.sha ? 'Cancel' : 'Revert'}
                </Button>
              </div>
              {confirming === commit.sha && (
                <Button variant="primary" onClick={() => onRevert(commit)} className="h-7 self-start px-2.5 text-meta">
                  Yes, revert {commit.shortSha}
                </Button>
              )}
            </li>
          ))}
        </ul>
      )}
    </GitDialog>
  )
}
