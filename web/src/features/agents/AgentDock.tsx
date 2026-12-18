import { useCallback, useMemo, type MouseEvent, type ReactNode } from 'react'
import {
  Activity,
  AlertTriangle,
  CheckCircle2,
  ChevronDown,
  ChevronUp,
  Hourglass,
  Loader2,
  ScrollText,
  X,
  XCircle,
  type LucideIcon,
} from 'lucide-react'
import { Button } from '../../components/Button'
import { ResizeHandle } from '../../components/ResizeHandle'
import type { Realtime } from '../../lib/realtime'
import {
  isTerminalActive,
  terminalRoleLabel,
  type StartTerminalRequest,
  type TerminalDescriptor,
} from '../../lib/terminals'
import { TicketLogs } from '../tickets/TicketLogs'
import { formatActivityTime, type ActivityEntry } from './activityFeed'
import { useBroadcastGroup } from './broadcastGroup'
import { BroadcastToggleButton } from './BroadcastToggleButton'
import { TerminalView } from './TerminalView'

export const DOCK = { min: 120, max: 600, initial: 300, collapsedHeight: 40 } as const
export const ACTIVITY_TAB_ID = 'activity'
export const LOGS_TAB_ID = 'logs'

export interface AgentDockProps {
  terminals: readonly TerminalDescriptor[]
  activeTab: string
  onSelectTab: (tabId: string) => void
  collapsed: boolean
  onCollapsedChange: (collapsed: boolean) => void
  height: number
  onHeightChange: (height: number) => void
  activities: readonly ActivityEntry[]
  realtime: Realtime | null
  projectId?: string | null
  selectedTicketId?: string | null
  selectedTicketKey?: string | null
  focusRequest?: number
  onSelectTicket?: (ticketId: string) => void
  onResumeSessionInTerminal?: (ticketId: string, request: StartTerminalRequest) => Promise<void>
  onTerminalInput: (terminalId: string, data: string) => void
  onTerminalResize: (terminalId: string, cols: number, rows: number) => void
  onHandBack?: (terminalId: string) => void
  onStopTerminal?: (terminalId: string) => void
  onDismissTerminal?: (terminalId: string) => void
  /** Phase 3 (@limits-broadcast): grouped terminal tab IDs shown underlined in `--primary`. */
  groupedTerminalIds?: ReadonlySet<string>
  /** Phase 3 (@limits-broadcast): invoked on Ctrl+click / Meta+click of a terminal tab (never Activity or Logs). */
  onToggleTerminalGroup?: (terminalId: string) => void
  /** Phase 3 (@limits-broadcast): optional controls placed next to the collapse button in the dock tab bar. */
  tabBarActions?: ReactNode
}

function terminalTabStatus(t: TerminalDescriptor): { icon: LucideIcon; tone: string; spin?: boolean; label: string } {
  if (t.status === 'running' || t.status === 'starting') {
    return { icon: Loader2, tone: 'text-running', spin: true, label: 'Running' }
  }

  if (t.status === 'queued') {
    return { icon: Hourglass, tone: 'text-warning', label: 'Waiting' }
  }

  if (t.status === 'failed' || (t.status === 'exited' && t.exitCode !== 0)) {
    return { icon: AlertTriangle, tone: 'text-warning', label: 'Attention' }
  }

  if (t.status === 'exited') {
    return { icon: CheckCircle2, tone: 'text-success', label: 'Exited' }
  }

  return { icon: XCircle, tone: 'text-muted-foreground', label: 'Stopped' }
}

/**
 * Bottom terminal dock sitting beneath the Board/Changes canvas (D33).
 * Contains the project-wide Activity feed, selected-ticket Logs, plus one interactive xterm.js tab per ticket terminal.
 */
