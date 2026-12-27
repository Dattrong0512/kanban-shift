import { useCallback, useEffect, useRef, useState } from 'react'
import {
  Activity,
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
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { Button } from '../../shared/ui/Button'
import { CalmError } from '../../shared/ui/CalmError'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import type { ChipTone } from '../../shared/ui/Chip'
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

const TONE_CLASS: Record<ChipTone, string> = {
  neutral: 'text-muted-foreground',
  success: 'text-success',
  danger: 'text-danger',
  warning: 'text-warning',
  running: 'text-running',
  primary: 'text-foreground',
}

function formatTime(at: number): string {
  return new Date(at).toLocaleString(undefined, {
    month: 'short',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  })
}

const LIVE_EVENTS = ['SessionChanged', 'WorkflowChanged', 'PullRequestChanged'] as const
/** One step sends many events. */
const SETTLE_MS = 800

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

  // Newest first: new items join on top, and the older pages that the user opened stay.
  const refreshTimer = useRef<number | undefined>(undefined)
  useEffect(() => () => window.clearTimeout(refreshTimer.current), [projectId])
  useRealtimeEvents(
    useRealtime(),
    LIVE_EVENTS,
    projectId,
    useCallback(() => {
      window.clearTimeout(refreshTimer.current)
      refreshTimer.current = window.setTimeout(() => {
        getAgentFeed(projectId, { limit: pageSize }).then(
          (response) => {
            const fresh = new Set(response.items.map((item) => item.id))
            setItems((prev) => {
              // Without an item in common there may be a gap, so start again from the first page.
              const joins = prev.some((item) => fresh.has(item.id))
              setNextCursor((cursor) => (joins ? cursor : response.next))
              return joins ? [...response.items, ...prev.filter((item) => !fresh.has(item.id))] : response.items
            })
          },
          () => undefined,
        )
      }, SETTLE_MS)
    }, [pageSize, projectId]),
  )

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
          <ul className="flex flex-col">
            {items.map((item) => {
              const meta = feedKindMeta(item.kind)
              const Icon = meta.icon
              return (
                <li key={item.id}>
                  <button
                    type="button"
                    onClick={() => onOpenTicket(item.ticketId)}
                    className="flex w-full cursor-pointer items-center gap-2.5 rounded-control px-2 py-2 text-left transition-colors duration-150 hover:bg-muted/60"
                  >
                    <span className={`grid size-7 shrink-0 place-items-center rounded-control bg-muted/60 ${TONE_CLASS[meta.tone]}`}>
                      <Icon aria-hidden="true" className="size-3.5" />
                    </span>
                    <span className="sr-only">{meta.label}</span>
                    <span className="w-20 shrink-0 truncate font-mono text-code text-muted-foreground">{item.ticketKey}</span>
                    <span className="min-w-0 flex-1 truncate text-ui text-foreground">{item.text}</span>
                    {item.agent && <AgentIcon provider={item.agent.kind} name={item.agent.name} label={item.agent.name} className="size-3.5 shrink-0" />}
                    <time dateTime={new Date(item.at).toISOString()} className="shrink-0 text-meta tabular-nums text-subtle-foreground">
                      {formatTime(item.at)}
                    </time>
                  </button>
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
