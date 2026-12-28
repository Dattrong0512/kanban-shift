import { memo, useMemo, useState } from 'react'
import { ChevronDown, ChevronRight, PanelLeftClose } from 'lucide-react'
import type { AgentSummary } from '../features/agents/agentApi'
import { useAgentSummariesMap, useAttentionCount } from '../features/board/useAgentSummaries'
import { useWorkflowCardsMap } from '../features/board/useWorkflowCards'
import { useNeedsYouCount } from '../features/feed/NeedsYou'
import type { TicketCard } from '../features/jira/jiraApi'
import { useTicketsList } from '../features/tickets/useTickets'
import { useTicketWorkflow } from '../features/workflow/useTicketWorkflow'
import { ticketStatusMeta } from '../features/workflow/WorkflowBadge'
import type { Column, Substate, WorkflowCard } from '../features/workflow/workflowApi'
import { shortcut } from '../lib/platform'
import type { TranslationKey } from '../lib/i18n'
import { useT, type TranslateFn } from '../lib/useLanguage'
import type { Realtime } from '../lib/realtime'
import type { Project } from '../lib/types'
import { AgentIcon } from '../shared/ui/AgentIcon'
import {
  BOTTOM_NAV,
  DEFAULT_VIEW,
  TOP_NAV,
  handlePrimaryNavKeyDown,
  type NavItem,
  type PrimaryView,
  type View,
} from './shellNavigation'

type Group = 'needsYou' | 'active' | 'backlog' | 'done'

const GROUPS: readonly { id: Group; labelKey: TranslationKey }[] = [
  { id: 'needsYou', labelKey: 'sidebar.group.needsYou' },
  { id: 'active', labelKey: 'sidebar.group.active' },
  { id: 'backlog', labelKey: 'sidebar.group.backlog' },
  { id: 'done', labelKey: 'sidebar.group.done' },
]

const NAV_LABEL_KEY: Record<PrimaryView, TranslationKey> = {
  chat: 'nav.chat',
  jira: 'nav.jira',
  board: 'nav.board',
  agents: 'nav.agents',
  usage: 'nav.usage',
  settings: 'nav.settings',
}

const TONE_CLASS: Record<string, string> = {
  neutral: 'text-muted-foreground',
  running: 'text-running',
  success: 'text-success',
  warning: 'text-warning',
  danger: 'text-danger',
}

