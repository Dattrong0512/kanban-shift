import { useCallback, useEffect, useState } from 'react'
import {
  Activity,
  Bot,
  CheckCircle2,
  ClipboardCheck,
  FileCode2,
  FlaskConical,
  GitBranch,
  Loader2,
  MessageSquare,
  Moon,
  PauseCircle,
  Play,
  RefreshCw,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { getAgentFeed, type FeedItem, type FeedItemKind } from './feedApi'

function feedKindMeta(kind: FeedItemKind): { label: string; icon: LucideIcon; tone: ChipTone } {
  switch (kind) {
    case 'started':
      return { label: 'Started', icon: Play, tone: 'running' }
    case 'finished':
      return { label: 'Finished', icon: CheckCircle2, tone: 'success' }
    case 'failed':
      return { label: 'Failed', icon: XCircle, tone: 'danger' }
    case 'paused':
      return { label: 'Paused', icon: PauseCircle, tone: 'warning' }
    case 'asleep':
      return { label: 'Asleep', icon: Moon, tone: 'neutral' }
    case 'message':
      return { label: 'Message', icon: MessageSquare, tone: 'neutral' }
    case 'files':
      return { label: 'Files', icon: FileCode2, tone: 'neutral' }
    case 'test':
      return { label: 'Tests', icon: FlaskConical, tone: 'running' }
    case 'review':
      return { label: 'Review', icon: ClipboardCheck, tone: 'primary' }
    case 'git':
      return { label: 'Git', icon: GitBranch, tone: 'neutral' }
  }
}

function formatTime(at: number): string {
  return new Date(at).toLocaleString(undefined, {
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  })
}

export interface AgentFeedProps {
  projectId: string
  pageSize?: number
  onOpenTicket: (ticketId: string) => void
  className?: string
}

export function AgentFeed({
  projectId,
  pageSize = 25,
  onOpenTicket,
  className,
}: AgentFeedProps) {
  const [items, setItems] = useState<FeedItem[]>([])
  const [nextCursor, setNextCursor] = useState<string | null>(null)
  const [resolvedProjectId, setResolvedProjectId] = useState<string | null>(null)
  const [loadingMore, setLoadingMore] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const reload = useCallback(async () => {
    try {
      const response = await getAgentFeed(projectId, { limit: pageSize })
      setItems(response.items)
      setNextCursor(response.next)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load agent feed.'))
    } finally {
      setResolvedProjectId(projectId)
    }
  }, [pageSize, projectId])

  useEffect(() => {
    const controller = new AbortController()

    void getAgentFeed(projectId, { limit: pageSize, signal: controller.signal })
      .then((response) => {
        if (!controller.signal.aborted) {
          setItems(response.items)
          setNextCursor(response.next)
          setError(null)
          setResolvedProjectId(projectId)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load agent feed.'))
          setResolvedProjectId(projectId)
        }
      })

    return () => controller.abort()
  }, [pageSize, projectId])

  const loadMore = async () => {
    if (!nextCursor || loadingMore) {
      return
    }

    setLoadingMore(true)
    setError(null)

    try {
      const response = await getAgentFeed(projectId, { before: nextCursor, limit: pageSize })
      setItems((prev) => [...prev, ...response.items])
      setNextCursor(response.next)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load older activity.'))
    } finally {
      setLoadingMore(false)
    }
  }

  const loading = resolvedProjectId !== projectId

  return (
    <section aria-label="Agent feed" className={`flex flex-col gap-3 ${className ?? ''}`}>
      <header className="flex items-center justify-between gap-2">
        <h2 className="flex items-center gap-1.5 text-ui font-semibold text-foreground">
          <Activity aria-hidden="true" className="size-4 text-primary" />
          <span>Agent feed</span>
        </h2>
        <Button
          variant="ghost"
          aria-label="Refresh feed"
          onClick={() => void reload()}
          className="h-7 px-2 text-meta"
        >
          <RefreshCw aria-hidden="true" className="size-3.5" />
          <span>Refresh</span>
        </Button>
      </header>

      {error && (
        <CalmError
          message={error}
          actionLabel="Retry"
          actionIcon={RefreshCw}
          onAction={() => void reload()}
        />
      )}

      {loading ? (
        <div role="status" className="flex items-center gap-2 rounded-card border border-border bg-surface p-4 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading activity…</span>
        </div>
      ) : items.length === 0 && !error ? (
        <p className="rounded-card border border-border bg-surface p-4 text-center text-ui text-muted-foreground">
          No agent activity yet.
        </p>
      ) : items.length > 0 ? (
        <div className="flex flex-col gap-2">
          <ul className="flex flex-col divide-y divide-border rounded-card border border-border bg-card">
            {items.map((item) => {
              const meta = feedKindMeta(item.kind)
              return (
                <li key={item.id} className="flex flex-col gap-1.5 p-3">
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div className="flex flex-wrap items-center gap-2">
                      <button
                        type="button"
                        onClick={() => onOpenTicket(item.ticketId)}
                        className="cursor-pointer font-mono text-code font-semibold text-link underline-offset-2 hover:underline"
                      >
                        {item.ticketKey}
                      </button>
                      <Chip tone={meta.tone} icon={meta.icon}>
                        {meta.label}
                      </Chip>
                      {item.agent && (
                        <span className="inline-flex items-center gap-1 text-meta text-muted-foreground">
                          <Bot aria-hidden="true" className="size-3.5 shrink-0" />
                          <span>{item.agent.name}</span>
                        </span>
                      )}
                    </div>
                    <span className="text-meta text-muted-foreground">{formatTime(item.at)}</span>
                  </div>
                  <p className="text-ui text-foreground">{item.text}</p>
                </li>
              )
            })}
          </ul>

          {nextCursor && (
            <div className="flex justify-center pt-1">
              <Button
                variant="secondary"
                disabled={loadingMore}
                onClick={() => void loadMore()}
                className="h-8 px-4 text-meta"
              >
                {loadingMore && (
                  <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />
                )}
                <span>{loadingMore ? 'Loading…' : 'Load more'}</span>
              </Button>
            </div>
          )}
        </div>
      ) : null}
    </section>
  )
}
