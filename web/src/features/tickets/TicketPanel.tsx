import { useCallback, useEffect, useState } from 'react'
import { AlertTriangle, CheckCircle2, CircleDot, ExternalLink, Loader2, MinusCircle, PencilLine, PlusCircle, RefreshCw, Trash2, XCircle, type LucideIcon } from 'lucide-react'
import { ApiError } from '../../lib/api'
import { getTicket, getTicketComments, refreshTicket, removeTicket, type AcState, type JiraComment, type TicketDetail } from '../../lib/jira'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import { TICKET_EVENTS } from './useTickets'
import { TicketWatch } from './TicketWatch'
import { CompareVersions } from './CompareVersions'
import { Markdown } from '../../components/Markdown'

interface PanelAlert {
  message: string
  reauthRequired: boolean
}

function isJiraConnectedEvent(event: EventEnvelope): boolean {
  if (event.type !== 'JiraConnectionChanged' || !event.payload || typeof event.payload !== 'object') {
    return false
  }

  return (event.payload as { status?: unknown }).status === 'connected'
}

function TicketAlert({ alert, className = '' }: { alert: PanelAlert; className?: string }) {
  const classes = `flex items-center gap-1 text-[12px] ${alert.reauthRequired ? 'text-warning' : 'text-danger'}${className ? ` ${className}` : ''}`

  return (
    <p role="alert" className={classes}>
      {alert.reauthRequired ? (
        <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
      ) : (
        <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
      )}
      <span>{alert.reauthRequired ? `Reconnect required — ${alert.message}` : alert.message}</span>
    </p>
  )
}

const AC_STATE: Record<AcState, { icon: LucideIcon; label: string; tone: string }> = {
  active: { icon: CircleDot, label: 'Unchanged', tone: 'text-muted-foreground' },
  added: { icon: PlusCircle, label: 'New', tone: 'text-success' },
  modified: { icon: PencilLine, label: 'Changed', tone: 'text-warning' },
  removed: { icon: MinusCircle, label: 'Removed', tone: 'text-danger' },
}

interface Props {
  ticketId: string
  projectId: string
  realtime: Realtime | null
  onRemoved?: () => void
}

