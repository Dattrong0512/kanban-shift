import { useEffect, useMemo, useState, type KeyboardEvent } from 'react'
import { AlertTriangle, ArrowUp, CheckCircle2, GitCommitHorizontal, Loader2, RefreshCw, RotateCw, Upload } from 'lucide-react'
import { Button } from '../../components/Button'
import { Chip } from '../../components/Chip'
import { InlineCodeText } from '../../components/InlineCodeText'
import { ApiError } from '../../lib/api'
import {
  changedPaths,
  expandCommitPaths,
  gitCommit,
  gitDiff,
  gitFileDiff,
  gitPublishPreview,
  gitPush,
  type DiffMode,
  type DiffSummary,
  type FileChange,
  type FileDiff,
  type PublishPreview,
} from '../../lib/git'
import { commitDelivery, pushDelivery } from '../../lib/workflow'
import { CalmError } from '../../components/CalmError'
import { DiffView } from './DiffView'
import { useGitStatus, type GitStatusState } from './useGitStatus'

interface Props {
  projectId: string
  ticketId?: string
  running?: boolean
  git: GitStatusState
}

interface Failure {
  message: string
  detail?: string | null
  retry?: () => void
}

const KIND_LABEL: Record<FileChange['kind'], string> = {
  conflicted: 'Conflicts',
  staged: 'Staged',
  unstaged: 'Changes',
  untracked: 'Untracked',
}

