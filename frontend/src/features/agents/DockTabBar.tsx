import { memo, useLayoutEffect, useRef, useState, type MouseEvent, type ReactNode } from 'react'
import {
  Activity,
  ChevronDown,
  ChevronUp,
  ChevronLeft,
  ChevronRight,
  ListX,
  Maximize2,
  Minimize2,
  Plus,
  Radio,
  ScrollText,
  X,
} from 'lucide-react'
import { Button } from '../../components/Button'
import type { AgentSummary } from '../../lib/agents'
import type { ProviderKind } from '../../lib/providers'
import type { Realtime } from '../../lib/realtime'
import { isTerminalActive, terminalRoleLabel, type StartTerminalRequest, type TerminalDescriptor } from '../../lib/terminals'
import { useAgentSummary } from '../board/useAgentSummaries'
import { ACTIVITY_TAB_ID, LOGS_TAB_ID } from './dockPersistence'
import { SessionsMenu } from './SessionsMenu'
import { resolveTerminalTabStatus } from './terminalTabStatus'

export interface DockTabBarProps {
  projectId: string | null
  realtime: Realtime | null
  allTerminals?: readonly TerminalDescriptor[]
  terminals: readonly TerminalDescriptor[]
  effectiveTab: string
  collapsed: boolean
  maximized: boolean
  selectedTicketId: string | null
  selectedTicketKey: string | null
  activeTerminal: TerminalDescriptor | null
  agentSummaries?: ReadonlyMap<string, AgentSummary>
  groupedTerminalIds: ReadonlySet<string>
  isBroadcastActive: boolean
  onTabClick: (event: MouseEvent<HTMLButtonElement>, tabId: string, isTerminalTab: boolean) => void
  onCloseTerminal: (terminalId: string) => void
  onOpenTerminalForSelected?: () => void
  onResumeSession?: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onFocusTerminal: (terminalId: string) => void
  onSignIn: (provider: ProviderKind) => Promise<void>
  onNewSessionForTicket?: (ticketId: string) => void
  onToggleBroadcast?: () => void
  onToggleMaximize: () => void
  onToggleCollapsed: () => void
  tabBarActions?: ReactNode
}

interface DockTerminalTabItemProps {
  projectId: string | null
  terminal: TerminalDescriptor
  selected: boolean
  isGrouped: boolean
  summaryProp?: AgentSummary | null
  onTabClick: (event: MouseEvent<HTMLButtonElement>, tabId: string, isTerminalTab: boolean) => void
}

/**
 * Memoized leaf tab subscribing only to its own ticket's AgentSummary so live updates for one
 * ticket never re-render DockTabBar, AgentDock, or unrelated tabs.
 */
const DockTerminalTabItem = memo(function DockTerminalTabItem({
  projectId,
  terminal,
  selected,
  isGrouped,
  summaryProp,
  onTabClick,
}: DockTerminalTabItemProps) {
  const storeSummary = useAgentSummary(summaryProp === undefined ? projectId : null, terminal.ticketId)
  const summary = summaryProp !== undefined ? summaryProp : storeSummary
  const status = resolveTerminalTabStatus(terminal, summary)
  const StatusIcon = status.icon
  const roleLabel = terminalRoleLabel(terminal)

  return (
    <div
      className={`inline-flex shrink-0 items-center border-b-2 transition-colors duration-150 ease-out ${
        selected ? 'border-primary text-foreground' : 'border-transparent text-muted-foreground hover:text-foreground'
      }`}
    >
      <button
        type="button"
        role="tab"
        id={`dock-tab-${terminal.terminalId}`}
        aria-selected={selected}
        aria-controls={`dock-panel-${terminal.terminalId}`}
        aria-label={`${terminal.ticketKey} · ${roleLabel}, ${status.label}`}
        data-terminal-tab={terminal.terminalId}
        data-tab-status={status.kind}
        data-grouped={isGrouped ? 'true' : undefined}
        title={`${terminal.ticketKey} · ${roleLabel} (${status.label}) — Ctrl+click to toggle broadcast group`}
        onClick={(e) => onTabClick(e, terminal.terminalId, true)}
        className={`inline-flex h-full cursor-pointer items-center gap-1.5 whitespace-nowrap pl-2.5 pr-8 text-[12.5px] ${
          selected ? 'font-semibold text-foreground' : 'font-medium text-muted-foreground hover:text-foreground'
        }`}
      >
        <StatusIcon
          aria-hidden="true"
          className={`size-3.5 shrink-0 ${status.tone} ${status.spin ? 'animate-spin motion-reduce:animate-none' : ''}`}
        />
        <span className={`font-mono ${isGrouped ? 'underline decoration-primary decoration-2 underline-offset-[3px]' : ''}`}>
          {terminal.ticketKey}
        </span>
        {' · '}
        <span className="text-[12px] font-normal text-muted-foreground">{roleLabel}</span>
      </button>
    </div>
  )
})

