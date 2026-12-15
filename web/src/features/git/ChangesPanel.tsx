import { useEffect, useMemo, useState, type KeyboardEvent } from 'react'
import { AlertTriangle, ArrowUp, Check, GitCommitHorizontal, Loader2, Upload, XCircle } from 'lucide-react'
import { ApiError } from '../../lib/api'
import {
  changedPaths,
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
import { DiffView } from './DiffView'
import { commitDelivery, pushDelivery } from '../../lib/workflow'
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
}

const KIND_LABEL: Record<FileChange['kind'], string> = {
  conflicted: 'Conflicts',
  staged: 'Staged',
  unstaged: 'Changes',
  untracked: 'Untracked',
}

function toFailure(e: unknown, fallback: string): Failure {
  if (e instanceof ApiError) {
    return { message: e.message, detail: e.detail }
  }

  return { message: fallback }
}

/** Changes tab (plan §13, D26): working-tree files with commit selection, diff in two modes, commit and push. */
export function TicketChanges({ projectId, ticketId, branch, running }: { projectId: string; ticketId: string; branch: string; running: boolean }) {
  const git = useGitStatus(projectId, null, ticketId)

  return (
    <>
      <div className="flex items-center gap-2 border-b border-border px-3 py-2 text-[12px]">
        <span className="min-w-0 flex-1 truncate font-mono" title={branch}>{branch}</span>
        {running && <span className="text-warning">Step running</span>}
        <button type="button" onClick={git.refresh} className="rounded-card border border-border px-2 py-1">Refresh changes</button>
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
          setFailure(toFailure(e, 'Could not compute the diff.'))
        }
      })

    return () => {
      cancelled = true
    }
  }, [projectId, ticketId, mode, baseRef, version])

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
          setFailure(toFailure(e, 'Could not read the file diff.'))
          setFileDiff(null)
        }
      })

    return () => {
      cancelled = true
    }
  }, [projectId, ticketId, mode, baseRef, selectedFile, version])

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
      const result = ticketId ? await commitDelivery(ticketId, message, selected) : await gitCommit(projectId, message, selected)
      setMessage('')
      setExcluded(new Set())
      setNotice(`Committed ${result.sha?.slice(0, 7)} — ${message.trim().split('\n')[0]}`)
      refresh()
    } catch (e) {
      setFailure(toFailure(e, 'The commit failed.'))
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
      setFailure(toFailure(e, 'Could not prepare the push.'))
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
      const acknowledged = preview.secretWarnings.length > 0 && secretsReviewed
      if (ticketId) {
        await pushDelivery(ticketId, acknowledged)
      } else {
        await gitPush(projectId, acknowledged)
      }
      setPreview(null)
      setNotice(`Pushed ${preview.branch} to ${preview.remote}.`)
      refresh()
    } catch (e) {
      setFailure(toFailure(e, 'The push failed.'))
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
    return <p className="p-3 text-danger">{statusError}</p>
  }

  if (!status) {
    return (
      <p className="flex items-center gap-2 p-3 text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin" /> Reading Git status…
      </p>
    )
  }

  const canPush = !running && status.branch !== null && status.hasCommits && (status.upstream === null || status.ahead > 0)

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <div className="flex items-center gap-2 border-b border-border px-3 py-2">
        <div role="radiogroup" aria-label="Diff mode" className="inline-flex rounded-card border border-border p-0.5">
          {(['current', 'base'] as const).map((m) => (
            <button
              key={m}
              type="button"
              role="radio"
              aria-checked={mode === m}
              onClick={() => setMode(m)}
              className={`h-6 rounded-[4px] px-2 text-[12px] ${mode === m ? 'bg-muted font-semibold text-foreground' : 'text-muted-foreground'}`}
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
              className="h-7 w-32 rounded-card border border-border bg-background px-2 font-mono text-[12px]"
            />
          </>
        )}
      </div>

      <div className="max-h-[45%] min-h-[96px] overflow-y-auto border-b border-border">
        {mode === 'current' ? (
          <WorkingTreeList
            files={status.files}
            excluded={excluded}
            selectedFile={selectedFile}
            onToggle={toggle}
            onOpen={setSelectedFile}
            onToggleAll={(all) => setExcluded(all ? new Set() : new Set(paths))}
            allSelected={selected.length === paths.length && paths.length > 0}
          />
        ) : (
          <BaseList summary={summary} selectedFile={selectedFile} onOpen={setSelectedFile} />
        )}
      </div>

      <div className="min-h-0 flex-1 overflow-auto">
        {openFile && fileDiff && fileDiff.path === openFile ? (
          <DiffView diff={fileDiff} />
        ) : (
          <p className="p-3 text-muted-foreground">{openFile ? 'Loading diff…' : 'Select a file to see its diff.'}</p>
        )}
      </div>

      <div className="flex flex-col gap-2 border-t border-border p-3">
        {failure && (
          <div role="alert" className="rounded-card border border-danger/50 bg-danger/10 p-2 text-danger">
            <p className="flex items-center gap-1">
              <XCircle aria-hidden="true" className="size-4 shrink-0" /> {failure.message}
            </p>
            {failure.detail && (
              <pre className="mt-1 max-h-32 overflow-auto whitespace-pre-wrap font-mono text-[12px] text-foreground">{failure.detail}</pre>
            )}
          </div>
        )}
        {notice && (
          <p role="status" className="flex items-center gap-1 text-success">
            <Check aria-hidden="true" className="size-4" /> {notice}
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
              className="resize-y rounded-card border border-border bg-background px-2 py-1"
            />
            <div className="flex gap-2">
              <button
                type="button"
                onClick={() => void commit()}
                disabled={running || busy !== null || !message.trim() || selected.length === 0}
                className="inline-flex h-8 flex-1 items-center justify-center gap-1.5 rounded-card bg-primary font-semibold text-primary-foreground disabled:opacity-50"
              >
                {busy === 'commit' ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin" />
                ) : (
                  <GitCommitHorizontal aria-hidden="true" className="size-4" />
                )}
                Commit {selected.length} file{selected.length === 1 ? '' : 's'}
              </button>
              <button
                type="button"
                onClick={() => void startPush()}
                disabled={busy !== null || !canPush}
                title={status.upstream ? `Push to ${status.upstream}` : 'Publish branch'}
                className="inline-flex h-8 items-center gap-1.5 rounded-card border border-border px-3 font-semibold disabled:opacity-50"
              >
                {busy === 'preview' ? <Loader2 aria-hidden="true" className="size-4 animate-spin" /> : <Upload aria-hidden="true" className="size-4" />}
                {status.upstream ? `Push${status.ahead > 0 ? ` (${status.ahead})` : ''}` : 'Publish'}
              </button>
            </div>
          </>
        )}
      </div>
    </div>
  )
}

