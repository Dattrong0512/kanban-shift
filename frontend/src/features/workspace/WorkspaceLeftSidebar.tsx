import { memo, useMemo, useState } from 'react'
import { Search, X } from 'lucide-react'
import { useWorkflowCardsMap } from '../board/useWorkflowCards'
import type { TicketDiffStats } from '../git/gitApi'
import { useTicketsList } from '../tickets/useTickets'
import { ticketStatusMeta } from '../workflow/WorkflowBadge'
import type { Column, Substate } from '../workflow/workflowApi'

export interface WorkspaceLeftSidebarProps {
  projectId: string
  activeTicketId: string
  activeDiffStats?: TicketDiffStats | null
  diffStatsByTicket?: ReadonlyMap<string, TicketDiffStats>
  onSelectTicket: (ticketId: string) => void
  onClose: () => void
}

function formatRelativeTime(timestampMs: number): string {
  if (!Number.isFinite(timestampMs) || timestampMs <= 0) {
    return ''
  }

  const diffSeconds = Math.max(0, Math.floor((Date.now() - timestampMs) / 1000))

  if (diffSeconds < 60) {
    return 'now'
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

const TONE_CLASS: Record<string, string> = {
  neutral: 'text-muted-foreground',
  running: 'text-running',
  success: 'text-success',
  warning: 'text-warning',
  danger: 'text-danger',
}

/**
 * Zone 1 — Collapsible `w-[260px]` Workspaces left sidebar (`vibe-kanban` pattern).
 * Lets users search and switch instantaneously between project tickets without closing the workspace.
 */
export const WorkspaceLeftSidebar = memo(function WorkspaceLeftSidebar({
  projectId,
  activeTicketId,
  activeDiffStats = null,
  diffStatsByTicket,
  onSelectTicket,
  onClose,
}: WorkspaceLeftSidebarProps) {
  const tickets = useTicketsList(projectId)
  const workflows = useWorkflowCardsMap(projectId)
  const [query, setQuery] = useState('')

  const filtered = useMemo(() => {
    const normalized = query.trim().toLowerCase()

    const list = normalized
      ? tickets.filter(
          (t) =>
            t.issueKey.toLowerCase().includes(normalized) ||
            t.title.toLowerCase().includes(normalized) ||
            (workflows.get(t.id)?.branch ?? '').toLowerCase().includes(normalized),
        )
      : tickets

    return [...list].sort((a, b) => {
      const aUpdated = workflows.get(a.id)?.updatedAt ?? a.lastActivityAt ?? 0
      const bUpdated = workflows.get(b.id)?.updatedAt ?? b.lastActivityAt ?? 0
      return bUpdated - aUpdated
    })
  }, [tickets, workflows, query])

  return (
    <aside
      aria-label="Workspaces"
      data-testid="workspace-left-sidebar"
      className="flex min-h-0 w-[260px] shrink-0 flex-col border-r border-border bg-surface"
    >
      {/* Header: Workspaces + count + close icon */}
      <div className="flex h-9 shrink-0 items-center justify-between gap-2 border-b border-border px-3">
        <div className="flex items-center gap-1.5">
          <span className="text-[13px] font-semibold text-foreground">Workspaces</span>
          <span className="rounded-md bg-muted px-1.5 py-0.5 font-mono text-[11.5px] font-medium text-muted-foreground">
            {tickets.length}
          </span>
        </div>

        <button
          type="button"
          onClick={onClose}
          aria-label="Close workspaces sidebar"
          title="Close workspaces sidebar"
          className="inline-flex size-6 cursor-pointer items-center justify-center rounded-md text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground"
        >
          <X aria-hidden="true" className="size-3.5" />
        </button>
      </div>

      {/* Compact search input */}
      <div className="shrink-0 border-b border-border p-2">
        <div className="relative flex items-center">
          <Search
            aria-hidden="true"
            className="pointer-events-none absolute left-2.5 size-3.5 text-muted-foreground"
          />
          <input
            type="search"
            value={query}
            onChange={(e) => setQuery(e.target.value)}
            aria-label="Search workspaces"
            placeholder="Search..."
            className="h-7 w-full rounded-md border border-input bg-card pr-2 pl-8 text-[12.5px] text-foreground placeholder:text-muted-foreground"
          />
        </div>
      </div>

      {/* Active ticket list */}
      <div className="min-h-0 flex-1 overflow-y-auto py-1.5">
        <p className="px-3 py-1 text-[12px] font-semibold text-muted-foreground">Active</p>

        {filtered.length === 0 ? (
          <p className="px-3 py-4 text-[12.5px] text-muted-foreground">No matching workspaces.</p>
        ) : (
          <ul role="list" className="flex flex-col">
            {filtered.map((ticket) => {
              const selected = ticket.id === activeTicketId
              const wf = workflows.get(ticket.id)
              const status = wf
                ? ticketStatusMeta(wf.column, wf.substate, Boolean(wf.waiting))
                : ticketStatusMeta(ticket.column as Column, (ticket.substate ?? 'idle') as Substate, false)
              const StatusIcon = status.icon
              const relTime = formatRelativeTime(wf?.updatedAt ?? ticket.lastActivityAt)
              const stats =
                diffStatsByTicket?.get(ticket.id) ?? (selected ? activeDiffStats : null)
              const showDiffStats = Boolean(
                stats && stats.filesChanged > 0 && (stats.linesAdded !== null || stats.linesRemoved !== null),
              )

              return (
                <li key={ticket.id}>
                  <button
                    type="button"
                    aria-current={selected ? 'true' : undefined}
                    title={`${ticket.issueKey} ${ticket.title}`}
                    onClick={() => onSelectTicket(ticket.id)}
                    className={`relative flex w-full cursor-pointer flex-col gap-1 px-3 py-2 text-left transition-colors duration-150 ${
                      selected ? 'bg-muted/85 text-foreground' : 'text-foreground hover:bg-muted/50'
                    }`}
                  >
                    {selected && (
                      <span
                        aria-hidden="true"
                        data-testid="workspace-active-accent"
                        className="absolute inset-y-0 left-0 w-[2px] bg-primary"
                      />
                    )}

                    <span className="block w-full overflow-hidden whitespace-nowrap text-[13px] font-medium [mask-image:linear-gradient(to_right,black_82%,transparent_100%)]">
                      {ticket.title}
                    </span>

                    <span className="flex items-center justify-between gap-2 text-[12px] text-muted-foreground">
                      <span className="flex min-w-0 items-center gap-1.5">
                        <StatusIcon
                          aria-hidden="true"
                          className={`size-3 shrink-0 ${TONE_CLASS[status.tone] ?? 'text-muted-foreground'} ${
                            status.spin ? 'animate-spin motion-reduce:animate-none' : ''
                          }`}
                        />
                        <span className="font-mono text-[11.5px]">{ticket.issueKey}</span>
                        {relTime && <span className="truncate">{relTime}</span>}
                      </span>

                      {showDiffStats && stats && (
                        <span className="inline-flex shrink-0 items-center gap-1 font-mono text-[11.5px] tabular-nums">
                          <span className="text-success">+{stats.linesAdded ?? 0}</span>
                          <span className="text-danger">-{stats.linesRemoved ?? 0}</span>
                        </span>
                      )}
                    </span>
                  </button>
                </li>
              )
            })}
          </ul>
        )}
      </div>
    </aside>
  )
})
