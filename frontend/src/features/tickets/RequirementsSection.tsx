import { useEffect, useState } from 'react'
import {
  AlertTriangle,
  CircleDot,
  Loader2,
  MinusCircle,
  PencilLine,
  PlusCircle,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { Markdown } from '../../shared/ui/Markdown'
import { JiraCommentBody } from './JiraCommentBody'
import { apiErrorMessage, isReauthError } from '../../lib/api'
import { getTicketComments, type AcState, type JiraComment, type TicketDetail } from '../jira/jiraApi'
import type { EventEnvelope, Realtime } from '../../lib/realtime'
import type { WorkflowAc } from '../workflow/workflowApi'

export interface PanelAlert {
  message: string
  reauthRequired: boolean
}

export function isJiraConnectedEvent(event: EventEnvelope): boolean {
  if (event.type !== 'JiraConnectionChanged' || !event.payload || typeof event.payload !== 'object') {
    return false
  }

  return (event.payload as { status?: unknown }).status === 'connected'
}

export function TicketAlert({ alert, className = '' }: { alert: PanelAlert; className?: string }) {
  const classes = [
    'flex items-center gap-1.5 text-[12px]',
    alert.reauthRequired ? 'text-warning' : 'text-danger',
    className,
  ]
    .filter(Boolean)
    .join(' ')

  return (
    <p role="alert" className={classes}>
      {alert.reauthRequired ? (
        <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
      ) : (
        <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
      )}
      <span>
        <InlineCodeText text={alert.reauthRequired ? `Reconnect required — ${alert.message}` : alert.message} />
      </span>
    </p>
  )
}

function safeExternalUrl(raw: string | null | undefined): string | null {
  if (!raw) {
    return null
  }

  try {
    const parsed = new URL(raw)
    if (parsed.protocol === 'https:' || parsed.protocol === 'http:') {
      return parsed.toString()
    }
  } catch {
    return null
  }

  return null
}

const AC_STATE: Record<AcState, { icon: LucideIcon; label: string; tone: string }> = {
  active: { icon: CircleDot, label: 'Unchanged', tone: 'text-muted-foreground' },
  added: { icon: PlusCircle, label: 'New', tone: 'text-success' },
  modified: { icon: PencilLine, label: 'Changed', tone: 'text-warning' },
  removed: { icon: MinusCircle, label: 'Removed', tone: 'text-danger' },
}

interface Props {
  ticket: TicketDetail
  workflowAc: WorkflowAc | null
  realtime: Realtime | null
}

/** Overview section 4: Jira requirements & AC, collapsed to 4 lines by default with "Show more" / "Show less". */
export function RequirementsSection({ ticket, workflowAc, realtime }: Props) {
  const [expanded, setExpanded] = useState(false)

  const activeJiraAc = ticket.acceptanceCriteria.filter((a) => a.state !== 'removed').length
  const confirmedWorkflowAc = workflowAc && workflowAc.status === 'confirmed' ? workflowAc : null
  const totalAc = activeJiraAc > 0 ? activeJiraAc : (confirmedWorkflowAc?.items.length ?? 0)
  const hasDescription = ticket.description.trim().length > 0

  return (
    <Card as="section" padding="md" aria-label="Requirements" className="flex flex-col gap-2.5">
      <div className="flex items-center gap-2">
        <h3 className="text-[13px] font-semibold text-muted-foreground">Requirements</h3>
        <span className="text-[12px] text-muted-foreground">
          {totalAc > 0 ? `${totalAc} AC` : 'No AC'}
          {ticket.commentCount > 0 ? ` · ${ticket.commentCount} ${ticket.commentCount === 1 ? 'comment' : 'comments'}` : ''}
        </span>
        <button
          type="button"
          aria-expanded={expanded}
          onClick={() => setExpanded((prev) => !prev)}
          className="ml-auto cursor-pointer rounded-pill px-2 py-0.5 text-[13px] font-medium text-link transition-colors duration-150 ease-out hover:bg-muted"
        >
          {expanded ? 'Show less' : 'Show more'}
        </button>
      </div>

      {!expanded ? (
        <div className="line-clamp-4 text-[13px] text-foreground">
          {hasDescription ? (
            <Markdown text={ticket.description} className="text-[13px]" />
          ) : ticket.acceptanceCriteria.length > 0 ? (
            <ul className="flex flex-col gap-1">
              {ticket.acceptanceCriteria
                .filter((a) => a.state !== 'removed')
                .slice(0, 4)
                .map((a) => (
                  <li key={a.key} className="flex gap-2">
                    <span className="w-11 shrink-0 font-mono text-[12.5px] text-muted-foreground">{a.key}</span>
                    <span className="min-w-0 flex-1 truncate">{a.text}</span>
                  </li>
                ))}
            </ul>
          ) : confirmedWorkflowAc ? (
            <ul className="flex flex-col gap-1">
              {confirmedWorkflowAc.items.slice(0, 4).map((a) => (
                <li key={a.key} className="flex gap-2">
                  <span className="w-11 shrink-0 font-mono text-[12.5px] text-muted-foreground">{a.key}</span>
                  <span className="min-w-0 flex-1 truncate">{a.text}</span>
                </li>
              ))}
            </ul>
          ) : (
            <p className="text-muted-foreground">No description or acceptance criteria in Jira.</p>
          )}
        </div>
      ) : (
        <div className="flex flex-col gap-3">
          {(ticket.type || ticket.priority || ticket.jiraStatus || ticket.labels.length > 0) && (
            <div className="flex flex-wrap items-center gap-2 text-[12px] text-muted-foreground">
              {ticket.type && <span>{ticket.type}</span>}
              {ticket.priority && <span>· {ticket.priority}</span>}
              {ticket.jiraStatus && <span className="rounded-pill border border-border px-2 py-0.5">{ticket.jiraStatus}</span>}
              {ticket.labels.map((label) => (
                <span key={label} className="rounded-pill bg-muted px-2 py-0.5">
                  {label}
                </span>
              ))}
            </div>
          )}

          <section aria-label="Acceptance criteria" className="flex flex-col gap-1.5 border-t border-border pt-2.5">
            <h4 className="text-[13px] font-semibold text-muted-foreground">
              {ticket.acceptanceCriteria.length > 0
                ? `Acceptance criteria (${activeJiraAc})`
                : confirmedWorkflowAc
                  ? `Acceptance criteria · ${confirmedWorkflowAc.source === 'jira' ? 'from Jira' : 'KanbanShift-defined'}`
                  : 'Acceptance criteria (0)'}
            </h4>
            {ticket.acceptanceCriteria.length > 0 ? (
              <ul className="flex flex-col gap-1.5">
                {ticket.acceptanceCriteria.map((a) => {
                  const s = AC_STATE[a.state]
                  return (
                    <li key={a.key} className={`flex gap-2 text-[13px] ${a.state === 'removed' ? 'text-muted-foreground' : ''}`}>
                      <span className="w-12 shrink-0 font-mono text-[12.5px] text-muted-foreground">{a.key}</span>
                      <span className={`min-w-0 flex-1 ${a.state === 'removed' ? 'line-through' : ''}`}>{a.text}</span>
                      {a.state !== 'active' && (
                        <span className={`inline-flex shrink-0 items-start gap-1 text-[12px] font-medium ${s.tone}`}>
                          <s.icon aria-hidden="true" className="mt-0.5 size-3.5" /> {s.label}
                        </span>
                      )}
                    </li>
                  )
                })}
              </ul>
            ) : confirmedWorkflowAc ? (
              <ul className="flex flex-col gap-1.5 text-[13px]">
                {confirmedWorkflowAc.items.map((a) => (
                  <li key={a.key} className="flex gap-2">
                    <span className="w-12 shrink-0 font-mono text-[12.5px] text-muted-foreground">{a.key}</span>
                    <span className="min-w-0 flex-1">{a.text}</span>
                  </li>
                ))}
              </ul>
            ) : (
              <p className="text-[13px] text-muted-foreground">No acceptance criteria in Jira. Workflow uses the description and linked context.</p>
            )}
          </section>

          <section aria-label="Description" className="flex flex-col gap-1.5 border-t border-border pt-2.5">
            <h4 className="text-[13px] font-semibold text-muted-foreground">Description</h4>
            {hasDescription ? (
              <Markdown text={ticket.description} className="text-[13px]" />
            ) : (
              <p className="text-[13px] text-muted-foreground">No description.</p>
            )}
          </section>

          {ticket.links.length > 0 && (
            <section aria-label="Related issues" className="flex flex-col gap-1.5 border-t border-border pt-2.5">
              <h4 className="text-[13px] font-semibold text-muted-foreground">Related issues ({ticket.links.length})</h4>
              <ul className="flex flex-col gap-2 text-[13px]">
                {ticket.links.map((l) => {
                  const href =
                    safeExternalUrl(l.url) ??
                    (ticket.jiraUrl ? safeExternalUrl(ticket.jiraUrl.replace(/\/browse\/[^/]+$/, `/browse/${encodeURIComponent(l.key)}`)) : null)
                  return (
                    <li key={`${l.relation}:${l.key}`} className="flex flex-col gap-0.5">
                      <div className="flex flex-wrap items-baseline gap-2">
                        <span className="shrink-0 text-[12px] text-muted-foreground">{l.relation}</span>
                        {href ? (
                          <a
                            href={href}
                            target="_blank"
                            rel="noreferrer noopener"
                            className="shrink-0 font-mono text-[12.5px] text-link underline"
                          >
                            {l.key}
                          </a>
                        ) : (
                          <span className="shrink-0 font-mono text-[12.5px]">{l.key}</span>
                        )}
                        {l.summary && <span className="min-w-0 flex-1 break-words text-foreground">{l.summary}</span>}
                        {l.status && <span className="shrink-0 text-[12px] text-muted-foreground">{l.status}</span>}
                        {(l.accessStatus === 'inaccessible' || l.accessStatus === 'omitted') && (
                          <span className="shrink-0 text-[12px] text-muted-foreground">({l.accessStatus})</span>
                        )}
                      </div>
                      {l.description && (
                        <p className="line-clamp-3 break-words text-[12px] text-muted-foreground">{l.description}</p>
                      )}
                    </li>
                  )
                })}
              </ul>
            </section>
          )}

          <Comments ticketId={ticket.id} count={ticket.commentCount} jiraUrl={ticket.jiraUrl} realtime={realtime} />
        </div>
      )}
    </Card>
  )
}

function formatCommentDate(raw: string): string {
  const timestamp = Date.parse(raw)
  if (!Number.isFinite(timestamp)) {
    return raw
  }

  return new Date(timestamp).toLocaleString()
}

function Comments({
  ticketId,
  count,
  jiraUrl,
  realtime,
}: {
  ticketId: string
  count: number
  jiraUrl: string | null
  realtime: Realtime | null
}) {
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
        message: apiErrorMessage(e, 'Could not load comments.'),
        reauthRequired: isReauthError(e),
      })
    } finally {
      setBusy(false)
    }
  }

  return (
    <section aria-label="Comments" className="flex flex-col gap-2 border-t border-border pt-2.5">
      <h4 className="text-[13px] font-semibold text-muted-foreground">Comments ({count})</h4>
      {comments === null ? (
        <div>
          <Button variant="secondary" onClick={() => void load()} disabled={busy} className="h-8 px-3 text-[12px]">
            {busy && <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" />}
            Load comments
          </Button>
        </div>
      ) : (
        <ol className="flex flex-col gap-2">
          {comments.map((c) => (
            <li key={c.id} className="min-w-0 rounded-card border border-border bg-surface p-3 [overflow-wrap:anywhere]">
              <p className="mb-1.5 flex flex-wrap items-baseline gap-x-1.5 text-[12px] text-muted-foreground">
                <span className="font-semibold text-foreground">{c.author ?? 'Unknown'}</span>
                {c.created && (
                  <time dateTime={c.created} title={c.created}>
                    · {formatCommentDate(c.created)}
                  </time>
                )}
              </p>
              <JiraCommentBody body={c.body} jiraUrl={jiraUrl} />
            </li>
          ))}
        </ol>
      )}
      {error && <TicketAlert alert={error} />}
    </section>
  )
}