export function AgentDock({
  terminals,
  activeTab,
  onSelectTab,
  collapsed,
  onCollapsedChange,
  height,
  onHeightChange,
  activities,
  realtime,
  projectId = null,
  selectedTicketId = null,
  selectedTicketKey = null,
  focusRequest = 0,
  onSelectTicket,
  onResumeSessionInTerminal,
  onTerminalInput,
  onTerminalResize,
  onHandBack,
  onStopTerminal,
  onDismissTerminal,
  groupedTerminalIds,
  onToggleTerminalGroup,
  tabBarActions,
}: AgentDockProps) {
  const openTerminalIds = useMemo(() => terminals.map((t) => t.terminalId), [terminals])
  const broadcast = useBroadcastGroup(openTerminalIds)
  const externallyControlledBroadcast = groupedTerminalIds !== undefined || onToggleTerminalGroup !== undefined
  const effectiveGroupedIds = groupedTerminalIds ?? broadcast.groupedIds
  const effectiveToggleGroup = onToggleTerminalGroup ?? broadcast.toggleTab

  const handleTerminalInput = useCallback(
    (terminalId: string, data: string) => {
      if (externallyControlledBroadcast) {
        onTerminalInput(terminalId, data)
        return
      }

      void broadcast.dispatchInput(terminalId, data, onTerminalInput)
    },
    [externallyControlledBroadcast, broadcast, onTerminalInput],
  )

  const effectiveTab =
    activeTab === ACTIVITY_TAB_ID || activeTab === LOGS_TAB_ID || terminals.some((t) => t.terminalId === activeTab)
      ? activeTab
      : ACTIVITY_TAB_ID

  const activeTerminal = terminals.find((t) => t.terminalId === effectiveTab) ?? null

  const handleTabClick = (event: MouseEvent<HTMLButtonElement>, tabId: string, isTerminalTab: boolean) => {
    if (isTerminalTab && (event.ctrlKey || event.metaKey)) {
      event.preventDefault()
      effectiveToggleGroup(tabId)
      return
    }

    onSelectTab(tabId)

    if (collapsed) {
      onCollapsedChange(false)
    }
  }

  return (
    <section
      aria-label="Agent terminals"
      ref={(el) => {
        // Height via CSSOM (CSP style-src 'self' compatible; no inline style attribute).
        if (el) {
          el.style.height = `${collapsed ? DOCK.collapsedHeight : height}px`
        }
      }}
      className="flex shrink-0 flex-col border-t border-border bg-card"
    >
      {!collapsed && (
        <ResizeHandle
          orientation="horizontal"
          label="Resize terminal dock"
          value={height}
          min={DOCK.min}
          max={DOCK.max}
          onChange={onHeightChange}
        />
      )}

      <div className="flex h-[38px] shrink-0 items-stretch gap-1 border-b border-border bg-surface px-2">
        <div role="tablist" aria-label="Terminal tabs" className="flex min-w-0 flex-1 items-stretch gap-0.5 overflow-x-auto">
          <button
            type="button"
            role="tab"
            id="dock-tab-activity"
            aria-selected={effectiveTab === ACTIVITY_TAB_ID}
            aria-controls="dock-panel-activity"
            onClick={(e) => handleTabClick(e, ACTIVITY_TAB_ID, false)}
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
            title={selectedTicketKey ? `Logs for ${selectedTicketKey}` : 'Selected ticket logs'}
            onClick={(e) => handleTabClick(e, LOGS_TAB_ID, false)}
            className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 whitespace-nowrap border-b-2 px-2.5 text-[12.5px] transition-colors duration-150 ease-out ${
              effectiveTab === LOGS_TAB_ID
                ? 'border-primary font-semibold text-foreground'
                : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
            }`}
          >
            <ScrollText aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Logs</span>
          </button>

          {terminals.map((t) => {
            const selected = effectiveTab === t.terminalId
            const status = terminalTabStatus(t)
            const StatusIcon = status.icon
            const roleLabel = terminalRoleLabel(t)
            const isGrouped = effectiveGroupedIds.has(t.terminalId)

            return (
              <button
                key={t.terminalId}
                type="button"
                role="tab"
                id={`dock-tab-${t.terminalId}`}
                aria-selected={selected}
                aria-controls={`dock-panel-${t.terminalId}`}
                data-terminal-tab={t.terminalId}
                data-grouped={isGrouped ? 'true' : undefined}
                title={`${t.ticketKey} · ${roleLabel} (${status.label}) — Ctrl+click to toggle broadcast group`}
                onClick={(e) => handleTabClick(e, t.terminalId, true)}
                className={`inline-flex shrink-0 cursor-pointer items-center gap-1.5 whitespace-nowrap border-b-2 px-2.5 text-[12.5px] transition-colors duration-150 ease-out ${
                  selected
                    ? 'border-primary font-semibold text-foreground'
                    : 'border-transparent font-medium text-muted-foreground hover:text-foreground'
                }`}
              >
                <StatusIcon
                  aria-hidden="true"
                  className={`size-3.5 shrink-0 ${status.tone} ${status.spin ? 'animate-spin motion-reduce:animate-none' : ''}`}
                />
                <span className={`font-mono ${isGrouped ? 'underline decoration-primary decoration-2 underline-offset-[3px]' : ''}`}>
                  {t.ticketKey}
                </span>
                {' · '}
                <span className="text-[12px] font-normal text-muted-foreground">{roleLabel}</span>
              </button>
            )
          })}
        </div>

        <div className="flex shrink-0 items-center gap-1 pl-1">
          {activeTerminal && !isTerminalActive(activeTerminal.status) && onDismissTerminal && (
            <Button
              variant="icon"
              aria-label={`Close ${activeTerminal.ticketKey} terminal tab`}
              onClick={() => onDismissTerminal(activeTerminal.terminalId)}
              className="size-7"
            >
              <X aria-hidden="true" className="size-3.5" />
            </Button>
          )}
          {!externallyControlledBroadcast && !tabBarActions && (
            <BroadcastToggleButton
              enabled={broadcast.broadcastEnabled}
              groupedCount={effectiveGroupedIds.size}
              onToggle={broadcast.toggleBroadcast}
            />
          )}
          {tabBarActions}
          <Button
            variant="icon"
            aria-label={collapsed ? 'Expand terminal dock' : 'Collapse terminal dock'}
            aria-expanded={!collapsed}
            onClick={() => onCollapsedChange(!collapsed)}
            className="size-7"
          >
            {collapsed ? <ChevronUp aria-hidden="true" className="size-4" /> : <ChevronDown aria-hidden="true" className="size-4" />}
          </Button>
        </div>
      </div>

      <div className={collapsed ? 'hidden' : 'flex min-h-0 flex-1 flex-col'}>
        <div
          id="dock-panel-activity"
          role="tabpanel"
          aria-labelledby="dock-tab-activity"
          className={effectiveTab === ACTIVITY_TAB_ID ? 'flex min-h-0 flex-1 flex-col overflow-y-auto px-4 py-2.5 text-[13px]' : 'hidden'}
        >
          {activities.length === 0 ? (
            <p className="text-[13px] text-muted-foreground">No recent activity yet.</p>
          ) : (
            <ol aria-label="Project activity" className="flex flex-col gap-0.5">
              {activities.map((entry) => (
                <li key={entry.id} className="flex items-baseline gap-2.5 py-0.5">
                  <span className="w-[62px] shrink-0 font-mono text-[12px] text-subtle-foreground">
                    {formatActivityTime(entry.at)}
                  </span>
                  {entry.ticketId && onSelectTicket ? (
                    <button
                      type="button"
                      onClick={() => onSelectTicket(entry.ticketId!)}
                      className="w-[92px] shrink-0 cursor-pointer truncate text-left font-mono text-[12.5px] font-medium text-foreground hover:text-primary"
                    >
                      {entry.ticketKey}
                    </button>
                  ) : (
                    <span className="w-[92px] shrink-0 truncate font-mono text-[12.5px] text-foreground">{entry.ticketKey}</span>
                  )}
                  <span className="min-w-0 flex-1 text-foreground">{entry.message}</span>
                </li>
              ))}
            </ol>
          )}
        </div>

        <div
          id="dock-panel-logs"
          role="tabpanel"
          aria-labelledby="dock-tab-logs"
          className={effectiveTab === LOGS_TAB_ID ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}
        >
          {effectiveTab === LOGS_TAB_ID &&
            (selectedTicketId ? (
              <TicketLogs
                key={selectedTicketId}
                ticketId={selectedTicketId}
                ticketKey={selectedTicketKey}
                projectId={projectId}
                realtime={realtime}
                onOpenInTerminal={
                  onResumeSessionInTerminal ? (req) => onResumeSessionInTerminal(selectedTicketId, req) : undefined
                }
              />
            ) : (
              <p className="px-4 py-3 text-[13px] text-muted-foreground">Select a ticket on the board to view its logs.</p>
            ))}
        </div>

        {terminals.map((t) => {
          const isSelected = effectiveTab === t.terminalId
          return (
            <div
              key={t.terminalId}
              id={`dock-panel-${t.terminalId}`}
              role="tabpanel"
              aria-labelledby={`dock-tab-${t.terminalId}`}
              className={isSelected ? 'flex min-h-0 flex-1 flex-col' : 'hidden'}
            >
              <TerminalView
                terminal={t}
                realtime={realtime}
                active={isSelected && !collapsed}
                focusRequest={isSelected ? focusRequest : 0}
                onInput={handleTerminalInput}
                onResize={onTerminalResize}
                onHandBack={onHandBack}
                onStop={onStopTerminal}
              />
            </div>
          )
        })}
      </div>
    </section>
  )
}