/** Ticket tab of the right panel: Jira content, AC with stable ids and their change state, version history. */
export function TicketPanel({ ticketId, projectId, realtime, onRemoved }: Props) {
  const [ticket, setTicket] = useState<TicketDetail | null>(null)
  const [error, setError] = useState<PanelAlert | null>(null)
  const [busy, setBusy] = useState<'refresh' | 'remove' | null>(null)
  const [notice, setNotice] = useState<string | null>(null)

  const load = useCallback(() => {
    getTicket(ticketId)
      .then((t) => {
        setTicket(t)
        setError(null)
      })
      .catch((e: unknown) =>
        setError({
          message: e instanceof ApiError ? e.message : 'Could not load the ticket.',
          reauthRequired: false,
        }),
      )
  }, [ticketId])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, TICKET_EVENTS, projectId, load)

  useEffect(() => {
    if (!realtime) {
      return undefined
    }

    return realtime.subscribe((batch) => {
      if (batch.some(isJiraConnectedEvent)) {
        setError((current) => (current?.reauthRequired ? null : current))
      }
    })
  }, [realtime])

  const refresh = async () => {
    setBusy('refresh')
    setNotice(null)
    setError(null)

    try {
      const r = await refreshTicket(ticketId)
      setNotice(r.outcome === 'updated' ? `Jira changed: version ${r.version} created.` : 'Already up to date with Jira.')
      load()
    } catch (e) {
      setError({
        message: e instanceof ApiError ? e.message : 'Refresh failed.',
        reauthRequired: e instanceof ApiError && e.code === 'reauth_required',
      })
    } finally {
      setBusy(null)
    }
  }

  const remove = async () => {
    if (!window.confirm('Remove this ticket from the board? Jira is not changed.')) {
      return
    }

    setBusy('remove')

    try {
      await removeTicket(ticketId)
      onRemoved?.()
    } catch (e) {
      setError({
        message: e instanceof ApiError ? e.message : 'Could not remove the ticket.',
        reauthRequired: false,
      })
      setBusy(null)
    }
  }

  if (!ticket) {
    return error ? (
      <p role="alert" className="flex items-center gap-1 p-3 text-danger">
        <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
        <span>{error.message}</span>
      </p>
    ) : (
      <p className="flex items-center gap-2 p-3 text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin" /> Loading ticket…
      </p>
    )
  }

  const activeAc = ticket.acceptanceCriteria.filter((a) => a.state !== 'removed').length

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-y-auto">
      <header className="flex flex-col gap-1 border-b border-border p-3">
        <p className="flex items-center gap-2 text-[12px] text-muted-foreground">
          <span className="font-mono">{ticket.issueKey}</span>
          {ticket.type && <span>{ticket.type}</span>}
          {ticket.priority && <span>· {ticket.priority}</span>}
          <span className="ml-auto font-mono">v{ticket.version}</span>
        </p>
        <h2 className="text-[15px] font-semibold">{ticket.title}</h2>
        <div className="flex flex-wrap items-center gap-2 text-[12px]">
          {ticket.jiraStatus && <span className="rounded-badge border border-border px-1.5">{ticket.jiraStatus}</span>}
          {ticket.labels.map((l) => (
            <span key={l} className="rounded-badge bg-muted px-1.5 text-muted-foreground">
              {l}
            </span>
          ))}
        </div>
        <div className="mt-1 flex gap-2">
          <button
            type="button"
            onClick={() => void refresh()}
            disabled={busy !== null}
            className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 text-[12px] font-semibold disabled:opacity-50"
          >
            {busy === 'refresh' ? <Loader2 aria-hidden="true" className="size-3.5 animate-spin" /> : <RefreshCw aria-hidden="true" className="size-3.5" />}
            Refresh from Jira
          </button>
          {ticket.jiraUrl && (
            <a
              href={ticket.jiraUrl}
              target="_blank"
              rel="noreferrer noopener"
              className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 text-[12px] font-semibold"
            >
              <ExternalLink aria-hidden="true" className="size-3.5" /> Open in Jira
            </a>
          )}
          <button
            type="button"
            onClick={() => void remove()}
            disabled={busy !== null}
            aria-label="Remove ticket from board"
            title="Remove ticket from board"
            className="ml-auto inline-flex size-7 items-center justify-center rounded-card text-muted-foreground hover:bg-muted hover:text-danger disabled:opacity-50"
          >
            <Trash2 aria-hidden="true" className="size-3.5" />
          </button>
        </div>
        {notice && (
          <p role="status" className="flex items-center gap-1 text-[12px] text-success">
            <CheckCircle2 aria-hidden="true" className="size-3.5" /> {notice}
          </p>
        )}
        {error && <TicketAlert alert={error} />}
      </header>

      <TicketWatch ticketId={ticket.id} realtime={realtime} />
      <section aria-label="Acceptance criteria" className="border-b border-border p-3">
        <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Acceptance criteria ({activeAc})</h3>
        {ticket.acceptanceCriteria.length === 0 ? (
          <p className="text-[13px] text-warning">No acceptance criteria found in Jira. The Explain step will propose them for you to confirm.</p>
        ) : (
          <ul className="flex flex-col gap-1.5">
            {ticket.acceptanceCriteria.map((a) => {
              const s = AC_STATE[a.state]
              return (
                <li key={a.key} className={`flex gap-2 text-[13px] ${a.state === 'removed' ? 'text-muted-foreground' : ''}`}>
                  <span className="w-11 shrink-0 font-mono text-[12px] text-muted-foreground">{a.key}</span>
                  <span className={`min-w-0 flex-1 ${a.state === 'removed' ? 'line-through' : ''}`}>{a.text}</span>
                  {a.state !== 'active' && (
                    <span className={`inline-flex shrink-0 items-start gap-1 text-[12px] ${s.tone}`}>
                      <s.icon aria-hidden="true" className="mt-0.5 size-3.5" /> {s.label}
                    </span>
                  )}
                </li>
              )
            })}
          </ul>
        )}
      </section>

      <section aria-label="Description" className="border-b border-border p-3">
        <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Description</h3>
        {ticket.description.trim().length > 0 ? (
          <Markdown text={ticket.description} className="text-[13px]" />
        ) : (
          <p className="text-[13px] text-muted-foreground">No description.</p>
        )}
      </section>

      {ticket.links.length > 0 && (
        <section aria-label="Related issues" className="border-b border-border p-3">
          <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Related issues ({ticket.links.length})</h3>
          <ul className="flex flex-col gap-1 text-[13px]">
            {ticket.links.map((l) => (
              <li key={`${l.relation}:${l.key}`} className="flex items-baseline gap-2">
                <span className="w-24 shrink-0 text-[12px] text-muted-foreground">{l.relation}</span>
                {ticket.jiraUrl ? (
                  <a
                    href={ticket.jiraUrl.replace(/\/browse\/[^/]+$/, `/browse/${encodeURIComponent(l.key)}`)}
                    target="_blank"
                    rel="noreferrer noopener"
                    className="shrink-0 font-mono text-[12px] text-link underline"
                  >
                    {l.key}
                  </a>
                ) : (
                  <span className="shrink-0 font-mono text-[12px]">{l.key}</span>
                )}
                <span className="min-w-0 flex-1 truncate" title={l.summary ?? undefined}>
                  {l.summary}
                </span>
                {l.status && <span className="shrink-0 text-[12px] text-muted-foreground">{l.status}</span>}
              </li>
            ))}
          </ul>
        </section>
      )}

      <Comments ticketId={ticket.id} count={ticket.commentCount} realtime={realtime} />

      <section aria-label="Versions" className="p-3">
        <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Versions</h3>
        {ticket.versions.length > 1 && <CompareVersions key={ticket.version} ticket={ticket} />}
        <ol className="flex flex-col gap-1 text-[12px]">
          {ticket.versions.map((v) => (
            <li key={v.number} className="flex gap-2">
              <span className="w-8 shrink-0 font-mono">v{v.number}</span>
              <span className="min-w-0 flex-1">{v.changeSummary}</span>
              <time className="shrink-0 text-muted-foreground" dateTime={new Date(v.createdAt).toISOString()}>
                {new Date(v.createdAt).toLocaleString()}
              </time>
            </li>
          ))}
        </ol>
      </section>
    </div>
  )
}

