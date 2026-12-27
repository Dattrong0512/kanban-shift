import { memo, useMemo, useState } from 'react'
import { ChevronDown, ChevronRight, PanelLeft, Search } from 'lucide-react'
import type { AgentSummary } from '../features/agents/agentApi'
import { useAgentSummariesMap } from '../features/board/useAgentSummaries'
import { useWorkflowCardsMap } from '../features/board/useWorkflowCards'
import type { TicketCard } from '../features/jira/jiraApi'
import { useTicketsList } from '../features/tickets/useTickets'
import { ticketStatusMeta } from '../features/workflow/WorkflowBadge'
import type { Column, Substate, WorkflowCard } from '../features/workflow/workflowApi'
import { shortcut } from '../lib/platform'
import type { Project } from '../lib/types'
import { AgentIcon } from '../shared/ui/AgentIcon'

type Group = 'needsYou' | 'active' | 'backlog' | 'done'

const GROUPS: readonly { id: Group; label: string }[] = [
  { id: 'needsYou', label: 'Needs you' },
  { id: 'active', label: 'In progress' },
  { id: 'backlog', label: 'Backlog' },
  { id: 'done', label: 'Done' },
]

const TONE_CLASS: Record<string, string> = {
  neutral: 'text-muted-foreground',
  running: 'text-running',
  success: 'text-success',
  warning: 'text-warning',
  danger: 'text-danger',
}

function shortAge(timestampMs: number): string {
  if (!Number.isFinite(timestampMs) || timestampMs <= 0) {
    return ''
  }

  const minutes = Math.max(0, Math.floor((Date.now() - timestampMs) / 60_000))
  return minutes < 1 ? 'now' : minutes < 60 ? `${minutes}m` : minutes < 1440 ? `${Math.floor(minutes / 60)}h` : `${Math.floor(minutes / 1440)}d`
}

interface Row {
  ticket: TicketCard
  workflow: WorkflowCard | undefined
  summary: AgentSummary | undefined
  column: Column
  substate: Substate
  updatedAt: number
}

function groupOf({ column, substate, summary }: Row): Group {
  if (summary?.needsUser || substate === 'awaitingUser' || substate === 'blocked') {
    return 'needsYou'
  }

  return column === 'backlog' ? 'backlog' : column === 'done' ? 'done' : 'active'
}

export interface SidebarProps {
  projects: readonly Project[]
  currentProject: Project | null
  activeTicketId: string | null
  onSelectProject?: (id: string) => void
  onAddProject?: () => void
  onManageProjects: () => void
  onOpenPalette: () => void
  onSelectTicket: (ticketId: string) => void
  onClose: () => void
}