function statusLetterTone(kind: FileChange['kind'], letter: string): string {
  if (kind === 'conflicted' || letter === 'D') {
    return 'text-danger'
  }

  if (kind === 'untracked' || letter === 'A') {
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

/** Changes tab (D26): working-tree files with commit selection, diff in two modes, commit and push. */
export function TicketChanges({ projectId, ticketId, branch, running }: { projectId: string; ticketId: string; branch: string; running: boolean }) {
  const git = useGitStatus(projectId, null, ticketId)

  return (
    <>
      <div className="flex items-center gap-2 border-b border-border bg-surface px-3 py-2 text-[12px]">
        <span className="min-w-0 flex-1 truncate font-mono text-[12.5px] text-foreground" title={branch}>
          {branch}
        </span>
        {running && (
          <Chip tone="warning" icon={Loader2} spin className="text-[12px]">
            Step running
          </Chip>
        )}
        <button
          type="button"
          onClick={git.refresh}
          aria-label="Refresh changes"
          title="Refresh changes"
          className="inline-flex h-8 shrink-0 cursor-pointer items-center gap-1.5 rounded-pill border border-border bg-card px-3 text-[12px] font-medium text-foreground shadow-card transition-colors duration-150 ease-out hover:bg-muted"
        >
          <RefreshCw aria-hidden="true" className="size-3.5 text-muted-foreground" />
          <span>Refresh</span>
        </button>
      </div>
      <ChangesPanel projectId={projectId} ticketId={ticketId} git={git} running={running} />
    </>
  )
}

export function ChangesPanel({ projectId, git, ticketId, running }: Props) {
  const { status, error: statusError, version, refresh } = git
  const [mode, setMode] = useState<DiffMode>('current')
  const [baseRef, setBaseRef] = useState('')
  const [summary, setSummary] = useState<DiffSummary | null>(null)
  const [selectedFile, setSelectedFile] = useState<string | null>(null)
  const [fileDiff, setFileDiff] = useState<FileDiff | null>(null)
  const [excluded, setExcluded] = useState<Set<string>>(new Set())
  const [message, setMessage] = useState('')
  const [busy, setBusy] = useState<'commit' | 'preview' | 'push' | null>(null)
  const [failure, setFailure] = useState<Failure | null>(null)
  const [notice, setNotice] = useState<string | null>(null)
  const [preview, setPreview] = useState<PublishPreview | null>(null)
  const [secretsReviewed, setSecretsReviewed] = useState(false)
  const [retryTick, setRetryTick] = useState(0)

  const paths = useMemo(() => (status ? changedPaths(status) : []), [status])
  const selected = paths.filter((p) => !excluded.has(p))

  // A file that was just committed (or reverted) leaves the working-tree list: stop showing its diff.
  const openFile = mode === 'current' && selectedFile !== null && !paths.includes(selectedFile) ? null : selectedFile

  // Base mode: list of everything the branch changes vs. the merge base.
  useEffect(() => {
    if (mode !== 'base') {
      return
    }

    let cancelled = false

    gitDiff(projectId, 'base', baseRef.trim() || undefined, ticketId)
      .then((s) => {
        if (!cancelled) {
          setSummary(s)
          setFailure(null)
        }
      })
      .catch((e: unknown) => {
        if (!cancelled) {
          setSummary(null)
          setFailure(toFailure(e, 'Could not compute the diff.', () => setRetryTick((t) => t + 1)))
        }
      })

    return () => {
      cancelled = true
    }
  }, [projectId, ticketId, mode, baseRef, version, retryTick])

  // Diff of the selected file; reloads when the working tree changes.
  useEffect(() => {
    if (!selectedFile) {
      return
    }

    let cancelled = false

    gitFileDiff(projectId, mode, selectedFile, baseRef.trim() || undefined, ticketId)
      .then((d) => {
        if (!cancelled) {
          setFileDiff(d)
        }
      })
      .catch((e: unknown) => {
        if (!cancelled) {
          setFailure(toFailure(e, 'Could not read the file diff.', () => setRetryTick((t) => t + 1)))
          setFileDiff(null)
        }
      })

    return () => {
      cancelled = true
    }
  }, [projectId, ticketId, mode, baseRef, selectedFile, version, retryTick])

  const toggle = (path: string) => {
    setExcluded((prev) => {
      const next = new Set(prev)

      if (next.has(path)) {
        next.delete(path)
      } else {
        next.add(path)
      }

      return next
    })
  }

  const commit = async () => {
    if (running || busy || !message.trim() || selected.length === 0) {
      return
    }

    setBusy('commit')
    setFailure(null)
    setNotice(null)

    try {
      const pathsToCommit = status ? expandCommitPaths(status, selected) : selected
      const result = ticketId ? await commitDelivery(ticketId, message, pathsToCommit) : await gitCommit(projectId, message, pathsToCommit)
      setMessage('')
      setExcluded(new Set())
      setNotice(`Committed ${result.sha?.slice(0, 7)} — ${message.trim().split('\n')[0]}`)
      refresh()
    } catch (e) {
      setFailure(toFailure(e, 'The commit failed.', () => void commit()))
    } finally {
      setBusy(null)
    }
  }

  const startPush = async () => {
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

  const hasRemote = status.hasRemote !== false
  const hasPushableCommits = !running && status.branch !== null && status.hasCommits && (status.upstream === null || status.ahead > 0)
  const canPush = hasRemote && hasPushableCommits
  const noRemoteBlocked = !hasRemote && hasPushableCommits
  const hasFiles = paths.length > 0
  const showFooter = Boolean(failure || notice || preview || hasFiles || canPush || noRemoteBlocked)

  return (
    <div className="flex min-h-0 flex-1 flex-col bg-surface">
      <div className="flex flex-wrap items-center gap-2 border-b border-border bg-surface px-3 py-2">
        <div role="radiogroup" aria-label="Diff mode" className="inline-flex items-center rounded-pill border border-border bg-muted p-0.5">
          {(['current', 'base'] as const).map((m) => (
            <button
              key={m}
              type="button"
              role="radio"
              aria-checked={mode === m}
              onClick={() => setMode(m)}
              className={`h-7 cursor-pointer rounded-pill border px-2.5 text-[12px] transition-colors duration-150 ease-out ${
                mode === m
                  ? 'border-primary bg-card font-semibold text-foreground shadow-card'
                  : 'border-transparent text-muted-foreground hover:text-foreground'
              }`}
            >
              {m === 'current' ? 'Working tree' : 'Branch vs base'}
            </button>
          ))}
        </div>
        {mode === 'base' && (
          <>
            <label htmlFor="diff-base" className="sr-only">
              Base branch
            </label>
            <input
              id="diff-base"
              value={baseRef}
              onChange={(e) => setBaseRef(e.target.value)}
              placeholder={summary?.baseRef ?? 'main'}
              spellCheck={false}
              className="h-8 w-36 rounded-input border border-input bg-card px-2.5 font-mono text-[12.5px] text-foreground placeholder:text-muted-foreground"
            />
          </>
        )}
      </div>

      <div className="max-h-[38%] min-h-[84px] overflow-y-auto border-b border-border bg-surface">
        {mode === 'current' ? (
          <WorkingTreeList
            files={status.files}
            excluded={excluded}
            selectedFile={selectedFile}
            selectedCount={selected.length}
            totalCount={paths.length}
            onToggle={toggle}
            onOpen={setSelectedFile}
            onToggleAll={(all) => setExcluded(all ? new Set() : new Set(paths))}
            allSelected={selected.length === paths.length && paths.length > 0}
          />
        ) : (
          <BaseList summary={summary} selectedFile={selectedFile} onOpen={setSelectedFile} />
        )}
      </div>

      <div className="min-h-0 flex-1 overflow-auto bg-surface">
        {openFile && fileDiff && fileDiff.path === openFile ? (
          <DiffView diff={fileDiff} />
        ) : (
          <p className="p-4 text-[13px] text-muted-foreground">{openFile ? 'Loading diff…' : 'Select a file to see its diff.'}</p>
        )}
      </div>

      {showFooter && (
        <div className="sticky bottom-0 z-10 flex shrink-0 flex-col gap-2 border-t border-border bg-surface p-3">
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
              {hasFiles && (
                <>
                  <label htmlFor="commit-message" className="sr-only">
                    Commit message
                  </label>
                  <textarea
                    id="commit-message"
                    value={message}
                    onChange={(e) => setMessage(e.target.value)}
                    onKeyDown={onMessageKey}
                    rows={2}
                    placeholder="Commit message (Ctrl+Enter to commit)"
                    className="resize-y rounded-input border border-input bg-card px-3 py-2 text-[13px] text-foreground placeholder:text-muted-foreground"
                  />
                </>
              )}

              {(selected.length > 0 || canPush || noRemoteBlocked) && (
                <div className="flex items-center gap-2">
                  {selected.length > 0 && (
                    <Button
                      variant="primary"
                      onClick={() => void commit()}
                      disabled={running || busy !== null || !message.trim()}
                      className="flex-1"
                    >
                      {busy === 'commit' ? (
                        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                      ) : (
                        <GitCommitHorizontal aria-hidden="true" className="size-4" />
                      )}
                      <span>
                        Commit {selected.length} file{selected.length === 1 ? '' : 's'}
                      </span>
                    </Button>
                  )}
                  {(canPush || selected.length > 0 || noRemoteBlocked) && (
                    <Button
                      variant={selected.length === 0 ? 'primary' : 'secondary'}
                      onClick={() => void startPush()}
                      disabled={busy !== null || !canPush}
                      title={
                        !hasRemote
                          ? 'No remote configured for this repository'
                          : status.upstream
                            ? `Push to ${status.upstream}`
                            : 'Publish branch'
                      }
                      className={selected.length === 0 ? 'flex-1' : undefined}
                    >
                      {busy === 'preview' ? (
                        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                      ) : (
                        <Upload aria-hidden="true" className="size-4" />
                      )}
                      <span>{status.upstream ? `Push${status.ahead > 0 ? ` (${status.ahead})` : ''}` : 'Publish'}</span>
                    </Button>
                  )}
                </div>
              )}

              {noRemoteBlocked && (
                <p className="flex flex-wrap items-center gap-1.5 text-[12px] text-muted-foreground">
                  <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
                  <span>
                    <InlineCodeText text="No remote configured. Add one with `git remote add origin <url>`." />
                  </span>
                </p>
              )}

              {hasFiles && selected.length === 0 && !canPush && (
                <p className="text-[12px] text-muted-foreground">Select at least one file to commit.</p>
              )}
            </>
          )}
        </div>
      )}
    </div>
  )
}

function WorkingTreeList(props: {
  files: FileChange[]
  excluded: Set<string>
  selectedFile: string | null
  selectedCount: number
  totalCount: number
  allSelected: boolean
  onToggle: (path: string) => void
  onToggleAll: (all: boolean) => void
  onOpen: (path: string) => void
}) {
  const { files, excluded, selectedFile, selectedCount, totalCount, allSelected, onToggle, onToggleAll, onOpen } = props

  if (files.length === 0) {
    return (
      <p className="flex items-center gap-2 p-3 text-[13px] text-muted-foreground">
        <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
        <span>Working tree is clean.</span>
      </p>
    )
  }

  const groups = (['conflicted', 'staged', 'unstaged', 'untracked'] as const)
    .map((kind) => ({ kind, items: files.filter((f) => f.kind === kind) }))
    .filter((g) => g.items.length > 0)

  return (
    <div className="py-1">
      <label className="flex cursor-pointer items-center gap-2 px-3 py-1 text-[12px] text-muted-foreground">
        <input type="checkbox" checked={allSelected} onChange={(e) => onToggleAll(e.target.checked)} />
        <span>
          Select all for commit ({selectedCount}/{totalCount})
        </span>
      </label>
      {groups.map((g) => (
        <section key={g.kind} aria-label={KIND_LABEL[g.kind]} className="pt-1">
          <h3 className="px-3 pb-0.5 text-[13px] font-semibold text-muted-foreground">
            {KIND_LABEL[g.kind]} · {g.items.length}
          </h3>
          <ul>
            {g.items.map((f) => {
              const letter = g.kind === 'staged' ? f.indexStatus : g.kind === 'untracked' ? 'U' : f.worktreeStatus
              const isSelected = selectedFile === f.path

              return (
                <li
                  key={`${g.kind}:${f.path}`}
                  className={`flex items-center gap-2 px-3 transition-colors duration-150 ease-out hover:bg-muted/60 ${
                    isSelected ? 'bg-muted text-foreground' : 'text-foreground'
                  }`}
                >
                  <input
                    type="checkbox"
                    aria-label={`Include ${f.path} in commit`}
                    checked={!excluded.has(f.path)}
                    onChange={() => onToggle(f.path)}
                  />
                  <button
                    type="button"
                    onClick={() => onOpen(f.path)}
                    aria-current={isSelected ? 'true' : undefined}
                    className="flex min-w-0 flex-1 cursor-pointer items-center gap-2 py-1 text-left"
                  >
                    <span className={`w-4 shrink-0 font-mono text-[12.5px] font-medium ${statusLetterTone(g.kind, letter)}`}>{letter}</span>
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
      ))}
    </div>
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
                onClick={() => onOpen(p)}
                aria-current={isSelected ? 'true' : undefined}
                className="flex w-full cursor-pointer items-center gap-2 px-3 py-1 text-left"
              >
                <span className="w-4 shrink-0 font-mono text-[12.5px] font-medium text-success">U</span>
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