function Comments({ ticketId, count, realtime }: { ticketId: string; count: number; realtime: Realtime | null }) {
  const [comments, setComments] = useState<JiraComment[] | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<PanelAlert | null>(null)

  useEffect(() => {
    if (!realtime) {
      return undefined
    }

    return realtime.subscribe((batch) => {
      if (batch.some(isJiraConnectedEvent)) {
        setError((current) => (current?.reauthRequired ? null : current))
      }
    })
  }, [realtime])

  if (count === 0) {
    return null
  }

  const load = async () => {
    setBusy(true)
    setError(null)

    try {
      setComments((await getTicketComments(ticketId)).comments)
    } catch (e) {
      setError({
        message: e instanceof ApiError ? e.message : 'Could not load comments.',
        reauthRequired: e instanceof ApiError && e.code === 'reauth_required',
      })
    } finally {
      setBusy(false)
    }
  }

  return (
    <section aria-label="Comments" className="border-b border-border p-3">
      <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Comments ({count})</h3>
      {comments === null ? (
        <button
          type="button"
          onClick={() => void load()}
          disabled={busy}
          className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 text-[12px] font-semibold disabled:opacity-50"
        >
          {busy && <Loader2 aria-hidden="true" className="size-3.5 animate-spin" />}
          Load comments
        </button>
      ) : (
        <ol className="flex flex-col gap-2">
          {comments.map((c) => (
            <li key={c.id} className="rounded-card border border-border p-2">
              <p className="mb-1 text-[12px] text-muted-foreground">
                {c.author ?? 'Unknown'}
                {c.created && <span> · {c.created}</span>}
              </p>
              <Markdown text={c.body} className="text-[13px]" />
            </li>
          ))}
        </ol>
      )}
      {error && <TicketAlert alert={error} className="mt-1" />}
    </section>
  )
}