function shortAge(timestampMs: number, t: TranslateFn): string {
  if (!Number.isFinite(timestampMs) || timestampMs <= 0) {
    return ''
  }

  const minutes = Math.max(0, Math.floor((Date.now() - timestampMs) / 60_000))
  return minutes < 1
    ? t('sidebar.age.now')
    : minutes < 60
      ? t('sidebar.age.minutes', { count: minutes })
      : minutes < 1440
        ? t('sidebar.age.hours', { count: Math.floor(minutes / 60) })
        : t('sidebar.age.days', { count: Math.floor(minutes / 1440) })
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

function SidebarNavButton({
  item,
  active,
  count = 0,
  onSelectView,
}: {
  item: NavItem<PrimaryView>
  active: boolean
  count?: number
  onSelectView: (view: View) => void
}) {
  const t = useT()
  const Icon = item.icon
  const label = t(NAV_LABEL_KEY[item.id])
  const ariaLabel = count > 0 ? t('nav.attentionLabel', { label, count }) : label

  return (
    <li>
      <button
        type="button"
        data-primary-nav="true"
        onClick={() => onSelectView(item.id)}
        onKeyDown={handlePrimaryNavKeyDown}
        aria-current={active ? 'page' : undefined}
        aria-label={ariaLabel}
        title={ariaLabel}
        className={`flex h-8 w-full cursor-pointer items-center gap-2.5 rounded-control px-2.5 text-left text-ui transition-colors duration-150 ${
          active
            ? 'bg-shell-active font-medium text-shell-active-fg'
            : 'text-shell-muted hover:bg-shell-hover hover:text-shell-text'
        }`}
      >
        <Icon aria-hidden="true" className="size-4 shrink-0" strokeWidth={1.65} />
        <span className="min-w-0 flex-1 truncate">{label}</span>
        {count > 0 && (
          <span
            aria-hidden="true"
            data-testid={`${item.id}-attention-badge`}
            className="flex h-4 min-w-4 shrink-0 items-center justify-center rounded-pill bg-warning px-1 text-code font-semibold leading-none text-background tabular-nums"
          >
            {count}
          </span>
        )}
      </button>
    </li>
  )
}

const BoardSidebarItem = memo(function BoardSidebarItem({
  projectId,
  ...rest
}: {
  projectId: string | null
  item: NavItem<PrimaryView>
  active: boolean
  onSelectView: (view: View) => void
}) {
  return <SidebarNavButton {...rest} count={useAttentionCount(projectId)} />
})

const AgentsSidebarItem = memo(function AgentsSidebarItem({
  projectId,
  ...rest
}: {
  projectId: string | null
  item: NavItem<PrimaryView>
  active: boolean
  onSelectView: (view: View) => void
}) {
  return <SidebarNavButton {...rest} count={useNeedsYouCount(projectId)} />
})

export interface SidebarProps {
  view?: View
  realtime?: Realtime | null
  projects: readonly Project[]
  currentProject: Project | null
  activeTicketId: string | null
  onSelectView?: (view: View) => void
  onGoHome?: () => void
  onSelectProject?: (id: string) => void
  onAddProject?: () => void
  onManageProjects: () => void
  onSelectTicket: (ticketId: string) => void
  onClose: () => void
}

/** Compact warm-white desktop sidebar: header, 4 primary destinations, optional ticket list (default off), and Usage/Settings pinned below. */
export const Sidebar = memo(function Sidebar({
  view = DEFAULT_VIEW,
  realtime,
  projects,
  currentProject,
  activeTicketId,
  onSelectView,
  onGoHome,
  onSelectProject,
  onAddProject,
  onManageProjects,
  onSelectTicket,
  onClose,
}: SidebarProps) {
  const t = useT()
  const projectId = currentProject?.id ?? null
  const [showTickets, setShowTickets] = useState(false)

  const selectDestination = (next: View) => {
    onSelectView?.(next)
  }

  return (
    <aside
      aria-label={t('nav.workspacesAria')}
      data-testid="workspace-left-sidebar"
      data-shell-nav-root="true"
      className="flex min-h-0 w-[var(--layout-sidebar)] shrink-0 flex-col border-r border-shell-divider bg-shell-sidebar text-shell-text"
    >
      <header aria-label={t('nav.projectAria')} className="flex h-[38px] shrink-0 items-center gap-1 border-b border-shell-divider pl-2 pr-1.5">
        <button
          type="button"
          onClick={() => (onGoHome ? onGoHome() : selectDestination('chat'))}
          title="KanbanShift"
          aria-label="KanbanShift"
          className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-control transition-colors duration-150 hover:bg-shell-hover"
        >
          <img src={`${import.meta.env.BASE_URL}favicon.svg`} alt="" className="size-4" />
        </button>

        <label htmlFor="project-select" className="sr-only">
          {t('nav.projectAria')}
        </label>
        <select
          id="project-select"
          value={projectId ?? ''}
          onChange={(e) => {
            if (e.target.value === '__manage') {
              onManageProjects()
            } else if (e.target.value === '__add') {
              onAddProject?.()
            } else if (e.target.value === '__toggleTickets') {
              setShowTickets((prev) => !prev)
            } else if (e.target.value) {
              onSelectProject?.(e.target.value)
            }
          }}
          className="ks-quiet h-7 min-w-0 flex-1 cursor-pointer truncate rounded-control border-transparent bg-shell-sidebar px-1.5 text-ui font-semibold text-shell-text hover:bg-shell-hover"
        >
          {projects.length === 0 && <option value="">{t('nav.noProjectSelected')}</option>}
          {projects.map((p) => (
            <option key={p.id} value={p.id}>
              {p.name}
            </option>
          ))}
          <option value="__toggleTickets">{showTickets ? 'Hide tickets' : 'Show tickets'}</option>
          <option value="__manage">{t('nav.manageProjects')}</option>
          {onAddProject && <option value="__add">{t('nav.addProjectOption')}</option>}
        </select>

        <button
          type="button"
          onClick={onClose}
          aria-label={t('nav.closeSidebar')}
          title={t('nav.closeSidebarTitle', { shortcut: shortcut('Ctrl+Shift+B') })}
          className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-control text-shell-muted transition-colors duration-150 hover:bg-shell-hover hover:text-shell-text"
        >
          <PanelLeftClose aria-hidden="true" className="size-4" strokeWidth={1.65} />
        </button>
      </header>

      <nav aria-label={t('nav.mainAria')} className="shrink-0 px-2 py-2">
        <ul className="flex flex-col gap-0.5">
          {TOP_NAV.map((item) => {
            const common = { item, active: view === item.id, onSelectView: selectDestination }

            if (item.id === 'board') {
              return <BoardSidebarItem key={item.id} projectId={projectId} {...common} />
            }

            if (item.id === 'agents') {
              return <AgentsSidebarItem key={item.id} projectId={projectId} {...common} />
            }

            return <SidebarNavButton key={item.id} {...common} />
          })}
        </ul>
      </nav>

      {showTickets ? (
        <SidebarTicketsList
          projectId={projectId}
          hasProject={currentProject !== null}
          realtime={realtime}
          activeTicketId={activeTicketId}
          onSelectTicket={onSelectTicket}
        />
      ) : (
        <div aria-hidden="true" className="min-h-0 flex-1" />
      )}

      <nav aria-label={t('nav.pinnedAria')} className="shrink-0 border-t border-shell-divider px-2 py-2">
        <ul className="flex flex-col gap-0.5">
          {BOTTOM_NAV.map((item) => (
            <SidebarNavButton key={item.id} item={item} active={view === item.id} onSelectView={selectDestination} />
          ))}
        </ul>
      </nav>
    </aside>
  )
})

const SidebarTicketsList = memo(function SidebarTicketsList({
  projectId,
  hasProject,
  realtime,
  activeTicketId,
  onSelectTicket,
}: {
  projectId: string | null
  hasProject: boolean
  realtime?: Realtime | null
  activeTicketId: string | null
  onSelectTicket: (ticketId: string) => void
}) {
  const t = useT()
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
    return GROUPS.map((group) => ({ ...group, label: t(group.labelKey), rows: rows.filter((row) => groupOf(row) === group.id) })).filter((group) => group.rows.length > 0)
  }, [tickets, workflows, summaries, t])

  const toggle = (id: Group) =>
    setClosed((prev) => {
      const next = new Set(prev)

      if (!next.delete(id)) {
        next.add(id)
      }

      return next
    })

  return (
    <nav aria-label={t('nav.ticketsAria')} className="min-h-0 flex-1 overflow-y-auto border-t border-shell-divider px-2 pb-3 pt-1">
      {tickets.length === 0 && (
        <p className="px-2 py-3 text-ui text-shell-muted">
          {hasProject ? t('sidebar.emptyTickets') : t('sidebar.selectProjectFirst')}
        </p>
      )}
      {groups.map(({ id, label, rows }) => {
        const open = !closed.has(id)
        const Chevron = open ? ChevronDown : ChevronRight
        return (
          <section key={id} aria-label={label} className="pt-2">
            <button
              type="button"
              aria-expanded={open}
              onClick={() => toggle(id)}
              className="flex h-6 w-full cursor-pointer items-center gap-1 rounded-control px-1.5 text-meta font-medium text-shell-muted hover:text-shell-text"
            >
              <span>{label}</span>
              <span className="tabular-nums text-subtle-foreground">{rows.length}</span>
              <Chevron aria-hidden="true" className="ml-auto size-3.5" />
            </button>
            {open && (
              <ul className="flex flex-col gap-px">
                {rows.map(({ updatedAt, ...row }) => (
                  <TicketRow
                    key={row.ticket.id}
                    projectId={projectId}
                    realtime={realtime}
                    {...row}
                    age={shortAge(updatedAt, t)}
                    selected={row.ticket.id === activeTicketId}
                    onSelect={onSelectTicket}
                  />
                ))}
              </ul>
            )}
          </section>
        )
      })}
    </nav>
  )
})