function WorkingTreeList(props: {
  files: FileChange[]
  excluded: Set<string>
  selectedFile: string | null
  allSelected: boolean
  onToggle: (path: string) => void
  onToggleAll: (all: boolean) => void
  onOpen: (path: string) => void
}) {
  const { files, excluded, selectedFile, allSelected, onToggle, onToggleAll, onOpen } = props

  if (files.length === 0) {
    return (
      <p className="flex items-center gap-1 p-3 text-muted-foreground">
        <Check aria-hidden="true" className="size-4 text-success" /> Working tree is clean.
      </p>
    )
  }

  const groups = (['conflicted', 'staged', 'unstaged', 'untracked'] as const)
    .map((kind) => ({ kind, items: files.filter((f) => f.kind === kind) }))
    .filter((g) => g.items.length > 0)

  return (
    <div>
      <label className="flex items-center gap-2 px-3 py-1.5 text-[12px] text-muted-foreground">
        <input type="checkbox" checked={allSelected} onChange={(e) => onToggleAll(e.target.checked)} />
        Select all for commit
      </label>
      {groups.map((g) => (
        <section key={g.kind} aria-label={KIND_LABEL[g.kind]}>
          <h3 className="px-3 pt-1 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">
            {KIND_LABEL[g.kind]} ({g.items.length})
          </h3>
          <ul>
            {g.items.map((f) => {
              const letter = g.kind === 'staged' ? f.indexStatus : g.kind === 'untracked' ? 'U' : f.worktreeStatus

              return (
                <li key={`${g.kind}:${f.path}`} className={`flex items-center gap-2 px-3 ${selectedFile === f.path ? 'bg-muted' : ''}`}>
                  <input
                    type="checkbox"
                    aria-label={`Include ${f.path} in commit`}
                    checked={!excluded.has(f.path)}
                    onChange={() => onToggle(f.path)}
                  />
                  <button type="button" onClick={() => onOpen(f.path)} className="flex min-w-0 flex-1 items-center gap-2 py-1 text-left">
                    <span className={`w-4 shrink-0 font-mono text-[12px] ${g.kind === 'conflicted' ? 'text-danger' : 'text-muted-foreground'}`}>
                      {letter}
                    </span>
                    <span className="truncate font-mono text-[12px]" title={f.originalPath ? `${f.originalPath} → ${f.path}` : f.path}>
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
    return <p className="p-3 text-muted-foreground">Computing diff…</p>
  }

  if (summary.files.length === 0 && summary.untracked.length === 0) {
    return <p className="p-3 text-muted-foreground">No differences from {summary.baseRef}.</p>
  }

  return (
    <div>
      <p className="px-3 py-1.5 text-[12px] text-muted-foreground">
        vs <code className="font-mono">{summary.baseRef}</code>
        {summary.mergeBase && <span className="font-mono"> (merge-base {summary.mergeBase.slice(0, 7)})</span>}
      </p>
      <ul>
        {summary.files.map((f) => (
          <li key={f.path} className={selectedFile === f.path ? 'bg-muted' : ''}>
            <button type="button" onClick={() => onOpen(f.path)} className="flex w-full items-center gap-2 px-3 py-1 text-left">
              <span className="w-4 shrink-0 font-mono text-[12px] text-muted-foreground">{f.status}</span>
              <span className="min-w-0 flex-1 truncate font-mono text-[12px]">{f.path}</span>
              {f.binary ? (
                <span className="text-[12px] text-muted-foreground">binary</span>
              ) : (
                <span className="font-mono text-[12px]">
                  <span className="text-success">+{f.additions}</span> <span className="text-danger">−{f.deletions}</span>
                </span>
              )}
            </button>
          </li>
        ))}
        {summary.untracked.map((p) => (
          <li key={`u:${p}`} className={selectedFile === p ? 'bg-muted' : ''}>
            <button type="button" onClick={() => onOpen(p)} className="flex w-full items-center gap-2 px-3 py-1 text-left">
              <span className="w-4 shrink-0 font-mono text-[12px] text-muted-foreground">U</span>
              <span className="min-w-0 flex-1 truncate font-mono text-[12px]">{p}</span>
              <span className="text-[12px] text-muted-foreground">untracked</span>
            </button>
          </li>
        ))}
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
  const blocked = preview.secretWarnings.length > 0 && !reviewed

  return (
    <div role="alertdialog" aria-labelledby="push-title" className="flex flex-col gap-2 rounded-card border border-border bg-background p-3">
      <h3 id="push-title" className="flex items-center gap-1 font-semibold">
        <ArrowUp aria-hidden="true" className="size-4" />
        {preview.hasUpstream ? 'Push' : 'Publish branch'} — {preview.commitsToPush} commit{preview.commitsToPush === 1 ? '' : 's'}
      </h3>
      <code className="rounded-badge bg-muted px-2 py-1 font-mono text-[12px]">{preview.command}</code>
      <p className="text-[12px] text-muted-foreground">Never forced. If the remote has new commits, the push is rejected.</p>
      {preview.secretWarnings.length > 0 && (
        <div className="rounded-card border border-warning/50 bg-warning/10 p-2 text-warning">
          <p className="flex items-center gap-1 font-semibold">
            <AlertTriangle aria-hidden="true" className="size-4" /> Possible secrets in outgoing commits
          </p>
          <ul className="mt-1 list-disc pl-5 font-mono text-[12px] text-foreground">
            {preview.secretWarnings.map((w) => (
              <li key={w}>{w}</li>
            ))}
          </ul>
          <label className="mt-1 flex items-center gap-2 text-foreground">
            <input type="checkbox" checked={reviewed} onChange={(e) => onReviewed(e.target.checked)} />
            I reviewed these and they are not real secrets
          </label>
        </div>
      )}
      <div className="flex justify-end gap-2">
        <button type="button" onClick={onCancel} className="h-8 rounded-card border border-border px-3">
          Cancel
        </button>
        <button
          type="button"
          onClick={onConfirm}
          disabled={busy || blocked}
          className="inline-flex h-8 items-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground disabled:opacity-50"
        >
          {busy && <Loader2 aria-hidden="true" className="size-4 animate-spin" />}
          {preview.hasUpstream ? 'Push' : 'Publish'}
        </button>
      </div>
    </div>
  )
}
