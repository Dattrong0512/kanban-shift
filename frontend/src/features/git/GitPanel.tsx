import { memo, useCallback, useEffect, useId, useState, type KeyboardEvent, type ReactNode } from 'react'
import {
  AlertTriangle,
  ArrowDown,
  ArrowRight,
  ArrowUp,
  CheckCircle2,
  ChevronDown,
  CloudDownload,
  FolderMinus,
  FolderX,
  GitBranch,
  GitCommitHorizontal,
  GitMerge,
  GitPullRequestArrow,
  History,
  Info,
  Link2,
  Loader2,
  MoreHorizontal,
  RefreshCw,
  RotateCw,
  Sparkles,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { refreshWorkflowCards } from '../board/useWorkflowCards'
import {
  commitCheckout,
  fetchCheckout,
  openMain,
  previewPush,
  previewQuickMerge,
  previewSync,
  pullCheckout,
  pushCheckout,
  quickMerge,
  removeCheckout,
  syncCheckout,
  trackBranch,
  updateFromBase,
  type ActionState,
  type CheckoutAction,
  type CheckoutState,
  type GitCheckout,
  type QuickMergePreview,
  type SyncPreview,
} from './checkoutApi'
import {
  applyCheckoutState,
  changeStage,
  getCommitDraft,
  refreshCheckout,
  refreshCheckoutDiffs,
  refreshCheckoutList,
  reportInCheckout,
  runInCheckout,
  selectCheckout,
  setCheckoutList,
  setCommitDraft,
  useCheckoutEntry,
  useCheckoutList,
  useCommitDraft,
  type CheckoutView,
  type CheckoutWork,
} from './checkoutStore'
import { useActiveFileInView, useWorkspaceChanges } from './diffStore'
import { HistoryDialog, MergeDialog, OpenMainDialog, PushDialog, RemoveWorktreeDialog, SyncDialog, TrackDialog } from './GitDialogs'
import { GitFileList } from './GitFileList'
import { GitMenu, type GitMenuItem } from './GitMenu'
import { changedPaths, gitGenerateCommitMessage, gitRevertCommit, type CommitInfo, type DiffMode, type PublishPreview } from './gitApi'

type CommitScope = 'staged' | 'all'

type OpenDialog =
  | { kind: 'push'; preview: PublishPreview; scope: CommitScope | null }
  | { kind: 'sync'; preview: SyncPreview }
  | { kind: 'merge'; preview: QuickMergePreview }
  | { kind: 'openMain' | 'track' | 'removeWorktree' | 'history' }

const WORKING_TEXT: Record<CheckoutWork, string> = {
  preview: 'Checking…',
  generate: 'Writing a message…',
  stage: 'Updating the staged files…',
  commit: 'Committing…',
  push: 'Pushing…',
  fetch: 'Fetching…',
  pull: 'Pulling…',
  sync: 'Syncing…',
  track: 'Setting the upstream…',
  merge: 'Merging…',
  updateFromBase: 'Updating from the base…',
  openMain: 'Switching the main folder…',
  removeWorktree: 'Removing the worktree…',
  revert: 'Reverting…',
}

const shortSha = (sha: string) => sha.slice(0, 7)

/** What to call a checkout: the ticket it belongs to, "Main" for the base branch, else its folder. */
export function checkoutLabel(checkout: GitCheckout): string {
  return checkout.ticketKey ?? (checkout.holdsBase ? 'Main' : checkout.primary ? 'Main folder' : checkout.name)
}

function optionText(checkout: GitCheckout, own: boolean): string {
  const marks = [own ? 'this ticket' : null, checkout.missing ? 'folder missing' : checkout.busy ? 'in use' : null].filter(Boolean)
  return `${checkoutLabel(checkout)} · ${checkout.branch ?? 'detached'}${marks.length > 0 ? ` (${marks.join(', ')})` : ''}`
}

export interface GitPanelProps {
  projectId: string
  projectName: string | null
  ticketId: string
  view: CheckoutView
  /** Moves the less used toolbar buttons into More. */
  narrow: boolean
  onSelectFile: (path: string, mode: DiffMode) => void
}

/** Git Changes: one checkout with its branch, remote, commit box and changed files. Nothing here runs without a click (D26). */
export const GitPanel = memo(function GitPanel({ projectId, projectName, ticketId, view, narrow, onSelectFile }: GitPanelProps) {
  const { list, error } = useCheckoutList(projectId)
  const { checkout } = view

  return (
    <section aria-label="Git changes" className="flex min-h-full flex-col">
      <header className="flex h-9 shrink-0 items-center gap-2 border-b border-border px-3">
        <h2 className="shrink-0 text-ui font-semibold text-foreground">Git changes</h2>
        <span className="ml-auto min-w-0 truncate text-meta text-muted-foreground" title={projectName ?? undefined}>
          {projectName}
        </span>
      </header>

      {!list ? (
        error ? (
          <div className="p-3">
            <CalmError message={error} actionLabel="Retry" actionIcon={RotateCw} onAction={() => void refreshCheckoutList(projectId)} />
          </div>
        ) : (
          <Loading>Reading the checkouts…</Loading>
        )
      ) : !checkout ? (
        <p className="p-3 text-ui text-muted-foreground">Git lists no checkouts of this project.</p>
      ) : (
        <CheckoutPanel
          key={checkout.id}
          projectId={projectId}
          ticketId={ticketId}
          list={list}
          checkout={checkout}
          view={view}
          narrow={narrow}
          onSelectFile={onSelectFile}
        />
      )}
    </section>
  )
})

function Loading({ children }: { children: ReactNode }) {
  return (
    <p className="flex items-center gap-2 p-3 text-ui text-muted-foreground">
      <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin motion-reduce:animate-none" />
      <span>{children}</span>
    </p>
  )
}

interface CheckoutPanelProps extends Omit<GitPanelProps, 'projectName'> {
  list: readonly GitCheckout[]
  checkout: GitCheckout
}

/** Everything about one checkout. It is mounted per checkout, so an answer for another one cannot open a dialog here. */
function CheckoutPanel({ projectId, ticketId, list, checkout, view, narrow, onSelectFile }: CheckoutPanelProps) {
  const { state, loadError, working, notice, failure } = useCheckoutEntry(projectId, checkout.id)
  const draft = useCommitDraft(projectId, checkout.id)
  const activePath = useActiveFileInView(view.diffKey)
  const diff = useWorkspaceChanges(view.diffKey)
  const [dialog, setDialog] = useState<OpenDialog | null>(null)
  /** The last button that could not run. Its reason goes away when the checkout changes. */
  const [blocked, setBlocked] = useState<{ action: ActionState; at: CheckoutState | null } | null>(null)
  const messageId = useId()

  useEffect(() => {
    void refreshCheckout(projectId, checkout.id)
  }, [projectId, checkout.id])

  const main = list.find((c) => c.holdsBase) ?? null
  const base = state?.base ?? main?.branch ?? null
  const status = state?.status ?? null
  const files = status?.files ?? []
  const stagedCount = files.filter((f) => f.kind === 'staged').length
  const allCount = status ? changedPaths(status).length : 0
  const destination = state?.upstream && !state.upstream.gone ? state.upstream.name : (state?.publishTo ?? null)
  const message = draft.trim()
  /** The existing message and history routes know the project folder and the workspaces of tickets. */
  const hasTextRoutes = checkout.primary || checkout.ticketId !== null

  const run = <T,>(name: CheckoutWork, fallback: string, work: () => Promise<T>) => {
    setBlocked(null)
    return runInCheckout(projectId, checkout.id, name, fallback, work)
  }

  const report = (text: string) => reportInCheckout(projectId, checkout.id, { notice: text })

  const apply = (next: CheckoutState) => {
    applyCheckoutState(projectId, next)
    refreshCheckoutDiffs(projectId, next.checkout)
    void refreshCheckoutList(projectId)
  }

  const change = (name: CheckoutWork, fallback: string, request: () => Promise<CheckoutState>, done: string) =>
    run(name, fallback, async () => {
      apply(await request())
      report(done)
    })

  const startPush = (scope: CommitScope | null) =>
    run('preview', 'Could not prepare the push.', async () => {
      setDialog({ kind: 'push', preview: await previewPush(projectId, checkout.id), scope })
    })

  const push = (preview: PublishPreview, acknowledgeSecrets: boolean) =>
    change(
      'push',
      'The push failed.',
      () => pushCheckout(projectId, checkout.id, { acknowledgeSecrets, previewToken: preview.previewToken ?? null }),
      `Pushed to ${destination ?? `${preview.remote}/${preview.branch}`}.`,
    )

  const commit = (scope: CommitScope, pushWith: { acknowledgeSecrets: boolean; previewToken: string | null } | null) =>
    run('commit', 'The commit failed.', async () => {
      const result = await commitCheckout(projectId, checkout.id, { message, scope, push: pushWith !== null, ...pushWith })

      // Keep what was typed while the commit was running.
      if (getCommitDraft(projectId, checkout.id).trim() === message) {
        setCommitDraft(projectId, checkout.id, '')
      }

      apply(result.state)
      reportInCheckout(projectId, checkout.id, {
        notice: `Committed ${shortSha(result.sha)}${pushWith && !result.pushError ? ` and pushed to ${destination}` : ''}.`,
        failure: result.pushError ? { message: `The push failed: ${result.pushError}`, detail: null, retryPush: true } : null,
      })
    })

  const startSync = () =>
    run('preview', 'Could not check the upstream.', async () => {
      const preview = await previewSync(projectId, checkout.id)
      void refreshCheckout(projectId, checkout.id)

      if (preview.incoming === 0 && preview.outgoing === 0) {
        report(`Already in sync with ${preview.upstream}.`)
      } else {
        setDialog({ kind: 'sync', preview })
      }
    })

  const merge = (preview: QuickMergePreview, allowMergeCommit: boolean) =>
    change(
      'merge',
      'The merge failed.',
      () => quickMerge(projectId, checkout.id, { token: preview.token, allowMergeCommit }),
      `Merged ${preview.sourceBranch} into ${preview.targetBranch}. Not pushed.`,
    )

  const startMerge = async () => {
    const preview = await run('preview', 'Could not check the merge.', () => previewQuickMerge(projectId, checkout.id))

    if (!preview) {
      return
    }

    if (preview.alreadyUpToDate) {
      report(`${preview.targetBranch} already has everything from ${preview.sourceBranch}.`)
    } else if (preview.fastForward && preview.canMerge) {
      await merge(preview, false)
    } else {
      setDialog({ kind: 'merge', preview })
    }
  }

  const switchToMain = () =>
    run('openMain', 'Could not switch the main folder.', async () => {
      const next = await openMain(projectId)
      apply(next)
      reportInCheckout(projectId, next.checkout.id, { notice: `The main folder is on ${next.checkout.branch}.` })
      selectCheckout(ticketId, next.checkout.id)
    })

  const removeWorktree = (deleteMergedBranch: boolean) =>
    run('removeWorktree', 'Could not remove the worktree.', async () => {
      const left = await removeCheckout(projectId, checkout.id, deleteMergedBranch)
      const next = left.find((c) => c.holdsBase) ?? left.find((c) => c.primary)
      setCheckoutList(projectId, left)
      selectCheckout(ticketId, null)
      refreshWorkflowCards(projectId)

      if (next) {
        reportInCheckout(projectId, next.id, {
          notice: `Removed the worktree ${checkoutLabel(checkout)}. ${deleteMergedBranch ? 'Its branch was deleted.' : 'Its branch is kept.'}`,
        })
      }
    })

  const revert = (commitInfo: CommitInfo) =>
    run('revert', 'Could not revert the commit.', async () => {
      const result = await gitRevertCommit(projectId, commitInfo.sha, checkout.ticketId ?? undefined)
      await refreshCheckout(projectId, checkout.id)
      refreshCheckoutDiffs(projectId, checkout)
      report(`Reverted ${commitInfo.shortSha} in ${shortSha(result.newHeadSha)}.`)
    })

  const generate = () =>
    run('generate', 'Could not suggest a commit message.', async () => {
      const suggestion = await gitGenerateCommitMessage(projectId, { ticketId: checkout.ticketId ?? undefined })
      setCommitDraft(projectId, checkout.id, suggestion.message)
    })

  const stage = useCallback(
    (paths: string[], next: boolean) => {
      void runInCheckout(projectId, checkout.id, 'stage', next ? 'Could not stage the files.' : 'Could not unstage the files.', () =>
        changeStage(projectId, checkout, paths, next),
      )
    },
    [projectId, checkout],
  )

  const stateOf = (action: CheckoutAction): ActionState => {
    if (!state) {
      return { enabled: false, reason: 'This checkout is not read yet.', fix: null }
    }

    return working ? { enabled: false, reason: 'Wait for the running action.', fix: null } : state.actions[action]
  }

  const commitState = (scope: CommitScope, andPush: boolean): ActionState => {
    const server = stateOf('commit')
    const refuse = (reason: string): ActionState => ({ enabled: false, reason, fix: null })

    if (!server.enabled) {
      return server
    }

    if (scope === 'staged' && stagedCount === 0) {
      return refuse('Nothing is staged.')
    }

    if (andPush && status?.hasRemote === false) {
      return refuse('No remote is set up.')
    }

    if (andPush && !checkout.branch) {
      return refuse('No branch is checked out.')
    }

    return message ? server : refuse('Write a commit message first.')
  }

  const attempt = (action: ActionState, start: () => unknown) => {
    if (action.enabled) {
      void start()
    } else {
      setBlocked({ action, at: state })
    }
  }

  const starts: Record<CheckoutAction, () => unknown> = {
    openMain: () => setDialog({ kind: 'openMain' }),
    track: () => setDialog({ kind: 'track' }),
    fetch: () => change('fetch', 'The fetch failed.', () => fetchCheckout(projectId, checkout.id), 'Fetched.'),
    pull: () => change('pull', 'The pull failed.', () => pullCheckout(projectId, checkout.id), `Pulled from ${state?.upstream?.name}.`),
    push: () => startPush(null),
    sync: startSync,
    commit: () => document.getElementById(messageId)?.focus(),
    merge: startMerge,
    updateFromBase: () =>
      change('updateFromBase', 'The update failed.', () => updateFromBase(projectId, checkout.id), `Updated from ${base ?? 'the base branch'}.`),
    removeWorktree: () => setDialog({ kind: 'removeWorktree' }),
  }
  const start = (action: CheckoutAction) => attempt(stateOf(action), starts[action])
  const startCommit = (scope: CommitScope, andPush: boolean) => {
    const action = commitState(scope, andPush)

    if (!action.enabled && !message) {
      document.getElementById(messageId)?.focus()
    }

    attempt(action, () => (andPush ? startPush(scope) : commit(scope, null)))
  }

  const fixLabels: Record<CheckoutAction, string> = {
    openMain: `Open ${base ?? 'main'}`,
    track: 'Track a branch',
    fetch: 'Fetch',
    pull: 'Pull',
    push: state?.upstream && !state.upstream.gone ? 'Push' : 'Publish',
    sync: 'Sync',
    commit: 'Commit',
    merge: `Merge into ${base ?? 'main'}`,
    updateFromBase: `Update from ${base ?? 'main'}`,
    removeWorktree: 'Remove worktree',
  }

  const menuItem = (action: CheckoutAction, label: string, icon: LucideIcon): GitMenuItem => {
    const { enabled, reason } = stateOf(action)
    return { id: action, label, icon, reason: enabled ? null : (reason ?? 'Not available now.'), onSelect: () => start(action) }
  }

  const commitItem = (scope: CommitScope, andPush: boolean): GitMenuItem => {
    const { enabled, reason } = commitState(scope, andPush)
    return {
      id: `${scope}${andPush ? '-push' : ''}`,
      label: `Commit ${scope}${andPush ? ' & push' : ''}`,
      icon: andPush ? ArrowUp : GitCommitHorizontal,
      reason: enabled ? null : (reason ?? 'Not available now.'),
      onSelect: () => startCommit(scope, andPush),
    }
  }

  const scope: CommitScope = stagedCount > 0 ? 'staged' : 'all'
  const primaryCommit = commitState(scope, false)
  const shownBlock = blocked && blocked.at === state && !working ? blocked.action : null
  // Reasons with a way out are always visible. The others are in the tooltip, and appear here on a click.
  const hints = working || checkout.busy ? [] : (['pull', 'push', 'sync', 'merge'] as const).map(stateOf).filter((a) => !a.enabled && a.fix)
  const reasons = [...hints, ...(shownBlock ? [shownBlock] : [])].filter(
    (a, index, all) => a.reason !== checkout.busy && all.findIndex((b) => b.reason === a.reason) === index,
  )

  const more: GitMenuItem[] = [
    ...(narrow ? [menuItem('fetch', 'Fetch', CloudDownload), menuItem('sync', 'Sync', RefreshCw)] : []),
    menuItem('track', 'Track a remote branch', Link2),
    ...(checkout.holdsBase ? [] : [menuItem('updateFromBase', `Update from ${base ?? 'the base branch'}`, GitPullRequestArrow)]),
    ...(hasTextRoutes && !checkout.missing
      ? [{ id: 'history', label: 'History and revert', icon: History, onSelect: () => setDialog({ kind: 'history' }) }]
      : []),
    menuItem('removeWorktree', 'Remove worktree', FolderMinus),
  ]

  const onMessageKeyDown = (event: KeyboardEvent<HTMLTextAreaElement>) => {
    if (event.key === 'Enter' && (event.ctrlKey || event.metaKey)) {
      event.preventDefault()
      startCommit(scope, false)
    }
  }

  const closeDialog = () => setDialog(null)
  const openMainState = stateOf('openMain')
  const mainBlocked = !main && !openMainState.enabled

  return (
    <>
      <div className="flex flex-col gap-2 border-b border-border p-3">
        <div className="flex items-center gap-1.5">
          <label htmlFor="git-checkout" className="sr-only">
            Checkout
          </label>
          <select
            id="git-checkout"
            value={checkout.id}
            title={checkout.path}
            onChange={(e) => selectCheckout(ticketId, e.target.value)}
            className="h-8 min-w-0 flex-1 cursor-pointer truncate rounded-input border border-input bg-card px-2 text-ui text-foreground"
          >
            {list.map((c) => (
              <option key={c.id} value={c.id}>
                {optionText(c, c.ticketId === ticketId)}
              </option>
            ))}
          </select>
          <Button
            variant="secondary"
            aria-pressed={checkout.holdsBase}
            aria-disabled={mainBlocked || undefined}
            title={main ? main.path : (openMainState.reason ?? 'No checkout has the base branch open')}
            onClick={() => (main ? selectCheckout(ticketId, main.id) : start('openMain'))}
            className="h-8 px-3 aria-disabled:opacity-50 aria-pressed:bg-muted"
          >
            Main
          </Button>
        </div>

        <div className="flex flex-col gap-0.5 text-meta text-muted-foreground">
          <p className="flex items-center gap-1.5">
            <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="sr-only">Branch</span>
            <span className="min-w-0 truncate font-mono text-code text-foreground" title={checkout.branch ?? undefined}>
              {checkout.branch ?? `Detached at ${shortSha(checkout.headSha ?? '')}`}
            </span>
          </p>
          {state && <Remote state={state} />}
          {state?.merged && !checkout.holdsBase && (
            <p className="flex items-center gap-1.5">
              <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0 text-success" />
              <span className="min-w-0 truncate">All commits are in {base}</span>
            </p>
          )}
        </div>

        {!checkout.missing && (
          <div className="flex items-center gap-2">
            {state?.upstream && !state.upstream.gone && status && (
              <p className="flex min-w-0 items-center gap-2 text-meta text-muted-foreground">
                <Count icon={ArrowUp} value={status.ahead} noun="outgoing" narrow={narrow} />
                <Count icon={ArrowDown} value={status.behind} noun="incoming" narrow={narrow} />
              </p>
            )}
            <div role="toolbar" aria-label="Remote" className="ml-auto flex shrink-0 items-center">
              {!narrow && <ToolButton label="Fetch" icon={CloudDownload} action={stateOf('fetch')} onClick={() => start('fetch')} />}
              <ToolButton label="Pull" icon={ArrowDown} action={stateOf('pull')} onClick={() => start('pull')} />
              <ToolButton label="Push" icon={ArrowUp} action={stateOf('push')} onClick={() => start('push')} />
              {!narrow && <ToolButton label="Sync" icon={RefreshCw} action={stateOf('sync')} onClick={() => start('sync')} />}
            </div>
          </div>
        )}

        {checkout.busy && (
          <Note icon={Info} tone="text-running">
            {checkout.busy}
          </Note>
        )}

        {reasons.map((action) => (
          <Note key={action.reason} icon={AlertTriangle} tone="text-warning">
            {action.reason ?? 'Not available now.'}
            {action.fix && stateOf(action.fix).enabled && (
              <button
                type="button"
                onClick={() => action.fix && start(action.fix)}
                className="ml-1.5 cursor-pointer font-medium text-link underline underline-offset-2"
              >
                {fixLabels[action.fix]}
              </button>
            )}
          </Note>
        ))}

        <div role="status" className="empty:hidden">
          {working ? (
            <Note icon={Loader2} tone="animate-spin text-running motion-reduce:animate-none">
              {WORKING_TEXT[working]}
            </Note>
          ) : (
            notice && (
              <Note icon={CheckCircle2} tone="text-success">
                {notice}
              </Note>
            )
          )}
        </div>

        {failure && (
          <div className="flex flex-col items-start gap-1.5">
            <div className="w-full">
              <CalmError message={failure.message} detail={failure.detail} />
            </div>
            {failure.retryPush && (
              <Button variant="secondary" onClick={() => start('push')} className="h-7 px-2.5 text-meta">
                <RotateCw aria-hidden="true" className="size-3.5" />
                Retry push
              </Button>
            )}
          </div>
        )}

        {!checkout.missing && (
          <>
            <label htmlFor={messageId} className="sr-only">
              Commit message
            </label>
            <textarea
              id={messageId}
              rows={3}
              value={draft}
              placeholder="Commit message"
              title="Ctrl+Enter commits"
              onChange={(e) => {
                setBlocked(null)
                setCommitDraft(projectId, checkout.id, e.target.value)
              }}
              onKeyDown={onMessageKeyDown}
              className="w-full resize-y rounded-input border border-input bg-card px-2.5 py-1.5 text-ui text-foreground placeholder:text-muted-foreground"
            />
            <div className="relative flex items-center gap-1.5">
              <div className="flex min-w-0">
                <Button
                  variant="primary"
                  aria-disabled={!primaryCommit.enabled || undefined}
                  title={primaryCommit.enabled ? undefined : (primaryCommit.reason ?? undefined)}
                  onClick={() => startCommit(scope, false)}
                  className="h-8 min-w-0 shrink rounded-r-none px-3 aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
                >
                  <span className="truncate">Commit {scope}</span>
                </Button>
                <GitMenu
                  label="More ways to commit"
                  items={[commitItem('staged', false), commitItem('all', false), commitItem('staged', true), commitItem('all', true)]}
                  className="inline-flex h-8 w-7 shrink-0 cursor-pointer items-center justify-center rounded-r-pill border-l border-primary-foreground/30 bg-primary text-primary-foreground hover:opacity-92"
                >
                  <ChevronDown aria-hidden="true" className="size-4" />
                </GitMenu>
              </div>
              {hasTextRoutes && (
                <Button
                  variant="ghost"
                  aria-disabled={working !== null || allCount === 0 || undefined}
                  title={allCount === 0 ? 'There are no changes to describe' : 'Suggest a commit message from the changes'}
                  onClick={() => attempt({ enabled: !working && allCount > 0, reason: 'There are no changes to describe.', fix: null }, generate)}
                  className="ml-auto h-8 min-w-0 shrink px-2 aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
                >
                  <Sparkles aria-hidden="true" className="size-3.5 shrink-0" />
                  <span className="truncate">Generate</span>
                </Button>
              )}
            </div>
          </>
        )}
      </div>

      <div className="min-h-32 flex-1 overflow-y-auto">
        {checkout.missing ? (
          <div className="p-3">
            <Note icon={FolderX} tone="text-warning">
              This folder is gone: <code className="font-mono text-code break-all text-foreground">{checkout.path}</code>
            </Note>
          </div>
        ) : loadError && !state ? (
          <div className="p-3">
            <CalmError message={loadError} actionLabel="Retry" actionIcon={RotateCw} onAction={() => void refreshCheckout(projectId, checkout.id)} />
          </div>
        ) : !status ? (
          <Loading>Reading the changes…</Loading>
        ) : (
          <GitFileList
            files={status.files}
            branchFiles={view.mode === 'base' ? diff.files : null}
            baseRef={diff.changes?.baseRef ?? null}
            activePath={activePath}
            stageBlocked={checkout.busy}
            onStage={stage}
            onOpen={onSelectFile}
          />
        )}
      </div>

      <div className="relative flex shrink-0 items-center gap-1.5 border-t border-border p-3">
        {!checkout.holdsBase && !checkout.missing && (
          <Button
            variant="secondary"
            aria-disabled={!stateOf('merge').enabled || undefined}
            title={stateOf('merge').enabled ? `${checkout.branch} → ${base}` : (stateOf('merge').reason ?? undefined)}
            onClick={() => start('merge')}
            className="h-8 min-w-0 shrink px-3 aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
          >
            <GitMerge aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">Quick merge into {base ?? 'main'}</span>
          </Button>
        )}
        <GitMenu
          label="More Git actions"
          items={more}
          direction="up"
          className="ml-auto inline-flex h-8 shrink-0 cursor-pointer items-center justify-center gap-1.5 rounded-pill px-2 text-ui font-medium text-muted-foreground hover:bg-muted hover:text-foreground"
        >
          <MoreHorizontal aria-hidden="true" className="size-4" />
          More
        </GitMenu>
      </div>

      {dialog?.kind === 'push' && (
        <PushDialog
          preview={dialog.preview}
          destination={destination ?? `${dialog.preview.remote}/${dialog.preview.branch}`}
          committing={dialog.scope && { scope: dialog.scope, files: dialog.scope === 'staged' ? stagedCount : allCount }}
          onClose={closeDialog}
          onConfirm={(acknowledgeSecrets) => {
            closeDialog()
            void (dialog.scope
              ? commit(dialog.scope, { acknowledgeSecrets, previewToken: dialog.preview.previewToken ?? null })
              : push(dialog.preview, acknowledgeSecrets))
          }}
        />
      )}
      {dialog?.kind === 'sync' && (
        <SyncDialog
          preview={dialog.preview}
          onClose={closeDialog}
          onConfirm={() => {
            closeDialog()
            void change(
              'sync',
              'The sync failed.',
              () => syncCheckout(projectId, checkout.id, dialog.preview.token),
              `Synced with ${dialog.preview.upstream}.`,
            )
          }}
        />
      )}
      {dialog?.kind === 'merge' && (
        <MergeDialog
          preview={dialog.preview}
          onClose={closeDialog}
          onConfirm={() => {
            closeDialog()
            void merge(dialog.preview, true)
          }}
        />
      )}
      {dialog?.kind === 'openMain' && (
        <OpenMainDialog
          base={base ?? 'the base branch'}
          folder={list.find((c) => c.primary) ?? null}
          onClose={closeDialog}
          onConfirm={() => {
            closeDialog()
            void switchToMain()
          }}
        />
      )}
      {dialog?.kind === 'track' && (
        <TrackDialog
          projectId={projectId}
          branch={checkout.branch}
          suggestion={state?.publishTo ?? null}
          onClose={closeDialog}
          onConfirm={(remoteBranch) => {
            closeDialog()
            void change(
              'track',
              'Could not set the upstream.',
              () => trackBranch(projectId, checkout.id, remoteBranch),
              `Tracking ${remoteBranch}.`,
            )
          }}
        />
      )}
      {dialog?.kind === 'removeWorktree' && (
        <RemoveWorktreeDialog
          checkout={checkout}
          base={base}
          merged={state?.merged ?? false}
          onClose={closeDialog}
          onConfirm={(deleteMergedBranch) => {
            closeDialog()
            void removeWorktree(deleteMergedBranch)
          }}
        />
      )}
      {dialog?.kind === 'history' && (
        <HistoryDialog
          projectId={projectId}
          ticketId={checkout.ticketId}
          revertBlocked={checkout.busy}
          onClose={closeDialog}
          onRevert={(commitInfo) => {
            closeDialog()
            void revert(commitInfo)
          }}
        />
      )}
    </>
  )
}

/** Where the branch pulls from and pushes to. */
function Remote({ state }: { state: CheckoutState }) {
  const { upstream, publishTo, status } = state

  if (upstream?.gone) {
    return (
      <p className="flex items-start gap-1.5">
        <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-warning" />
        <span className="min-w-0 break-words">{upstream.name} no longer exists on the remote</span>
      </p>
    )
  }

  const text = upstream
    ? { label: 'Upstream', name: upstream.name }
    : publishTo
      ? { label: 'Not pushed yet, publishes to', name: publishTo }
      : null

  return (
    <p className="flex items-center gap-1.5">
      <ArrowRight aria-hidden="true" className="size-3.5 shrink-0" />
      {text ? (
        <span className="min-w-0 truncate" title={`${text.label} ${text.name}`}>
          <span className={upstream ? 'sr-only' : undefined}>{text.label} </span>
          <span className="font-mono text-code">{text.name}</span>
        </span>
      ) : (
        <span>{status.hasRemote === false ? 'No remote is set up' : 'No upstream'}</span>
      )}
    </p>
  )
}

function Count({ icon: Icon, value, noun, narrow }: { icon: LucideIcon; value: number; noun: string; narrow: boolean }) {
  return (
    <span className="inline-flex items-center gap-0.5 whitespace-nowrap" title={`${value} ${noun}`}>
      {narrow && <Icon aria-hidden="true" className="size-3.5 shrink-0" />}
      {value} <span className={narrow ? 'sr-only' : undefined}>{noun}</span>
    </span>
  )
}

function ToolButton({ label, icon: Icon, action, onClick }: { label: string; icon: LucideIcon; action: ActionState; onClick: () => void }) {
  return (
    <button
      type="button"
      aria-label={label}
      aria-disabled={action.enabled ? undefined : true}
      title={action.enabled ? label : `${label}: ${action.reason ?? 'not available now'}`}
      onClick={onClick}
      className="inline-flex size-7 cursor-pointer items-center justify-center rounded-control text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
    >
      <Icon aria-hidden="true" className="size-4" />
    </button>
  )
}

function Note({ icon: Icon, tone, children }: { icon: LucideIcon; tone: string; children: ReactNode }) {
  return (
    <div className="flex items-start gap-1.5 text-meta text-foreground">
      <Icon aria-hidden="true" className={`mt-0.5 size-3.5 shrink-0 ${tone}`} />
      <span className="min-w-0 break-words">{children}</span>
    </div>
  )
}
