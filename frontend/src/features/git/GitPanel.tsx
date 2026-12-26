import { lazy, memo, Suspense, useCallback, useEffect, useId, useState, type KeyboardEvent, type ReactNode } from 'react'
import {
  AlertTriangle,
  ArrowDown,
  ArrowDownToLine,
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
  LockOpen,
  MoreHorizontal,
  RefreshCw,
  RotateCw,
  Sparkles,
  Unlink,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { refreshWorkflowCards } from '../board/useWorkflowCards'
import {
  applyStash,
  getIndexLock,
  removeIndexLock,
  saveStash,
  switchBranch,
  commitCheckout,
  fetchCheckout,
  finishResolution,
  openMain,
  changeUpstream,
  previewPublish,
  previewPush,
  previewSync,
  pullCheckout,
  pushCheckout,
  removeCheckout,
  stopTracking,
  syncCheckout,
  trackBranch,
  updateFromBase,
  type ActionState,
  type CheckoutAction,
  type CheckoutState,
  type GitCheckout,
  type IndexLock,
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
  type UndoRequest,
} from './checkoutStore'
import { CheckpointsMenu } from './CheckpointsMenu'
import { useActiveFileInView, useWorkspaceChanges } from './diffStore'
import { HistoryDialog, OpenMainDialog, PushDialog, RemoveLockDialog, RemoveWorktreeDialog, StopTrackingDialog, SyncDialog, TrackDialog, UndoDialog } from './GitDialogs'
import { LocalMerge, PullRequest } from './DeliveryDialogs'
import { workflowAction } from '../workflow/workflowApi'
import { BranchPicker, CheckoutPicker, Stashes } from './CheckoutTools'
import { GitFileList } from './GitFileList'
import { PullRequestStatus } from './PullRequestStatus'
import { nextGitAction, type SmartAction } from './smartAction'
import { usePullRequest } from './usePullRequest'
import { shortcut } from '../../lib/platform'
import { GitMenu, type GitMenuItem } from './GitMenu'
import { PICKER_BUTTON_CLASS } from '../../shared/ui/OptionPicker'
import { changedPaths, gitGenerateCommitMessage, gitRevertCommit, type CommitInfo, type DiffMode, type PublishPreview, type WorkspaceChangesDto } from './gitApi'

const BringToLocalDialog = lazy(() => import('../workspace/BringToLocalDialog').then((m) => ({ default: m.BringToLocalDialog })))
const CheckpointChangesDialog = lazy(() => import('./CheckpointChangesDialog').then((m) => ({ default: m.CheckpointChangesDialog })))

type CommitScope = 'staged' | 'all'

type OpenDialog =
  | { kind: 'push'; preview: PublishPreview; scope: CommitScope | null }
  | { kind: 'sync'; preview: SyncPreview }
  | { kind: 'merge' | 'pr' | 'stopTracking' | 'bringToLocal' }
  | { kind: 'checkpoint'; id: string; changes: WorkspaceChangesDto }
  | { kind: 'track'; current: string | null }
  | { kind: 'undo'; request: UndoRequest }
  | { kind: 'removeLock'; age: string }
  | { kind: 'openMain' | 'removeWorktree' | 'history' }

const WORKING_TEXT: Record<CheckoutWork, string> = {
  branch: 'Switching branches…',
  stash: 'Updating the working tree…',
  discard: 'Undoing changes…',
  unlock: 'Removing the lock…',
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

/** Rounded down to the largest unit, such as "3 hours". */
function ageText(seconds: number): string {
  const [value, unit] =
    seconds < 60 ? [seconds, 'second'] : seconds < 3600 ? [seconds / 60, 'minute'] : seconds < 86_400 ? [seconds / 3600, 'hour'] : [seconds / 86_400, 'day']
  const whole = Math.floor(value)
  return `${whole} ${unit}${whole === 1 ? '' : 's'}`
}

export interface GitPanelProps {
  projectId: string
  projectName: string | null
  ticketId: string
  view: CheckoutView
  /** Moves the less used toolbar buttons into More. */
  narrow: boolean
  onSelectFile: (path: string, mode: DiffMode) => void
  /** Opens the pull request of this checkout in its own tab. */
  onOpenPullRequest: (create: boolean) => void
}

/** Git Changes: one checkout with its branch, remote, commit box and changed files. Nothing here runs without a click (D26). */
export const GitPanel = memo(function GitPanel({ projectId, projectName, ticketId, view, narrow, onSelectFile, onOpenPullRequest }: GitPanelProps) {
  const { list, error } = useCheckoutList(projectId)
  const { checkout } = view

  return (
    <section aria-label="Git changes" className="flex min-h-full flex-col">
      <header className="relative flex h-9 shrink-0 items-center gap-2 border-b border-border px-3">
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
          onOpenPullRequest={onOpenPullRequest}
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
function CheckoutPanel({ projectId, ticketId, list, checkout, view, narrow, onSelectFile, onOpenPullRequest }: CheckoutPanelProps) {
  const { state, loadError, working, notice, failure } = useCheckoutEntry(projectId, checkout.id)
  const draft = useCommitDraft(projectId, checkout.id)
  const activePath = useActiveFileInView(view.diffKey)
  const diff = useWorkspaceChanges(view.diffKey)
  const [dialog, setDialog] = useState<OpenDialog | null>(null)
  /** The last button that could not run. Its reason goes away when the checkout changes. */
  const [blocked, setBlocked] = useState<{ action: ActionState; at: CheckoutState | null } | null>(null)
  const messageId = useId()
  const [amendHead, setAmendHead] = useState<string | undefined>()
  const pullRequest = usePullRequest(projectId, checkout.missing ? null : checkout.ticketId, checkout.branch, checkout.id)

  useEffect(() => {
    void refreshCheckout(projectId, checkout.id)
  }, [projectId, checkout.id])

  const main = list.find((c) => c.holdsBase) ?? null
  const base = state?.base ?? main?.branch ?? null
  const status = state?.status ?? null
  const amend = !!amendHead && amendHead === status?.headSha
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

  const pushTarget = (preview: PublishPreview) => (preview.hasUpstream && destination ? destination : `${preview.remote}/${preview.branch}`)

  const push = (preview: PublishPreview, acknowledgeSecrets: boolean) =>
    change(
      'push',
      'The push failed.',
      () =>
        pushCheckout(projectId, checkout.id, {
          acknowledgeSecrets,
          previewToken: preview.previewToken ?? null,
          ...(!preview.hasUpstream && { remote: preview.remote }),
        }),
      `Pushed to ${pushTarget(preview)}.`,
    )

  const commit = (scope: CommitScope, pushWith: { acknowledgeSecrets: boolean; previewToken: string | null } | null) =>
    run('commit', 'The commit failed.', async () => {
      const result = await commitCheckout(projectId, checkout.id, { message, scope, amendHead: amend ? amendHead : undefined, push: pushWith !== null, ...pushWith })

      setAmendHead(undefined)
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
          notice: `Removed the worktree ${checkout.name}. ${deleteMergedBranch ? 'Its branch was deleted.' : 'Its branch is kept.'}`,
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

  const askUndo = useCallback((request: UndoRequest) => setDialog({ kind: 'undo', request }), [])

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

    if (andPush && amend) {
      return refuse('Review the amended commit before pushing.')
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
    track: () => setDialog({ kind: 'track', current: null }),
    'change-upstream': () => setDialog({ kind: 'track', current: state?.upstream?.name ?? null }),
    'stop-tracking': () => setDialog({ kind: 'stopTracking' }),
    fetch: () => change('fetch', 'The fetch failed.', () => fetchCheckout(projectId, checkout.id), 'Fetched.'),
    pull: () => change('pull', 'The pull failed.', () => pullCheckout(projectId, checkout.id), `Pulled from ${state?.upstream?.name}.`),
    push: () => startPush(null),
    sync: startSync,
    commit: () => document.getElementById(messageId)?.focus(),
    merge: () => setDialog({ kind: 'merge' }),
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
    'change-upstream': 'Change upstream',
    'stop-tracking': 'Stop tracking',
    fetch: 'Fetch',
    pull: 'Pull',
    push: state?.upstream && !state.upstream.gone ? 'Push' : 'Publish',
    sync: 'Sync',
    commit: 'Commit',
    merge: `Merge into ${checkout.branch}`,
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
  const hints = working || checkout.busy ? [] : (['pull', 'push', 'sync'] as const).map(stateOf).filter((a) => !a.enabled && a.fix)
  const reasons = [...hints, ...(shownBlock ? [shownBlock] : [])].filter(
    (a, index, all) => a.reason !== checkout.busy && all.findIndex((b) => b.reason === a.reason) === index,
  )

  const openPullRequest = (create: boolean) => (checkout.ticketId ? onOpenPullRequest(create) : setDialog({ kind: 'pr' }))
  const conflicted = files.filter((f) => f.kind === 'conflicted')

  const continueMerge = () =>
    change('merge', 'Could not continue the merge.', () => finishResolution(projectId, checkout.id, state!.pendingMergeHead!, false), 'Merge completed.')

  const request = pullRequest.snapshot
  const smart: SmartAction | null = state && status && !checkout.missing
    ? nextGitAction({
        conflicts: new Set(conflicted.map((f) => f.path)).size,
        changes: allCount,
        merging: Boolean(state.pendingMergeHead),
        branch: checkout.branch,
        isBase: checkout.holdsBase,
        upstream: state.upstream,
        remoteBranch: state.remoteBranch ?? null,
        hasRemote: status.hasRemote !== false,
        upstreamAhead: status.ahead,
        upstreamBehind: status.behind,
        baseAhead: state.baseAhead ?? 0,
        baseBehind: state.baseBehind ?? 0,
        baseName: base,
        pullRequest: request?.number ? { number: request.number, state: request.state ?? 'Open' } : null,
        provider: request?.provider === 'gitlab' ? 'gitlab' : status.hasRemote !== false && checkout.ticketId ? 'github' : null,
        busy: working ? 'Wait for the running action.' : checkout.busy,
      })
    : null

  const smartStarts: Record<Exclude<SmartAction['kind'], 'none' | 'commit'>, () => unknown> = {
    resolveConflicts: () => onSelectFile(conflicted[0]!.path, 'current'),
    continueMerge,
    publish: () => start('push'),
    track: () => start('track'),
    sync: () => start('sync'),
    push: () => start('push'),
    pull: () => start('pull'),
    updateFromBase: () => start('updateFromBase'),
    createPullRequest: () => openPullRequest(true),
    viewPullRequest: () => openPullRequest(false),
  }

  const more: GitMenuItem[] = [
    {
      id: 'pr',
      label: 'Create pull request…',
      icon: GitPullRequestArrow,
      onSelect: () => openPullRequest(true),
      reason: checkout.ticketId
        ? working || !checkout.branch
          ? 'Check out a branch first.'
          : null
        : working || !status?.isClean || !state?.upstream || state.upstream.gone || status.ahead || status.behind
          ? 'Commit and sync your published branch first.'
          : null,
    },
    ...(state?.upstream
      ? [menuItem('change-upstream', 'Change upstream…', Link2), menuItem('stop-tracking', 'Stop tracking…', Unlink)]
      : [menuItem('track', 'Track a remote branch…', Link2)]),
    ...(checkout.holdsBase ? [] : [menuItem('updateFromBase', `Update from ${base ?? 'the base branch'}`, GitPullRequestArrow)]),
    ...(hasTextRoutes && !checkout.missing
      ? [{ id: 'history', label: 'History and revert', icon: History, onSelect: () => setDialog({ kind: 'history' }) }]
      : []),
    ...(checkout.ticketId && !checkout.primary && !checkout.missing
      ? [{ id: 'local', label: 'Bring to local…', icon: ArrowDownToLine, onSelect: () => setDialog({ kind: 'bringToLocal' }) }]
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
        <div className="relative flex items-center gap-1.5">
          <CheckoutPicker list={list} checkout={checkout} onChoose={(id) => selectCheckout(ticketId, id)} />
          {!checkout.holdsBase && (
            <button
              type="button"
              aria-disabled={mainBlocked || undefined}
              title={main ? main.path : (openMainState.reason ?? 'No checkout has the base branch open')}
              onClick={() => (main ? selectCheckout(ticketId, main.id) : start('openMain'))}
              className={`${PICKER_BUTTON_CLASS} shrink-0 px-2 aria-disabled:opacity-50`}
            >
              Main
            </button>
          )}
        </div>

        <div className="flex flex-col gap-0.5 text-meta text-muted-foreground">
          <BranchPicker
            project={projectId}
            checkout={checkout}
            disabled={!!working || !!checkout.busy || !!checkout.locked}
            onChoose={(branch, create, remote) => {
              const existing = list.find((c) => c.branch === branch && !c.missing)
              if (existing && !create && !remote) {
                selectCheckout(ticketId, existing.id)
                return
              }
              void run('branch', 'Could not switch branches.', async () => {
                const next = await switchBranch(projectId, checkout.id, branch, create, remote)
                apply(next)
                selectCheckout(ticketId, next.checkout.id)
              })
            }}
          />
          {state && <Remote state={state} />}
          {checkout.ticketId && checkout.branch && !checkout.missing && <PullRequestStatus pullRequest={pullRequest} onOpen={onOpenPullRequest} />}
          {state && base && !checkout.holdsBase && !state.merged && Boolean(state.baseAhead || state.baseBehind) && (
            <p className="flex items-center gap-1.5" title={`Commits compared with ${base}. Update from ${base} brings in the new ones.`}>
              <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
              <span className="min-w-0 truncate">
                {state.baseAhead ?? 0} ahead, {state.baseBehind ?? 0} behind <span className="font-mono text-code">{base}</span>
              </span>
            </p>
          )}
          {state?.merged && !checkout.holdsBase && (
            <p className="flex items-center gap-1.5">
              <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0 text-success" />
              <span className="min-w-0 truncate">All commits are in {base}</span>
            </p>
          )}
        </div>

        {!checkout.missing && (
          <div className="flex flex-wrap items-center gap-1">
            {state?.upstream && !state.upstream.gone && status && (
              <p className="flex min-w-0 items-center gap-2 text-meta text-muted-foreground">
                <Count icon={ArrowUp} value={status.ahead} noun="outgoing" narrow={narrow} />
                <Count icon={ArrowDown} value={status.behind} noun="incoming" narrow={narrow} />
              </p>
            )}
            <div role="toolbar" aria-label="Remote" className="ml-auto flex shrink-0 items-center">
              <ToolButton label="Fetch" icon={CloudDownload} action={stateOf('fetch')} onClick={() => start('fetch')} />
              <ToolButton label="Pull" icon={ArrowDown} action={stateOf('pull')} onClick={() => start('pull')} />
              <ToolButton label="Push" icon={ArrowUp} action={stateOf('push')} onClick={() => start('push')} />
              <ToolButton label="Sync" icon={RefreshCw} action={stateOf('sync')} onClick={() => start('sync')} />
            </div>
          </div>
        )}

        {smart && smart.kind !== 'none' && smart.kind !== 'commit' && (
          <Button
            variant="primary"
            disabled={smart.disabledReason !== null}
            title={smart.disabledReason ?? smart.detail ?? undefined}
            onClick={() => void smartStarts[smart.kind as keyof typeof smartStarts]()}
            className="h-8 w-full px-3"
          >
            <span className="truncate">{smart.label}</span>
          </Button>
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
            {failure.locked && (
              <LockRecovery key={failure.message} projectId={projectId} checkoutId={checkout.id} disabled={!!working}
                onRemove={(age) => setDialog({ kind: 'removeLock', age })} />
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
              placeholder="Commit message or optional stash message"
              title={`${shortcut('Ctrl+Enter')} commits`}
              onChange={(e) => {
                setBlocked(null)
                setCommitDraft(projectId, checkout.id, e.target.value)
              }}
              onKeyDown={onMessageKeyDown}
              className="w-full resize-y rounded-input border border-input bg-card px-2.5 py-1.5 text-ui text-foreground placeholder:text-muted-foreground"
            />
            <div className="relative flex flex-wrap items-center gap-1.5">
              <div className="flex min-w-0">
                <button
                  type="button"
                  disabled={!primaryCommit.enabled}
                  title={primaryCommit.reason ?? undefined}
                  onClick={() => startCommit(scope, false)}
                  className="h-7 cursor-pointer whitespace-nowrap rounded-l-control border border-input bg-card px-2 font-sans text-meta font-normal text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:text-muted-foreground"
                >
                  {amend ? 'Amend' : 'Commit'} {scope === 'all' ? 'All' : 'staged'}
                </button>
                <GitMenu
                  label="More ways to commit"
                  items={[commitItem('staged', false), commitItem('all', false), commitItem('staged', true), commitItem('all', true)]}
                  className="inline-flex h-7 w-6 shrink-0 cursor-pointer items-center justify-center rounded-r-control border border-l-0 border-input bg-card text-foreground hover:bg-muted"
                >
                  <ChevronDown aria-hidden="true" className="size-4" />
                </GitMenu>
              </div>
              <label className="flex items-center gap-1 text-meta" title="Replace the latest commit. This rewrites local history.">
                <input type="checkbox" checked={amend} disabled={!status?.headSha || !!working}
                  onChange={(e) => setAmendHead(e.target.checked ? status?.headSha ?? undefined : undefined)} />
                Amend
              </label>
              {hasTextRoutes && (
                <Button
                  variant="ghost"
                  aria-disabled={working !== null || allCount === 0 || undefined}
                  title={allCount === 0 ? 'There are no changes to describe' : 'Suggest a commit message from the changes'}
                  onClick={() => attempt({ enabled: !working && allCount > 0, reason: 'There are no changes to describe.', fix: null }, generate)}
                  className="ml-auto h-8 min-w-0 shrink px-2 aria-disabled:cursor-not-allowed aria-disabled:opacity-50"
                >
                  <Sparkles aria-hidden="true" className="size-3.5 shrink-0" />
                  <span className={narrow ? 'sr-only' : 'truncate'}>Generate</span>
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
            rootPath={checkout.path}
            files={status.files}
            branchFiles={view.mode === 'base' ? diff.files : null}
            baseRef={diff.changes?.baseRef ?? null}
            activePath={activePath}
            stageBlocked={working ? 'Wait for the current operation.' : checkout.busy ?? checkout.locked}
            onStage={stage}
            undoBlocked={working ? 'Wait for the current operation.' : checkout.locked}
            onUndo={askUndo}
            onOpen={onSelectFile}
          />
        )}
        {state?.pendingMergeHead && (
          <section className="space-y-2 rounded-card border border-border p-3 text-ui">
            <h3 className="font-semibold">Pending merge in {checkout.branch}</h3>
            <p>Edit the conflicting files and stage each resolution before continuing.</p>
            {checkout.ticketId && <Button variant="secondary" disabled={!!working || !!checkout.busy}
              onClick={() => void run('merge', 'Could not request AI resolution.', async () => {
                await workflowAction(checkout.ticketId!, 'changeCode', 'Resolve the pending Git conflict markers in this checkout. Edit the affected files only. Leave staging, committing, pushing and merging to me.')
                report('AI resolution requested. Review progress in the ticket.')
              })}>Retry AI</Button>}
            <Button variant="secondary" disabled={!!working || !!checkout.busy || files.some((f) => f.kind === 'conflicted')}
              onClick={() => void continueMerge()}>Continue merge</Button>
            <Button variant="secondary" disabled={!!working || !!checkout.busy}
              onClick={() => {
                if (window.confirm('Abort this merge in ' + checkout.branch + '? Git will undo the merge and its conflict resolutions.')) {
                  void change('merge', 'Could not abort the merge.', () => finishResolution(projectId, checkout.id, state.pendingMergeHead!, true), 'Merge aborted.')
                }
              }}>Abort merge</Button>
          </section>
        )}
        {state && !checkout.missing && (
          <Stashes project={projectId} state={state} disabled={!!working || !!checkout.busy || !!checkout.locked}
            onSave={() => change('stash', 'Could not stash changes.', () => saveStash(projectId, checkout.id, message), 'Stashed changes.')}
            onApply={(sha) => change('stash', 'Could not apply stash.', () => applyStash(projectId, checkout.id, sha), 'Applied changes. The stash was kept.')}
          />
        )}
      </div>

      <div className="relative flex shrink-0 items-center gap-1.5 border-t border-border p-3">
        {checkout.branch && !checkout.missing && (
          <Button variant="secondary" disabled={!!working} onClick={starts.merge} className="h-8 min-w-0 shrink px-3">
            <GitMerge aria-hidden="true" className="size-3.5 shrink-0" />
            <span className="truncate">Merge into {checkout.branch}…</span>
          </Button>
        )}
        {checkout.ticketId && !checkout.missing && (
          <CheckpointsMenu
            ticketId={checkout.ticketId}
            onViewChanges={(id, changes) => setDialog({ kind: 'checkpoint', id, changes })}
            onRestored={() => {
              void refreshCheckout(projectId, checkout.id)
              refreshCheckoutDiffs(projectId, checkout)
            }}
          />
        )}
        <GitMenu
          label="More Git actions"
          items={more}
          direction="up"
          className="ml-auto inline-flex h-8 shrink-0 cursor-pointer items-center justify-center gap-1.5 rounded-control px-2 text-ui font-medium text-muted-foreground hover:bg-muted hover:text-foreground"
        >
          <MoreHorizontal aria-hidden="true" className="size-4" />
          More
        </GitMenu>
      </div>

      {dialog?.kind === 'push' && (
        <PushDialog
          preview={dialog.preview}
          destination={pushTarget(dialog.preview)}
          remotes={dialog.scope ? undefined : state?.remotes}
          onRemote={(remote) => {
            closeDialog()
            void run('preview', 'Could not prepare the push.', async () => {
              setDialog({ kind: 'push', preview: await previewPublish(projectId, checkout.id, remote), scope: null })
            })
          }}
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
              () => syncCheckout(projectId, checkout.id, dialog.preview.token, dialog.preview.diverged),
              `Synced with ${dialog.preview.upstream}.`,
            )
          }}
        />
      )}
      {dialog?.kind === 'merge' && (
        <LocalMerge key={checkout.id} project={projectId} checkout={checkout} ticket={ticketId}
          clean={!!status?.isClean} onClose={closeDialog} onResolution={(next) => {
            apply(next)
            report('Edit and stage the conflicting files, then choose Continue merge.')
            closeDialog()
          }} onMerged={(next) => {
            apply(next)
            report(`Merged into ${checkout.branch} locally. Nothing was pushed.`)
            closeDialog()
          }} />
      )}
      {dialog?.kind === 'pr' && (
        <PullRequest key={checkout.id} project={projectId} checkout={checkout} onClose={closeDialog} onCreated={() => void pullRequest.refresh()} />
      )}
      {dialog?.kind === 'undo' && <UndoDialog projectId={projectId} checkout={checkout} request={dialog.request} onClose={closeDialog} />}
      {dialog?.kind === 'removeLock' && (
        <RemoveLockDialog
          checkout={checkout}
          age={dialog.age}
          onClose={closeDialog}
          onConfirm={() => {
            closeDialog()
            void change('unlock', 'Could not remove the lock.', () => removeIndexLock(projectId, checkout.id), 'Removed the lock. Try your last action again.')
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
          checkout={checkout}
          suggestion={state?.remoteBranch ?? state?.publishTo ?? null}
          current={dialog.current}
          onClose={closeDialog}
          onConfirm={({ remoteBranch, token }) => {
            closeDialog()
            void change(
              'track',
              'Could not set the upstream.',
              () => (dialog.current ? changeUpstream(projectId, checkout.id, remoteBranch, token) : trackBranch(projectId, checkout.id, remoteBranch)),
              `Tracking ${remoteBranch}.`,
            )
          }}
        />
      )}
      {dialog?.kind === 'stopTracking' && (
        <StopTrackingDialog
          branch={checkout.branch}
          upstream={state?.upstream?.name ?? ''}
          onClose={closeDialog}
          onConfirm={() => {
            closeDialog()
            void change('track', 'Could not stop tracking.', () => stopTracking(projectId, checkout.id), 'This branch follows no remote branch now.')
          }}
        />
      )}
      {(dialog?.kind === 'bringToLocal' || dialog?.kind === 'checkpoint') && checkout.ticketId && (
        <Suspense fallback={null}>
          {dialog.kind === 'checkpoint' ? (
            <CheckpointChangesDialog id={dialog.id} changes={dialog.changes} onClose={closeDialog} />
          ) : (
            <BringToLocalDialog ticketId={checkout.ticketId} onClose={closeDialog} onDone={() => void refreshCheckoutList(projectId)} />
          )}
        </Suspense>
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

/** How old the lock is that blocked Git. A lock is only removed after the user confirms it. */
function LockRecovery({ projectId, checkoutId, disabled, onRemove }: {
  projectId: string
  checkoutId: string
  disabled: boolean
  onRemove: (age: string) => void
}) {
  const [lock, setLock] = useState<IndexLock | null>(null)
  const [unread, setUnread] = useState(false)

  const read = useCallback(
    () =>
      getIndexLock(projectId, checkoutId).then(
        (next) => {
          setLock(next)
          setUnread(false)
        },
        () => setUnread(true),
      ),
    [projectId, checkoutId],
  )

  useEffect(() => {
    void read()
  }, [read])

  if (!lock && !unread) {
    return null
  }

  const age = ageText(lock?.ageSeconds ?? 0)
  const removable = !unread && lock?.exists && !lock.reason

  return (
    <div className="flex flex-wrap items-center gap-1.5 text-meta text-foreground">
      <span role="status" className="min-w-0 break-words">
        {unread ? 'Could not check the lock.' : removable ? `The lock is ${age} old.` : lock?.reason}
      </span>
      <Button variant="secondary" disabled={disabled} onClick={() => (removable ? onRemove(age) : void read())} className="h-7 px-2.5 text-meta">
        {removable ? <LockOpen aria-hidden="true" className="size-3.5" /> : <RotateCw aria-hidden="true" className="size-3.5" />}
        {removable ? 'Remove lock' : 'Check again'}
      </Button>
    </div>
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
