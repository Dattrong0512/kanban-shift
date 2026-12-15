import { AlertTriangle, Inbox, ListChecks } from 'lucide-react'
import type { TicketCard } from '../../lib/jira'

/** Workflow columns (plan §7). `id` matches tickets.board_column on the server. */
export const WORKFLOW_COLUMNS = ['Backlog', 'Explain', 'Plan', 'Plan Review', 'Implement', 'Testing', 'Code Review', 'Done'] as const

export function columnId(name: string) {
  return name.toLowerCase().replace(/\s+/g, '_')
}

interface Props {
  tickets?: TicketCard[]
  selectedId?: string | null
  onSelect?: (ticketId: string) => void
}

export function Board({ tickets = [], selectedId = null, onSelect }: Props) {
  return (
    <div className="flex h-full gap-3 overflow-x-auto p-3" aria-label="Kanban board">
      {WORKFLOW_COLUMNS.map((name) => {
        const cards = tickets.filter((t) => t.column === columnId(name))
        return (
          <section
            key={name}
            aria-labelledby={`col-${columnId(name)}`}
            className="flex h-full w-[var(--layout-column)] shrink-0 flex-col rounded-card border border-border bg-surface"
          >
            <header className="flex h-9 shrink-0 items-center justify-between border-b border-border px-3">
              <h2 id={`col-${columnId(name)}`} className="text-[13px] font-semibold">
                {name}
              </h2>
              <span className="font-mono text-[12px] text-muted-foreground" aria-label={`${cards.length} tickets`}>
                {cards.length}
              </span>
            </header>
            {cards.length === 0 ? (
              <div className="flex flex-1 flex-col items-center justify-center gap-1 p-4 text-center text-[12px] text-muted-foreground">
                <Inbox aria-hidden="true" className="size-4" />
                <span>No tickets</span>
              </div>
            ) : (
              <ul className="flex min-h-0 flex-1 flex-col gap-2 overflow-y-auto p-2">
                {cards.map((t) => (
                  <li key={t.id}>
                    <TicketCardView ticket={t} selected={t.id === selectedId} onSelect={onSelect} />
                  </li>
                ))}
              </ul>
            )}
          </section>
        )
      })}
    </div>
  )
}

function TicketCardView({ ticket, selected, onSelect }: { ticket: TicketCard; selected: boolean; onSelect?: (id: string) => void }) {
  return (
    <button
      type="button"
      onClick={() => onSelect?.(ticket.id)}
      aria-pressed={selected}
      aria-label={`${ticket.issueKey} ${ticket.title}`}
      className={`flex w-full flex-col gap-1.5 rounded-card border bg-card p-2 text-left transition-colors duration-150 hover:border-primary/60 ${
        selected ? 'border-primary' : 'border-border'
      }`}
    >
      <span className="flex items-center gap-2 text-[12px] text-muted-foreground">
        <span className="font-mono">{ticket.issueKey}</span>
        {ticket.type && <span>{ticket.type}</span>}
        {ticket.version > 1 && <span className="ml-auto font-mono">v{ticket.version}</span>}
      </span>
      <span className="line-clamp-3 text-[13px] font-medium">{ticket.title}</span>
      <span className="flex flex-wrap items-center gap-1.5 text-[12px]">
        {ticket.jiraStatus && <span className="rounded-badge border border-border px-1.5 text-muted-foreground">{ticket.jiraStatus}</span>}
        {ticket.acFound ? (
          <span className="inline-flex items-center gap-1 text-muted-foreground">
            <ListChecks aria-hidden="true" className="size-3.5" /> {ticket.acCount} AC
          </span>
        ) : (
          <span className="inline-flex items-center gap-1 text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5" /> No AC
          </span>
        )}
      </span>
    </button>
  )
}
