import { useEffect, useLayoutEffect, useRef, useState } from 'react'
import { Brain, FilePen, FileText, Globe, Info, ListTodo, Loader2, MousePointerClick, PenLine, Search, TerminalSquare, Wrench, XCircle, type LucideIcon } from 'lucide-react'
import type { ActivityItem, ActivityKind, AgentActivity } from './agentActivity'

const ICONS: Record<ActivityKind, LucideIcon> = {
  thinking: Brain,
  read: FileText,
  edit: FilePen,
  command: TerminalSquare,
  search: Search,
  web: Globe,
  plan: ListTodo,
  browser: MousePointerClick,
  tool: Wrench,
  answer: PenLine,
  notice: Info,
}

const SHOWN = 200
const QUIET_MS = 10_000

function clock(ms: number): string {
  const seconds = Math.max(0, Math.floor(ms / 1000))
  return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`
}

/** The current time, every second while something runs. */
export function useClock(running: boolean): number {
  const [now, setNow] = useState(() => Date.now())

  useEffect(() => {
    if (!running) {
      return undefined
    }

    const timer = window.setInterval(() => setNow(Date.now()), 1000)
    return () => window.clearInterval(timer)
  }, [running])

  return now
}

interface Props {
  activity: AgentActivity
  /** When the work started. */
  startedAt: number
  /** Who works, such as "Codex". */
  agent?: string | null
}

/** Live: what the model thinks and does, with the time since the start. */
export function AgentActivityLog({ activity, startedAt, agent }: Props) {
  const listRef = useRef<HTMLOListElement>(null)
  const followRef = useRef(true)
  const now = useClock(true)
  const { items, model, lastAt } = activity
  const shown = items.slice(-SHOWN)
  const silent = lastAt !== null && now - lastAt > QUIET_MS ? now - lastAt : 0

  useLayoutEffect(() => {
    if (listRef.current && followRef.current) {
      listRef.current.scrollTop = listRef.current.scrollHeight
    }
  }, [items])

  return (
    <div className="flex flex-col gap-1.5">
      <p className="flex flex-wrap items-center gap-x-2 text-meta text-muted-foreground">
        <span className="font-mono tabular-nums text-foreground">{clock(now - startedAt)}</span>
        {[agent, model].filter(Boolean).join(' · ')}
        {items.length > 0 && <span>· {items.length} {items.length === 1 ? 'step' : 'steps'}</span>}
      </p>
      {shown.length > 0 && (
        <ol
          ref={listRef}
          role="log"
          aria-live="off"
          aria-label="What the agent is doing"
          tabIndex={0}
          onScroll={(e) => {
            const el = e.currentTarget
            followRef.current = el.scrollHeight - el.scrollTop - el.clientHeight < 24
          }}
          className="flex max-h-72 flex-col gap-1 overflow-y-auto rounded-card border border-border bg-surface px-3 py-2"
        >
          {shown.map((item) => (
            <Row key={item.id} item={item} since={item.at - startedAt} />
          ))}
        </ol>
      )}
      <p role="status" className="flex items-center gap-1.5 text-meta text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-3.5 shrink-0 animate-spin motion-reduce:animate-none" />
        {items.length === 0
          ? 'Waiting for the first answer of the model…'
          : silent > 0
            ? `The model is still working. Nothing new for ${clock(silent)}.`
            : 'Working…'}
      </p>
    </div>
  )
}

function Row({ item, since }: { item: ActivityItem; since: number }) {
  const Icon = item.state === 'failed' ? XCircle : ICONS[item.kind]
  const thinking = item.kind === 'thinking'
  return (
    <li className="flex items-start gap-2 text-ui">
      <span className="mt-0.5 w-10 shrink-0 text-right font-mono text-code tabular-nums text-muted-foreground">{clock(since)}</span>
      <Icon
        aria-hidden="true"
        className={`mt-0.5 size-4 shrink-0 ${item.state === 'failed' ? 'text-danger' : item.state === 'running' ? 'text-running' : 'text-muted-foreground'}`}
      />
      {thinking ? (
        <span className="min-w-0 flex-1 whitespace-pre-wrap break-words text-muted-foreground">
          <span className="sr-only">Thinks: </span>
          {item.detail?.replaceAll('**', '').trim()}
        </span>
      ) : (
        <span className="min-w-0 flex-1 break-words text-foreground">
          {item.label}
          {item.detail && <span className="font-mono text-code"> {shorten(item)}</span>}
          {item.state === 'failed' && <span className="text-danger"> · failed</span>}
        </span>
      )}
    </li>
  )
}

/** The end of a long path says more than its start. */
function shorten({ kind, detail }: ActivityItem): string {
  const value = detail ?? ''

  if (kind === 'read' || kind === 'edit') {
    const parts = value.split(/[\\/]/)
    return parts.length > 4 ? `…/${parts.slice(-3).join('/')}` : value
  }

  return value.length > 240 ? `${value.slice(0, 240)}…` : value
}