interface TicketRowProps extends Omit<Row, 'updatedAt'> {
  projectId: string | null
  realtime?: Realtime | null
  age: string
  selected: boolean
  onSelect: (ticketId: string) => void
}

/** Agents report all the time, so only the row that changed is drawn again. */
const TicketRow = memo(function TicketRow({ projectId, realtime, ticket, workflow, summary, column, substate, age, selected, onSelect }: TicketRowProps) {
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
        className={`flex w-full cursor-pointer flex-col gap-1 rounded-control px-2 py-1.5 text-left transition-colors duration-150 ${
          selected ? 'bg-shell-active text-shell-active-fg' : 'hover:bg-shell-hover'
        }`}
      >
        <span className="flex w-full items-baseline gap-2">
          <span className={`min-w-0 flex-1 truncate text-ui ${selected ? 'font-medium text-shell-active-fg' : 'text-shell-text'}`}>{ticket.title}</span>
          <span className="shrink-0 text-meta tabular-nums text-subtle-foreground">{age}</span>
        </span>
        <span className="flex w-full items-center gap-1.5 text-meta text-shell-muted">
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
      {selected && projectId && realtime && !quiet && <TeamTree projectId={projectId} ticket={ticket} realtime={realtime} />}
    </li>
  )
})

function TeamTree({ projectId, ticket, realtime }: { projectId: string; ticket: TicketCard; realtime: Realtime }) {
  const t = useT()
  const { workflow } = useTicketWorkflow(projectId, ticket.id, realtime)
  const team = workflow?.teamRun

  if (!team?.agents.length) {
    return null
  }

  const peers = new Map(team.agents.filter((a) => a.role === 'worker' || a.role === 'reviewer').map((a) => [a.position, a]))
  return (
    <details open className="my-1 ml-3 border-l border-shell-divider pl-2 text-meta text-shell-muted">
      <summary className="cursor-pointer">{t('sidebar.teamLead', { step: team.phase ?? team.step })}</summary>
      {[...peers.values()].map((peer) => (
        <div key={peer.id} title={peer.title ?? peer.label} className="flex items-center gap-1 py-1 pl-2">
          <AgentIcon provider={peer.agent.provider} className="size-3.5 shrink-0" />
          <span className="flex-1 truncate">{peer.label}</span>
          <span>{peer.status}</span>
        </div>
      ))}
    </details>
  )
}
