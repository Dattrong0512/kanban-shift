import { useCallback, useEffect, useState } from 'react'
import {
  AlertTriangle,
  CheckSquare,
  Gauge,
  GitMerge,
  Hand,
  HelpCircle,
  Loader2,
  RefreshCw,
  ShieldAlert,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtime, useRealtimeEvents } from '../../lib/realtime'
import { CalmError } from '../../shared/ui/CalmError'
import { Chip, type ChipTone } from '../../shared/ui/Chip'
import { getNeedsYou, type NeedsYouItem, type NeedsYouKind } from './feedApi'

function needsYouMeta(kind: NeedsYouKind): { label: string; icon: LucideIcon; tone: ChipTone } {
  switch (kind) {
    case 'approval':
      return { label: 'Approval', icon: CheckSquare, tone: 'warning' }
    case 'question':
      return { label: 'Question', icon: HelpCircle, tone: 'warning' }
    case 'decision':
      return { label: 'Decision', icon: Hand, tone: 'warning' }
    case 'testsFailed':
      return { label: 'Tests failed', icon: XCircle, tone: 'danger' }
    case 'conflict':
      return { label: 'Conflict', icon: GitMerge, tone: 'danger' }
    case 'ciFailed':
      return { label: 'CI failed', icon: ShieldAlert, tone: 'danger' }
    case 'quota':
      return { label: 'Quota', icon: Gauge, tone: 'warning' }
    default:
      return { label: 'Failed', icon: AlertTriangle, tone: 'danger' }
  }
}

function formatSince(timestamp: number): string {
  const diffSeconds = Math.max(0, Math.floor((Date.now() - timestamp) / 1000))

  if (diffSeconds < 60) {
    return `${diffSeconds}s ago`
  }

  const minutes = Math.floor(diffSeconds / 60)

  if (minutes < 60) {
    return `${minutes}m ago`
  }

  const hours = Math.floor(minutes / 60)

  if (hours < 24) {
    return `${hours}h ago`
  }

  const days = Math.floor(hours / 24)
  return `${days}d ago`
}

export interface NeedsYouBadgeProps {
  projectId: string
  className?: string
}

export function NeedsYouBadge({ projectId, className }: NeedsYouBadgeProps) {
  const realtime = useRealtime()
  const [count, setCount] = useState<number>(0)

  const refresh = useCallback(async () => {
    try {
      const response = await getNeedsYou(projectId)
      setCount(response.items.length)
    } catch {
      // Badge stays quiet on transient failures.
    }
  }, [projectId])

  useEffect(() => {
    const controller = new AbortController()

    void getNeedsYou(projectId, controller.signal)
      .then((response) => {
        if (!controller.signal.aborted) {
          setCount(response.items.length)
        }
      })
      .catch(() => undefined)

    return () => controller.abort()
  }, [projectId])

  useRealtimeEvents(
    realtime,
    ['needsYouChanged'],
    projectId,
    useCallback(
      (events) => {
        const last = events?.[events.length - 1]
        const nextCount = (last?.payload as { count?: unknown } | undefined)?.count

        if (typeof nextCount === 'number') {
          setCount(nextCount)
          return
        }

        void refresh()
      },
      [refresh],
    ),
  )

  if (count <= 0) {
    return null
  }

  return (
    <span
      aria-label={`${count} ${count === 1 ? 'item needs' : 'items need'} you`}
      className={`inline-flex min-w-5 items-center justify-center rounded-pill bg-tint-amber px-1.5 py-0.5 text-meta font-semibold tabular-nums text-foreground ${className ?? ''}`}
    >
      <Hand aria-hidden="true" className="mr-1 size-3 shrink-0 text-warning" />
      <span>{count}</span>
    </span>
  )
}

export interface NeedsYouProps {
  projectId: string
  onOpenTicket: (ticketId: string) => void
  className?: string
}

export function NeedsYou({ projectId, onOpenTicket, className }: NeedsYouProps) {
  const realtime = useRealtime()
  const [items, setItems] = useState<NeedsYouItem[]>([])
  const [resolvedProjectId, setResolvedProjectId] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)

  const load = useCallback(async () => {
    try {
      const response = await getNeedsYou(projectId)
      setItems(response.items)
      setError(null)
    } catch (err: unknown) {
      setError(apiErrorMessage(err, 'Could not load items waiting for you.'))
    } finally {
      setResolvedProjectId(projectId)
    }
  }, [projectId])

  useEffect(() => {
    const controller = new AbortController()

    void getNeedsYou(projectId, controller.signal)
      .then((response) => {
        if (!controller.signal.aborted) {
          setItems(response.items)
          setError(null)
          setResolvedProjectId(projectId)
        }
      })
      .catch((err: unknown) => {
        if (!controller.signal.aborted) {
          setError(apiErrorMessage(err, 'Could not load items waiting for you.'))
          setResolvedProjectId(projectId)
        }
      })

    return () => controller.abort()
  }, [projectId])

  useRealtimeEvents(
    realtime,
    ['needsYouChanged'],
    projectId,
    useCallback(() => {
      void load()
    }, [load]),
  )

  const loading = resolvedProjectId !== projectId

  return (
    <section aria-label="Needs you" className={`flex flex-col gap-2 ${className ?? ''}`}>
      <header className="flex items-center justify-between gap-2">
        <h2 className="flex items-center gap-1.5 text-ui font-semibold text-foreground">
          <Hand aria-hidden="true" className="size-4 text-warning" />
          <span>Needs you</span>
        </h2>
        {!loading && !error && (
          <span className="rounded-pill bg-muted px-2 py-0.5 font-mono text-code tabular-nums text-muted-foreground">
            {items.length}
          </span>
        )}
      </header>

      {loading ? (
        <div role="status" className="flex items-center gap-2 rounded-card border border-border bg-surface p-4 text-ui text-muted-foreground">
          <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
          <span>Loading items…</span>
        </div>
      ) : error ? (
        <CalmError
          message={error}
          actionLabel="Retry"
          actionIcon={RefreshCw}
          onAction={() => void load()}
        />
      ) : items.length === 0 ? (
        <p className="rounded-card border border-border bg-surface p-4 text-center text-ui text-muted-foreground">
          Nothing is waiting for you right now.
        </p>
      ) : (
        <ul className="flex flex-col gap-2">
          {items.map((item) => {
            const meta = needsYouMeta(item.kind)
            return (
              <li key={item.id}>
                <button
                  type="button"
                  onClick={() => onOpenTicket(item.ticketId)}
                  className="flex w-full cursor-pointer flex-col gap-1.5 rounded-card border border-border bg-card p-3 text-left shadow-card transition-colors duration-150 hover:bg-muted/60"
                >
                  <div className="flex flex-wrap items-center justify-between gap-2">
                    <div className="flex items-center gap-2">
                      <code className="font-mono text-code font-semibold text-foreground">
                        {item.ticketKey}
                      </code>
                      <Chip tone={meta.tone} icon={meta.icon}>
                        {meta.label}
                      </Chip>
                    </div>
                    <span className="text-meta text-muted-foreground">{formatSince(item.since)}</span>
                  </div>
                  <p className="text-ui text-foreground">{item.text}</p>
                </button>
              </li>
            )
          })}
        </ul>
      )}
    </section>
  )
}