/**
 * Redesigned dock tab bar:
 * `Activity | Logs | [status] KEY · Provider [×] | + | [Broadcast when ON] | Sessions ▾ | ⤢ | ⌄`
 * Below 1100px, the tab strip scrolls horizontally without overlapping right-side controls.
 */
export function DockTabBar({
  projectId,
  realtime,
  terminals,
  allTerminals = terminals,
  effectiveTab,
  collapsed,
  maximized,
  selectedTicketId,
  selectedTicketKey,
  activeTerminal,
  agentSummaries,
  groupedTerminalIds,
  isBroadcastActive,
  onTabClick,
  onCloseTerminal,
  onOpenTerminalForSelected,
  onResumeSession,
  onFocusTerminal,
  onSignIn,
  onNewSessionForTicket,
  onToggleBroadcast,
  onToggleMaximize,
  onToggleCollapsed,
  tabBarActions,
}: DockTabBarProps) {
  const sessionsTicketId = activeTerminal?.ticketId ?? selectedTicketId
  const sessionsTicketKey = activeTerminal?.ticketKey ?? selectedTicketKey

  const strip = useRef<HTMLDivElement>(null)
  const [overflow, setOverflow] = useState(false)
  const ended = terminals.filter((terminal) => !isTerminalActive(terminal.status))

  useLayoutEffect(() => {
    const element = strip.current
    if (!element) {
      return
    }

    const measure = () => setOverflow(element.scrollWidth > element.clientWidth + 1)
    measure()
    const observer = typeof ResizeObserver === 'undefined' ? null : new ResizeObserver(measure)
    observer?.observe(element)
    return () => observer?.disconnect()
  }, [terminals])

  useLayoutEffect(() => {
    const element = strip.current
    const selected = document.getElementById('dock-tab-' + effectiveTab)
    if (element && selected && element.scrollWidth > element.clientWidth) {
      selected.scrollIntoView?.({ block: 'nearest', inline: 'nearest' })
    }
  }, [effectiveTab, overflow])

  return (
    <div className="flex h-[38px] shrink-0 items-stretch gap-1 border-b border-border bg-surface px-2">
      {overflow && (
        <Button variant="icon" aria-label="Scroll tabs left" title="Scroll tabs left" className="size-7 self-center"
          onClick={() => strip.current?.scrollBy({ left: -200 })}>
          <ChevronLeft className="size-4" aria-hidden="true" />
        </Button>
      )}
      <div
        ref={strip}
        className="dock-tabs-scroll grid min-w-0 flex-1 gap-x-0.5 overflow-x-auto overflow-y-hidden"
        style={{ gridTemplateColumns: 'repeat(' + (terminals.length + 2) + ', max-content)' }}
      >
        <div role="tablist" aria-label="Terminal tabs" className="col-span-full row-start-1 grid grid-cols-subgrid">
          <button
            type="button"
            role="tab"
            id="dock-tab-activity"
            aria-selected={effectiveTab === ACTIVITY_TAB_ID}
            aria-controls="dock-panel-activity"
            title="Activity feed (Alt+1)"
            onClick={(e) => onTabClick(e, ACTIVITY_TAB_ID, false)}
            className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 whitespace-nowrap border-b-2 px-2.5 text-[12.5px] transition-colors duration-150 ease-out ${
              effectiveTab === ACTIVITY_TAB_ID
                ? 'border-primary font-semibold text-foreground'
                : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            <Activity aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Activity</span>
          </button>

          <button
            type="button"
            role="tab"
            id="dock-tab-logs"
            aria-selected={effectiveTab === LOGS_TAB_ID}
            aria-controls="dock-panel-logs"
            title={selectedTicketKey ? `Logs for ${selectedTicketKey} (Alt+2)` : 'Selected ticket logs (Alt+2)'}
            onClick={(e) => onTabClick(e, LOGS_TAB_ID, false)}
            className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 whitespace-nowrap border-b-2 px-2.5 text-[12.5px] transition-colors duration-150 ease-out ${
              effectiveTab === LOGS_TAB_ID
                ? 'border-primary font-semibold text-foreground'
                : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            <ScrollText aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Logs</span>
          </button>

          {terminals.map((t) => (
            <DockTerminalTabItem
              key={t.terminalId}
              projectId={projectId}
              terminal={t}
              selected={effectiveTab === t.terminalId}
              isGrouped={groupedTerminalIds.has(t.terminalId)}
              summaryProp={agentSummaries !== undefined ? (agentSummaries.get(t.ticketId) ?? null) : undefined}
              onTabClick={onTabClick}
            />
          ))}
        </div>
        {terminals.map((terminal, index) => (
          <button
            key={terminal.terminalId}
            type="button"
            aria-label={`Close ${terminal.ticketKey} · ${terminalRoleLabel(terminal)} terminal`}
            title="Close terminal"
            style={{ gridColumnStart: index + 3 }}
            onClick={() => onCloseTerminal(terminal.terminalId)}
            className="relative row-start-1 mr-1 inline-flex size-6 cursor-pointer items-center justify-center self-center justify-self-end rounded-pill text-muted-foreground hover:bg-muted hover:text-foreground"
          >
            <X aria-hidden="true" className="size-3" />
          </button>
        ))}
      </div>
      {overflow && (
        <Button variant="icon" aria-label="Scroll tabs right" title="Scroll tabs right" className="size-7 self-center"
          onClick={() => strip.current?.scrollBy({ left: 200 })}>
          <ChevronRight className="size-4" aria-hidden="true" />
        </Button>
      )}
      {ended.length > 0 && (
        <Button variant="icon" aria-label="Close ended tabs" title="Close ended tabs" className="size-7 self-center"
          onClick={() => ended.forEach((terminal) => onCloseTerminal(terminal.terminalId))}>
          <ListX className="size-4" aria-hidden="true" />
        </Button>
      )}
      <div className="flex shrink-0 items-center gap-1 border-l border-border/60 pl-1.5">
        {onOpenTerminalForSelected && (
          <button
            type="button"
            disabled={!selectedTicketId}
            aria-label={selectedTicketKey ? `Open terminal for ${selectedTicketKey}` : 'Open terminal'}
            title={selectedTicketKey ? `Open terminal for ${selectedTicketKey}` : 'Select a ticket to open a terminal'}
            onClick={onOpenTerminalForSelected}
            className="inline-flex size-7 shrink-0 cursor-pointer items-center justify-center rounded-pill text-muted-foreground transition-colors duration-150 hover:bg-muted hover:text-foreground disabled:cursor-not-allowed disabled:opacity-40"
          >
            <Plus aria-hidden="true" className="size-3.5" />
          </button>
        )}

        {isBroadcastActive && (
          <button
            type="button"
            data-testid="broadcast-active-indicator"
            aria-pressed="true"
            title="Broadcast input is on — click to turn off"
            onClick={onToggleBroadcast}
            className="inline-flex h-6 shrink-0 cursor-pointer items-center gap-1 whitespace-nowrap rounded-pill bg-primary/15 px-2 text-[12px] font-medium text-primary transition-colors duration-150 hover:bg-primary/25"
          >
            <Radio aria-hidden="true" className="size-3 shrink-0" />
            <span>
              Broadcast · {groupedTerminalIds.size} {groupedTerminalIds.size === 1 ? 'tab' : 'tabs'}
            </span>
          </button>
        )}

        {onResumeSession && (
          <SessionsMenu
            terminals={allTerminals}
            ticketId={sessionsTicketId}
            ticketKey={sessionsTicketKey}
            projectId={projectId}
            realtime={realtime}
            openDownward={maximized && !collapsed}
            onResumeSession={onResumeSession}
            onFocusTerminal={onFocusTerminal}
            onSignIn={onSignIn}
            onNewSession={onNewSessionForTicket}
          />
        )}

        {tabBarActions}

        <Button
          variant="icon"
          aria-label={maximized ? 'Restore terminal dock height' : 'Maximize terminal dock height'}
          title={maximized ? 'Restore dock height' : 'Maximize dock height'}
          onClick={onToggleMaximize}
          className="size-7 shrink-0"
        >
          {maximized ? <Minimize2 aria-hidden="true" className="size-3.5" /> : <Maximize2 aria-hidden="true" className="size-3.5" />}
        </Button>

        <Button
          variant="icon"
          aria-label={collapsed ? 'Expand terminal dock' : 'Collapse terminal dock'}
          aria-expanded={!collapsed}
          title={collapsed ? 'Expand terminal dock (Alt+`)' : 'Collapse terminal dock (Alt+`)'}
          onClick={onToggleCollapsed}
          className="size-7 shrink-0"
        >
          {collapsed ? <ChevronUp aria-hidden="true" className="size-4" /> : <ChevronDown aria-hidden="true" className="size-4" />}
        </Button>
      </div>
    </div>
  )
}