/** The project and its tickets. It stays while a ticket is open, so the next one is a click away. */
export const Sidebar = memo(function Sidebar({
  projects,
  currentProject,
  activeTicketId,
  onSelectProject,
  onAddProject,
  onManageProjects,
  onOpenPalette,
  onSelectTicket,
  onClose,
}: SidebarProps) {
  const projectId = currentProject?.id ?? null
  const tickets = useTicketsList(projectId)
  const workflows = useWorkflowCardsMap(projectId)
  const summaries = useAgentSummariesMap(projectId)
  const [closed, setClosed] = useState<ReadonlySet<Group>>(() => new Set(['done']))

  const groups = useMemo(() => {
    const rows = tickets.map((ticket): Row => {
      const workflow = workflows.get(ticket.id)
      return {
        ticket,
        workflow,
        summary: summaries.get(ticket.id),
        column: workflow?.column ?? (ticket.column as Column),
        substate: workflow?.substate ?? ((ticket.substate ?? 'idle') as Substate),
        updatedAt: workflow?.updatedAt ?? ticket.lastActivityAt ?? 0,
      }
    })
    rows.sort((a, b) => b.updatedAt - a.updatedAt)
    return GROUPS.map((group) => ({ ...group, rows: rows.filter((row) => groupOf(row) === group.id) })).filter((group) => group.rows.length > 0)
  }, [tickets, workflows, summaries])

  const toggle = (id: Group) =>
    setClosed((prev) => {
      const next = new Set(prev)

      if (!next.delete(id)) {
        next.add(id)
      }

      return next
    })

  return (
    <aside aria-label="Workspaces" data-testid="workspace-left-sidebar" className="flex min-h-0 w-[var(--layout-sidebar)] shrink-0 flex-col border-r border-border/70 bg-surface">
      <header aria-label="Project" className="flex h-10 shrink-0 items-center gap-1 pl-2 pr-1.5">
        <label htmlFor="project-select" className="sr-only">
          Project
        </label>
        <select
          id="project-select"
          value={projectId ?? ''}
          onChange={(e) => {
            if (e.target.value === '__manage') {
              onManageProjects()
            } else if (e.target.value === '__add') {
              onAddProject?.()
            } else if (e.target.value) {
              onSelectProject?.(e.target.value)
            }
          }}
          className="ks-quiet h-7 min-w-0 flex-1 cursor-pointer truncate rounded-control border-transparent bg-surface px-1 text-ui font-semibold text-foreground hover:bg-muted"
        >
          {projects.length === 0 && <option value="">No project selected</option>}
          {projects.map((p) => (
            <option key={p.id} value={p.id}>
              {p.name}
            </option>
          ))}
          <option value="__manage">Manage projects…</option>
          {onAddProject && <option value="__add">+ Add project…</option>}
        </select>
        <button
          type="button"
          onClick={onClose}
          aria-label="Close sidebar"
          title={`Close sidebar (${shortcut('Ctrl+Shift+B')})`}
          className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-control text-muted-foreground hover:bg-muted hover:text-foreground"
        >
          <PanelLeft aria-hidden="true" className="size-4" />
        </button>
      </header>

      <div className="px-2 pb-2">
        <button
          type="button"
          onClick={onOpenPalette}
          aria-label={`Open command palette (${shortcut('Ctrl+K')})`}
          className="flex h-8 w-full cursor-pointer items-center gap-2 rounded-control bg-muted px-2.5 text-ui text-muted-foreground hover:text-foreground"
        >
          <Search aria-hidden="true" className="size-3.5 shrink-0" />
          <span className="flex-1 text-left">Search</span>
          <kbd className="font-mono text-code text-subtle-foreground">{shortcut('Ctrl+K')}</kbd>
        </button>
      </div>

      <nav aria-label="Tickets" className="min-h-0 flex-1 overflow-y-auto px-2 pb-3">
        {tickets.length === 0 && <p className="px-2 py-3 text-ui text-muted-foreground">{currentProject ? 'No tickets yet.' : 'Select a project first.'}</p>}
        {groups.map(({ id, label, rows }) => {
          const open = !closed.has(id)
          const Chevron = open ? ChevronDown : ChevronRight
          return (
            <section key={id} aria-label={label} className="pt-2">
              <button
                type="button"
                aria-expanded={open}
                onClick={() => toggle(id)}
                className="flex h-6 w-full cursor-pointer items-center gap-1 rounded-control px-1.5 text-meta font-medium text-muted-foreground hover:text-foreground"
              >
                <span>{label}</span>
                <span className="tabular-nums text-subtle-foreground">{rows.length}</span>
                <Chevron aria-hidden="true" className="ml-auto size-3.5" />
              </button>
              {open && (
                <ul className="flex flex-col gap-px">
                  {rows.map(({ updatedAt, ...row }) => (
                    <TicketRow key={row.ticket.id} {...row} age={shortAge(updatedAt)} selected={row.ticket.id === activeTicketId} onSelect={onSelectTicket} />
                  ))}
                </ul>
              )}
            </section>
          )
        })}
      </nav>
    </aside>
  )
})

interface TicketRowProps extends Omit<Row, 'updatedAt'> {
  age: string
  selected: boolean
  onSelect: (ticketId: string) => void
}

/** Agents report all the time, so only the row that changed is drawn again. */
const TicketRow = memo(function TicketRow({ ticket, workflow, summary, column, substate, age, selected, onSelect }: TicketRowProps) {
  const status = ticketStatusMeta(column, summary?.needsUser && substate !== 'blocked' ? 'awaitingUser' : substate, Boolean(workflow?.waiting), workflow?.skippedSteps)
  const StatusIcon = status.icon
  const code = summary?.codeProvider ?? workflow?.codeProvider ?? null
  const review = summary?.reviewProvider ?? null
  const agents = [...new Set([code, review])].filter((provider) => provider !== null)
  const quiet = column === 'backlog'

  return (
    <li>
      <button
        type="button"
        aria-current={selected ? 'true' : undefined}
        title={`${ticket.issueKey} ${ticket.title}`}
        onClick={() => onSelect(ticket.id)}
        className={`flex w-full cursor-pointer flex-col gap-1 rounded-control px-2 py-1.5 text-left transition-colors duration-150 ${selected ? 'bg-primary/15' : 'hover:bg-muted/60'}`}
      >
        <span className="flex w-full items-baseline gap-2">
          <span className={`min-w-0 flex-1 truncate text-ui ${selected ? 'font-medium text-foreground' : 'text-text-normal'}`}>{ticket.title}</span>
          <span className="shrink-0 text-meta tabular-nums text-subtle-foreground">{age}</span>
        </span>
        <span className="flex w-full items-center gap-1.5 text-meta text-muted-foreground">
          <span className="shrink-0 font-mono text-code">{ticket.issueKey}</span>
          {!quiet && (
            <>
              <StatusIcon aria-hidden="true" className={`size-3 shrink-0 ${TONE_CLASS[status.tone] ?? ''} ${status.spin ? 'animate-spin motion-reduce:animate-none' : ''}`} />
              <span className="min-w-0 truncate">{status.label}</span>
            </>
          )}
          <span className="ml-auto flex shrink-0 items-center gap-1">
            {!quiet && agents.map((provider) => <AgentIcon key={provider} provider={provider} className="size-3.5" />)}
          </span>
        </span>
      </button>
    </li>
  )
})
