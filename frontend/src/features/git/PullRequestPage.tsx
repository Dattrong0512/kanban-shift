import { lazy, Suspense, useCallback, useEffect, useId, useMemo, useRef, useState } from 'react'
import {
  AlertTriangle,
  Check,
  CheckCircle2,
  CircleHelp,
  Clock,
  Copy,
  ExternalLink,
  GitCommitHorizontal,
  GitMerge,
  GitPullRequest,
  GitPullRequestClosed,
  GitPullRequestDraft,
  Loader2,
  Maximize2,
  MessageSquare,
  RefreshCw,
  Tag,
  Users,
  X,
  XCircle,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { Card } from '../../shared/ui/Card'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { Markdown } from '../../shared/ui/Markdown'
import { TabPanel, Tabs, type TabItem } from '../../shared/ui/Tabs'
import { useModalFocus } from '../../shared/ui/useModalFocus'
import {
  getPullRequest,
  preparePullRequest,
  refreshPullRequest,
  type GitCheckout,
  type PullCheckRun,
  type PullRequestPrepare,
  type PullRequestSnapshot,
  type PullReviewer,
} from './checkoutApi'
import { checkoutDiffKey, setCheckoutDiffMode } from './checkoutStore'
import { PullRequestChecks, isSafeHttpsUrl } from './PullRequestChecks'
import { PullRequestCreateForm } from './PullRequestCreateForm'

const LazyMultiFileDiffFeed = lazy(() =>
  import('./MultiFileDiffFeed').then((m) => ({ default: m.MultiFileDiffFeed })),
)

type PrTabId = 'overview' | 'commits' | 'checks' | 'files'

export interface PullRequestPageProps {
  projectId: string
  ticketId: string
  checkout: GitCheckout
  /** Optional initial snapshot (mainly useful in tests or expanded modal). */
  initialSnapshot?: PullRequestSnapshot | null
  /** Optional initial prepare data (mainly useful in tests). */
  initialPrepare?: PullRequestPrepare | null
  /** Start directly in the create form. */
  startCreating?: boolean
  /** Optional callback to open Files changed in an external Changes pane. */
  onOpenFilesChanged?: () => void
  /** Optional expand callback (e.g. from narrow sidebar to full modal). */
  onExpand?: () => void
  /** Existing Git delivery helpers offered when behind or diverged. */
  onPull?: () => void
  onSync?: () => void
  onUpdateFromBase?: () => void
  onOpenMerge?: () => void
  onSendFailedChecks?: (message: string) => void
}

function stateBadge(state?: string | null, draft?: boolean) {
  const effective = draft && state === 'Open' ? 'Draft' : state
  switch (effective) {
    case 'Open':
      return {
        label: 'Open',
        icon: GitPullRequest,
        className: 'border-success/35 bg-tint-green text-foreground',
        iconClass: 'text-success',
      }
    case 'Draft':
      return {
        label: 'Draft',
        icon: GitPullRequestDraft,
        className: 'border-border bg-muted text-foreground',
        iconClass: 'text-muted-foreground',
      }
    case 'Merged':
      return {
        label: 'Merged',
        icon: GitMerge,
        className: 'border-column-plan/35 bg-tint-violet text-foreground',
        iconClass: 'text-column-plan',
      }
    case 'Closed':
      return {
        label: 'Closed',
        icon: GitPullRequestClosed,
        className: 'border-danger/35 bg-card text-foreground',
        iconClass: 'text-danger',
      }
    default:
      return {
        label: effective || 'Unknown',
        icon: CircleHelp,
        className: 'border-border bg-muted text-foreground',
        iconClass: 'text-muted-foreground',
      }
  }
}

function reviewerMeta(state: string): { label: string; tone: ChipTone; icon: typeof CheckCircle2 } {
  switch (state) {
    case 'Approved':
      return { label: 'Approved', tone: 'success', icon: CheckCircle2 }
    case 'Changes Requested':
      return { label: 'Changes requested', tone: 'danger', icon: XCircle }
    case 'Commented':
      return { label: 'Commented', tone: 'neutral', icon: MessageSquare }
    default:
      return { label: 'Pending', tone: 'warning', icon: Clock }
  }
}

function formatDate(raw?: string | null): string | null {
  if (!raw) {
    return null
  }

  const ms = Date.parse(raw)
  if (Number.isNaN(ms)) {
    return null
  }

  return new Date(ms).toLocaleString(undefined, {
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  })
}

export function PullRequestPage({
  projectId,
  ticketId,
  checkout,
  initialSnapshot,
  initialPrepare,
  startCreating = false,
  onOpenFilesChanged,
  onExpand,
  onPull,
  onSync,
  onUpdateFromBase,
  onOpenMerge,
  onSendFailedChecks,
}: PullRequestPageProps) {
  const tabsId = useId()
  const realtime = useRealtime()
  const branch = checkout.branch ?? ''

  const [snapshot, setSnapshot] = useState<PullRequestSnapshot | null>(initialSnapshot ?? null)
  const [prepare, setPrepare] = useState<PullRequestPrepare | null>(initialPrepare ?? null)
  const [loading, setLoading] = useState(initialSnapshot === undefined && Boolean(branch))
  const [refreshing, setRefreshing] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [creating, setCreating] = useState(startCreating)
  const [activeTab, setActiveTab] = useState<PrTabId>('overview')
  const [copiedBranch, setCopiedBranch] = useState(false)
  const sequenceRef = useRef(0)

  const loadCached = useCallback(
    (signal?: AbortSignal) => {
      if (!branch) {
        return Promise.resolve()
      }

      const req = ++sequenceRef.current
      return getPullRequest(ticketId, branch, signal)
        .then((data) => {
          if (!signal?.aborted && req === sequenceRef.current) {
            setSnapshot(data.snapshot ?? null)
            setError(null)
            setLoading(false)
          }
        })
        .catch((err: unknown) => {
          if (!signal?.aborted && req === sequenceRef.current) {
            setError(apiErrorMessage(err, 'Could not load pull request state.'))
            setLoading(false)
          }
        })
    },
    [ticketId, branch],
  )

  const loadPrepare = useCallback(
    (signal?: AbortSignal) => {
      if (!checkout.id) {
        return Promise.resolve()
      }

      return preparePullRequest(ticketId, checkout.id, signal)
        .then((data) => {
          if (!signal?.aborted) {
            setPrepare(data)
          }
        })
        .catch(() => {
          // Prepare info is fetched on demand again if creating.
        })
    },
    [ticketId, checkout.id],
  )

  useEffect(() => {
    if (initialSnapshot !== undefined) {
      return undefined
    }

    const controller = new AbortController()
    void loadCached(controller.signal)
    return () => controller.abort()
  }, [initialSnapshot, loadCached])

  useEffect(() => {
    if (initialPrepare !== undefined) {
      return undefined
    }

    const controller = new AbortController()
    void loadPrepare(controller.signal)
    return () => controller.abort()
  }, [initialPrepare, loadPrepare])

  useRealtimeEvents(
    realtime,
    ['PullRequestChanged'],
    projectId,
    useCallback(
      (events) => {
        if (!events || events.some((e) => e.ticketId === ticketId)) {
          void loadCached()
        }
      },
      [loadCached, ticketId],
    ),
  )

  const handleRefresh = async () => {
    setRefreshing(true)
    setError(null)
    const req = ++sequenceRef.current
    try {
      const data = await refreshPullRequest(ticketId, checkout.id, false)
      if (req === sequenceRef.current) {
        setSnapshot(data.snapshot)
      }
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not refresh pull request.'))
    } finally {
      setRefreshing(false)
    }
  }

  const openCreateForm = async () => {
    setCreating(true)
    if (!prepare) {
      setRefreshing(true)
      try {
        setPrepare(await preparePullRequest(ticketId, checkout.id))
      } catch (err: unknown) {
        setError(apiErrorMessage(err, 'Could not prepare the pull request form.'))
      } finally {
        setRefreshing(false)
      }
    }
  }

  const copySourceBranch = async (source: string) => {
    try {
      await navigator.clipboard.writeText(source)
      setCopiedBranch(true)
      window.setTimeout(() => setCopiedBranch(false), 1800)
    } catch {
      // Clipboard unavailable.
    }
  }

  const provider = snapshot?.provider ?? prepare?.provider ?? 'github'
  const isGitLab = provider === 'gitlab'
  const providerLabel = isGitLab ? 'GitLab' : 'GitHub'
  const createButtonLabel = isGitLab ? 'Create merge request' : 'Create pull request'

  const effectiveRuns: PullCheckRun[] = useMemo(() => {
    if (snapshot?.checkRuns && snapshot.checkRuns.length > 0) {
      return snapshot.checkRuns
    }

    if (snapshot?.failed && snapshot.failed.length > 0) {
      return snapshot.failed.map((f) => ({
        name: f.name,
        status: 'Failed',
        url: f.url ?? null,
      }))
    }

    return []
  }, [snapshot])

  const diffViewKey = useMemo(() => checkoutDiffKey(projectId, checkout, 'base'), [projectId, checkout])

  const handleTabChange = (next: PrTabId) => {
    setActiveTab(next)
    if (next === 'files') {
      setCheckoutDiffMode(ticketId, 'base')
      onOpenFilesChanged?.()
    }
  }

  if (!branch) {
    return (
      <div className="p-4 text-ui text-muted-foreground">
        Check out a branch to view or create a pull request.
      </div>
    )
  }

  if (loading) {
    return (
      <p className="flex items-center gap-2 p-4 text-ui text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
        <span>Loading pull request…</span>
      </p>
    )
  }

  if (creating) {
    return (
      <div className="@container flex flex-col gap-3 p-3">
        {error && <CalmError message={error} />}
        {prepare ? (
          <PullRequestCreateForm
            ticketId={ticketId}
            checkoutId={checkout.id}
            prepare={prepare}
            onCreated={(created) => {
              setSnapshot(created)
              setCreating(false)
              setActiveTab('overview')
            }}
            onCancel={() => setCreating(false)}
            onPull={onPull}
            onSync={onSync}
            onUpdateFromBase={onUpdateFromBase}
            onOpenMerge={onOpenMerge}
          />
        ) : (
          <p className="flex items-center gap-2 text-ui text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            <span>Preparing pull request details…</span>
          </p>
        )}
      </div>
    )
  }

  if (!snapshot || !snapshot.number) {
    return (
      <section aria-label="Pull request empty state" className="@container flex flex-col gap-3 p-4">
        {error && <CalmError message={error} />}
        {snapshot?.error && <CalmError message={snapshot.error} />}

        <Card className="flex flex-col items-start gap-3">
          <div className="flex items-center gap-2">
            <GitPullRequest aria-hidden="true" className="size-5 shrink-0 text-primary" />
            <h3 className="text-title font-semibold text-foreground">
              {isGitLab ? 'No merge request yet' : 'No pull request yet'}
            </h3>
          </div>
          <p className="text-ui text-muted-foreground">
            Branch <code className="font-mono text-code text-foreground">{branch}</code>
            {prepare?.repository ? (
              <>
                {' '}
                in <code className="font-mono text-code text-foreground">{prepare.repository}</code>
              </>
            ) : null}{' '}
            does not have an open {isGitLab ? 'merge request' : 'pull request'} yet.
          </p>
          {prepare?.remoteError && (
            <p className="flex items-start gap-1.5 text-meta text-warning">
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
              <span>{prepare.remoteError}</span>
            </p>
          )}
          <div className="flex flex-wrap items-center gap-2">
            <Button variant="primary" disabled={refreshing} onClick={() => void openCreateForm()}>
              <GitPullRequest aria-hidden="true" className="size-4" />
              <span>{createButtonLabel}</span>
            </Button>
            <Button variant="secondary" disabled={refreshing} onClick={() => void handleRefresh()}>
              <RefreshCw
                aria-hidden="true"
                className={`size-4 ${refreshing ? 'animate-spin motion-reduce:animate-none' : ''}`}
              />
              <span>{refreshing ? 'Checking…' : 'Check remote'}</span>
            </Button>
            {onExpand && (
              <Button variant="ghost" onClick={onExpand} aria-label="Expand pull request view" title="Expand pull request view">
                <Maximize2 aria-hidden="true" className="size-4" />
                <span>Expand</span>
              </Button>
            )}
          </div>
        </Card>
      </section>
    )
  }

  const badge = stateBadge(snapshot.state, snapshot.draft)
  const BadgeIcon = badge.icon
  const sourceBranch = snapshot.sourceBranch ?? snapshot.branch
  const targetBranch = snapshot.targetBranch ?? prepare?.targetBranch ?? 'main'
  const commitCount = snapshot.commitCount || snapshot.commits?.length || 0
  const changedFiles = snapshot.changedFiles ?? 0
  const safePrUrl = isSafeHttpsUrl(snapshot.url, snapshot.host) ? snapshot.url : null
  const updatedText = formatDate(snapshot.updatedAt ?? snapshot.createdAt)
  const prPrefix = isGitLab ? '!' : '#'

  const tabItems: readonly [TabItem<PrTabId>, TabItem<PrTabId>, TabItem<PrTabId>, TabItem<PrTabId>] = isGitLab
    ? [
        { id: 'overview', label: 'Overview' },
        { id: 'commits', label: 'Commits', badge: commitCount },
        { id: 'checks', label: 'Pipelines', badge: effectiveRuns.length },
        { id: 'files', label: 'Changes', badge: changedFiles },
      ]
    : [
        { id: 'overview', label: 'Conversation' },
        { id: 'commits', label: 'Commits', badge: commitCount },
        { id: 'checks', label: 'Checks', badge: effectiveRuns.length },
        { id: 'files', label: 'Files changed', badge: changedFiles },
      ]

  const reviewChip = (() => {
    switch (snapshot.review) {
      case 'Approved':
        return { label: 'Approved', tone: 'success' as ChipTone, icon: CheckCircle2 }
      case 'Changes Requested':
        return { label: 'Changes requested', tone: 'danger' as ChipTone, icon: XCircle }
      case 'Review Required':
        return { label: 'Review required', tone: 'warning' as ChipTone, icon: Clock }
      default:
        return { label: 'No reviews yet', tone: 'neutral' as ChipTone, icon: CircleHelp }
    }
  })()

  const conflictChip = snapshot.hasConflicts
    ? { label: 'Merge conflicts must be resolved', tone: 'danger' as ChipTone, icon: AlertTriangle }
    : snapshot.mergeable === 'Mergeable'
      ? { label: 'No conflicts with base branch', tone: 'success' as ChipTone, icon: CheckCircle2 }
      : { label: 'Mergeability unknown', tone: 'neutral' as ChipTone, icon: CircleHelp }

  const mergeBox = (
    <Card as="section" aria-label="Merge readiness" className="flex flex-col gap-3">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <h4 className="text-ui font-semibold text-foreground">
          {isGitLab ? 'Merge status' : 'Checks and review'}
        </h4>
        <Chip tone={reviewChip.tone} icon={reviewChip.icon}>
          {reviewChip.label}
        </Chip>
      </div>

      <PullRequestChecks
        ticketId={ticketId}
        provider={provider}
        host={snapshot.host}
        overallStatus={snapshot.checks}
        runs={effectiveRuns}
        pipelineUrl={snapshot.pipelineUrl}
        collapsible={!isGitLab}
        defaultOpen={isGitLab || effectiveRuns.some((r) => r.status === 'Failed')}
        onSendFailedChecks={onSendFailedChecks}
      />

      <div className="flex flex-wrap items-center justify-between gap-2 border-t border-border pt-2.5">
        <Chip tone={conflictChip.tone} icon={conflictChip.icon}>
          {conflictChip.label}
        </Chip>

        {safePrUrl && (
          <a
            href={safePrUrl}
            target="_blank"
            rel="noreferrer noopener"
            className="inline-flex h-8 items-center gap-1.5 rounded-control border border-border bg-primary px-3 text-meta font-medium text-primary-foreground transition-opacity duration-150 hover:opacity-90"
          >
            <span>Open on {providerLabel}</span>
            <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
          </a>
        )}
      </div>

      <p className="text-meta text-muted-foreground">
        Merging stays on {providerLabel}. KanbanShift never approves or merges remote requests.
      </p>
    </Card>
  )

  return (
    <article
      aria-label={isGitLab ? 'GitLab merge request' : 'GitHub pull request'}
      data-provider={provider}
      className="@container flex flex-col gap-3 p-3"
    >
      {error && <CalmError message={error} />}
      {snapshot.error && <CalmError message={snapshot.error} />}

      <header className="flex flex-col gap-2 border-b border-border pb-3">
        <div className="flex flex-wrap items-start justify-between gap-2">
          <h3 className="min-w-0 flex-1 break-words text-heading font-semibold tracking-[-0.015em] text-foreground">
            <span>{snapshot.title || `${isGitLab ? 'Merge request' : 'Pull request'}`}</span>{' '}
            <span className="font-mono text-title font-normal text-muted-foreground">
              {prPrefix}
              {snapshot.number}
            </span>
          </h3>

          <div className="flex shrink-0 flex-wrap items-center gap-1.5">
            <Button
              variant="secondary"
              disabled={refreshing}
              onClick={() => void handleRefresh()}
              aria-label="Refresh pull request"
              className="h-8 px-2.5 text-meta"
            >
              <RefreshCw
                aria-hidden="true"
                className={`size-3.5 ${refreshing ? 'animate-spin motion-reduce:animate-none' : ''}`}
              />
              <span>Refresh</span>
            </Button>

            {safePrUrl && (
              <a
                href={safePrUrl}
                target="_blank"
                rel="noreferrer noopener"
                className="inline-flex h-8 items-center gap-1.5 rounded-control border border-border bg-card px-2.5 text-meta font-medium text-foreground transition-colors duration-150 hover:bg-muted"
              >
                <span>Open on {providerLabel}</span>
                <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
              </a>
            )}

            {onExpand && (
              <Button
                variant="icon"
                onClick={onExpand}
                aria-label="Expand pull request view"
                title="Expand pull request view"
                className="size-8"
              >
                <Maximize2 aria-hidden="true" className="size-3.5" />
              </Button>
            )}
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2 text-ui text-muted-foreground">
          <span
            className={`inline-flex items-center gap-1.5 rounded-pill border px-2.5 py-0.5 text-meta font-semibold ${badge.className}`}
          >
            <BadgeIcon aria-hidden="true" className={`size-3.5 shrink-0 ${badge.iconClass}`} />
            <span>{badge.label}</span>
          </span>

          {isGitLab ? (
            <p className="min-w-0 break-words text-meta text-muted-foreground">
              Requested to merge <code className="rounded-control bg-muted px-1.5 py-0.5 font-mono text-code text-foreground">{sourceBranch}</code> into{' '}
              <code className="rounded-control bg-muted px-1.5 py-0.5 font-mono text-code text-foreground">{targetBranch}</code>
            </p>
          ) : (
            <p className="min-w-0 break-words text-meta text-muted-foreground">
              <strong className="font-semibold text-foreground">{snapshot.author ?? 'Author'}</strong> wants to merge{' '}
              {commitCount} commit{commitCount === 1 ? '' : 's'} into{' '}
              <code className="rounded-control bg-muted px-1.5 py-0.5 font-mono text-code text-foreground">{targetBranch}</code> from{' '}
              <code className="rounded-control bg-muted px-1.5 py-0.5 font-mono text-code text-foreground">{sourceBranch}</code>
            </p>
          )}

          <button
            type="button"
            onClick={() => void copySourceBranch(sourceBranch)}
            aria-label={`Copy branch ${sourceBranch}`}
            title={`Copy branch ${sourceBranch}`}
            className="inline-flex h-6 cursor-pointer items-center gap-1 rounded-control border border-border bg-card px-1.5 text-meta text-muted-foreground hover:bg-muted hover:text-foreground"
          >
            {copiedBranch ? (
              <>
                <Check aria-hidden="true" className="size-3 text-success" />
                <span>Copied</span>
              </>
            ) : (
              <>
                <Copy aria-hidden="true" className="size-3" />
                <span>Copy branch</span>
              </>
            )}
          </button>
        </div>
      </header>

      <div className="overflow-x-auto">
        <Tabs
          label={isGitLab ? 'Merge request sections' : 'Pull request sections'}
          idPrefix={tabsId}
          value={activeTab}
          onChange={handleTabChange}
          items={tabItems}
          className="min-w-max"
        />
      </div>

      <TabPanel idPrefix={tabsId} tabId="overview" active={activeTab === 'overview'}>
        <div className="grid grid-cols-1 gap-4 @[640px]:grid-cols-[minmax(0,1fr)_220px]">
          <div className="flex min-w-0 flex-col gap-3">
            <Card as="section" aria-label="Description" padding="none">
              <header className="flex flex-wrap items-center justify-between gap-2 border-b border-border bg-surface/60 px-3.5 py-2 text-meta text-muted-foreground">
                <span>
                  <strong className="font-semibold text-foreground">{snapshot.author ?? 'Description'}</strong>
                  {updatedText ? ` · updated ${updatedText}` : ''}
                </span>
                {(snapshot.additions || snapshot.deletions) ? (
                  <span className="font-mono text-code">
                    <span className="text-success">+{snapshot.additions ?? 0}</span>{' '}
                    <span className="text-danger">-{snapshot.deletions ?? 0}</span>
                  </span>
                ) : null}
              </header>
              <div className="p-3.5 text-ui">
                {snapshot.body?.trim() ? (
                  <Markdown text={snapshot.body} />
                ) : (
                  <p className="text-muted-foreground">No description provided.</p>
                )}
              </div>
            </Card>

            {mergeBox}
          </div>

          <aside aria-label="Metadata" className="flex flex-col gap-3">
            <SidebarList title="Reviewers" icon={Users}>
              {snapshot.reviewers && snapshot.reviewers.length > 0 ? (
                <ul className="flex flex-col gap-1.5">
                  {snapshot.reviewers.map((rev: PullReviewer) => {
                    const meta = reviewerMeta(rev.state)
                    return (
                      <li key={rev.login ?? rev.name} className="flex flex-wrap items-center justify-between gap-1.5 text-meta">
                        <span className="min-w-0 truncate font-medium text-foreground">{rev.name}</span>
                        <Chip tone={meta.tone} icon={meta.icon}>
                          {meta.label}
                        </Chip>
                      </li>
                    )
                  })}
                </ul>
              ) : (
                <p className="text-meta text-muted-foreground">No reviewers</p>
              )}
            </SidebarList>

            <SidebarList title="Assignees" icon={Users}>
              {snapshot.assignees && snapshot.assignees.length > 0 ? (
                <ul className="flex flex-wrap gap-1.5">
                  {snapshot.assignees.map((assignee) => (
                    <li key={assignee}>
                      <Chip>{assignee}</Chip>
                    </li>
                  ))}
                </ul>
              ) : (
                <p className="text-meta text-muted-foreground">No assignees</p>
              )}
            </SidebarList>

            <SidebarList title="Labels" icon={Tag}>
              {snapshot.labels && snapshot.labels.length > 0 ? (
                <ul className="flex flex-wrap gap-1.5">
                  {snapshot.labels.map((label) => (
                    <li key={label}>
                      <Chip tone="primary">{label}</Chip>
                    </li>
                  ))}
                </ul>
              ) : (
                <p className="text-meta text-muted-foreground">No labels</p>
              )}
            </SidebarList>
          </aside>
        </div>
      </TabPanel>

      <TabPanel idPrefix={tabsId} tabId="commits" active={activeTab === 'commits'}>
        <Card as="section" aria-label="Commits" padding="none">
          {snapshot.commits && snapshot.commits.length > 0 ? (
            <ul className="divide-y divide-border">
              {snapshot.commits.map((commit) => {
                const when = formatDate(commit.committedAt)
                const safeCommitUrl = isSafeHttpsUrl(commit.url, snapshot.host) ? commit.url : null
                return (
                  <li key={commit.sha} className="flex flex-wrap items-center justify-between gap-2 px-3.5 py-2.5 text-ui">
                    <div className="flex min-w-0 flex-1 items-start gap-2">
                      <GitCommitHorizontal aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-muted-foreground" />
                      <div className="min-w-0">
                        <p className="break-words font-medium text-foreground">{commit.title || '(no subject)'}</p>
                        <p className="text-meta text-muted-foreground">
                          {commit.author ?? 'Unknown'}
                          {when ? ` · ${when}` : ''}
                        </p>
                      </div>
                    </div>
                    {safeCommitUrl ? (
                      <a
                        href={safeCommitUrl}
                        target="_blank"
                        rel="noreferrer noopener"
                        className="shrink-0 font-mono text-code text-link underline underline-offset-2"
                      >
                        {commit.shortSha}
                      </a>
                    ) : (
                      <code className="shrink-0 font-mono text-code text-muted-foreground">{commit.shortSha}</code>
                    )}
                  </li>
                )
              })}
            </ul>
          ) : (
            <p className="p-4 text-ui text-muted-foreground">No commits reported yet.</p>
          )}
        </Card>
      </TabPanel>

      <TabPanel idPrefix={tabsId} tabId="checks" active={activeTab === 'checks'}>
        <Card as="section" aria-label={isGitLab ? 'Pipeline' : 'Checks'}>
          <PullRequestChecks
            ticketId={ticketId}
            provider={provider}
            host={snapshot.host}
            overallStatus={snapshot.checks}
            runs={effectiveRuns}
            pipelineUrl={snapshot.pipelineUrl}
            onSendFailedChecks={onSendFailedChecks}
          />
        </Card>
      </TabPanel>

      <TabPanel idPrefix={tabsId} tabId="files" active={activeTab === 'files'}>
        <section aria-label={isGitLab ? 'Changes diff' : 'Files changed diff'} className="flex min-h-80 flex-col overflow-hidden rounded-card border border-border bg-surface">
          <Suspense fallback={<p className="p-4 text-ui text-muted-foreground">Loading diff view…</p>}>
            <LazyMultiFileDiffFeed viewKey={diffViewKey} />
          </Suspense>
        </section>
      </TabPanel>
    </article>
  )
}

function SidebarList({ title, icon: Icon, children }: { title: string; icon: typeof Users; children: React.ReactNode }) {
  return (
    <section className="rounded-card border border-border bg-card p-3">
      <h4 className="mb-2 flex items-center gap-1.5 text-meta font-semibold text-muted-foreground">
        <Icon aria-hidden="true" className="size-3.5 shrink-0" />
        <span>{title}</span>
      </h4>
      {children}
    </section>
  )
}

/** Full-width accessible modal container for expanding the Pull Request page from the narrow sidebar. */
export function PullRequestModal({
  onClose,
  ...props
}: PullRequestPageProps & { onClose: () => void }) {
  const titleId = useId()
  const { dialogRef, initialFocusRef } = useModalFocus<HTMLElement, HTMLButtonElement>({ open: true, onCancel: onClose })

  return (
    <div className="fixed inset-0 z-50 flex items-center justify-center bg-foreground/25 p-3 backdrop-blur-[1px]">
      <section
        ref={dialogRef}
        tabIndex={-1}
        role="dialog"
        aria-modal="true"
        aria-labelledby={titleId}
        className="flex h-[90vh] w-full max-w-5xl flex-col overflow-hidden rounded-dialog border border-border bg-background shadow-card-drag focus:outline-none"
      >
        <header className="flex h-11 shrink-0 items-center justify-between gap-2 border-b border-border bg-surface px-4">
          <h2 id={titleId} className="flex items-center gap-2 text-title font-semibold text-foreground">
            <GitPullRequest aria-hidden="true" className="size-4 text-primary" />
            <span>Pull request</span>
          </h2>
          <Button ref={initialFocusRef} variant="icon" aria-label="Close pull request dialog" onClick={onClose} className="size-8">
            <X aria-hidden="true" className="size-4" />
          </Button>
        </header>
        <div className="min-h-0 flex-1 overflow-y-auto">
          <PullRequestPage {...props} />
        </div>
      </section>
    </div>
  )
}
