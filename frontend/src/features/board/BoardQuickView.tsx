import { memo, useEffect, useRef } from 'react'
import { ExternalLink, FileText, FlaskConical, X } from 'lucide-react'
import { useT } from '../../lib/useLanguage'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { Button } from '../../shared/ui/Button'
import { OpenInJiraLink, sanitizeJiraUrl } from '../../shared/ui/OpenInJiraLink'
import { formatAgentFooter } from '../agents/agentApi'
import { useTicket } from '../tickets/useTickets'
import { normalizeColumn, type Substate } from '../workflow/workflowApi'
import { StatusPill } from './BoardCard'
import {
  localizedColumnLabel,
  localizedReviewLabel,
  localizedTestLabel,
  providerLabel,
  relativeTime,
  resolveCardStatus,
  resolveNextStep,
  resolvePreferredTab,
  resolveReason,
  type PreferredTab,
} from './cardMeta'
import { useAgentSummary } from './useAgentSummaries'
import { useWorkflowCard } from './useWorkflowCards'

export interface BoardQuickViewProps {
  projectId: string | null
  ticketId: string
  onClose: () => void
  onOpenWorkspace: (ticketId: string, tab?: PreferredTab) => void
}

/**
 * Lightweight, non-modal quick view anchored inside the board canvas.
 * Subscribes only to the inspected ticket so live events update it in place without resetting filters.
 */
export const BoardQuickView = memo(function BoardQuickView({
  projectId,
  ticketId,
  onClose,
  onOpenWorkspace,
}: BoardQuickViewProps) {
  const t = useT()
  const closeRef = useRef<HTMLButtonElement>(null)
  const ticket = useTicket(projectId, ticketId)
  const workflow = useWorkflowCard(projectId, ticketId)
  const agentSummary = useAgentSummary(projectId, ticketId)

  useEffect(() => {
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === 'Escape' && !e.defaultPrevented) {
        e.preventDefault()
        onClose()
      }
    }

    window.addEventListener('keydown', onKeyDown)
    return () => window.removeEventListener('keydown', onKeyDown)
  }, [onClose])

  if (!ticket) {
    return (
      <section
        data-testid="board-quick-view"
        role="region"
        aria-label={t('board.quickView.title')}
        className="ks-board-quick-view"
      >
        <header className="flex items-center justify-between border-b border-border px-4 py-3">
          <h2 className="text-ui font-semibold text-foreground">{t('board.quickView.title')}</h2>
          <Button ref={closeRef} variant="icon" aria-label={t('board.quickView.closeAria')} onClick={onClose} className="size-7">
            <X aria-hidden="true" className="size-4" />
          </Button>
        </header>
        <div className="flex flex-1 flex-col items-start gap-3 p-4">
          <p className="text-ui text-muted-foreground">{t('board.quickView.missing')}</p>
          <Button variant="secondary" onClick={onClose}>
            {t('board.quickView.close')}
          </Button>
        </div>
      </section>
    )
  }

  const column = normalizeColumn(workflow?.column ?? ticket.column)
  const substate = (workflow?.substate ?? ticket.substate ?? 'idle') as Substate
  const reasonLabel = resolveReason(workflow?.reason, workflow?.signInRestored, t)
  const status = resolveCardStatus(column, substate, workflow, reasonLabel, agentSummary, t)
  const nextStep = resolveNextStep(column, substate, workflow, agentSummary, t)
  const preferredTab = resolvePreferredTab(column, substate, workflow?.reason)
  const agentLabel = (agentSummary ? formatAgentFooter(agentSummary, workflow) : null) ?? providerLabel(workflow?.codeProvider)
  const jiraUrl = sanitizeJiraUrl(ticket.jiraUrl)
  const contextPercent =
    agentSummary?.contextPercent !== null && agentSummary?.contextPercent !== undefined
      ? Math.max(0, Math.min(100, Math.round(agentSummary.contextPercent)))
      : null

  return (
    <section
      data-testid="board-quick-view"
      role="region"
      aria-label={t('board.quickView.ariaFor', { issueKey: ticket.issueKey })}
      className="ks-board-quick-view"
    >
      <header className="flex items-center gap-2 border-b border-border px-4 py-3">
        <span className="font-mono text-code font-medium text-muted-foreground">{ticket.issueKey}</span>
        <span className="rounded-pill bg-muted px-2 py-0.5 text-meta font-medium text-foreground">
          {localizedColumnLabel(column, t)}
        </span>
        <div className="ml-auto flex items-center gap-1">
          {jiraUrl && <OpenInJiraLink url={jiraUrl} variant="card" issueKey={ticket.issueKey} />}
          <Button ref={closeRef} variant="icon" aria-label={t('board.quickView.closeAria')} onClick={onClose} className="size-7">
            <X aria-hidden="true" className="size-4" />
          </Button>
        </div>
      </header>

      <div className="flex min-h-0 flex-1 flex-col gap-4 overflow-y-auto p-4">
        <div className="flex flex-col gap-2">
          <h2 className="text-title font-semibold text-foreground">{ticket.title}</h2>
          <div className="flex flex-wrap items-center gap-2">
            {status && <StatusPill status={status} />}
            <span className="text-meta text-muted-foreground">{t('board.nextPrefix', { step: nextStep })}</span>
          </div>
        </div>

        {(workflow?.waitingDetail || agentSummary?.lastLine) && (
          <div className="rounded-card border border-border bg-surface/60 px-3 py-2 text-meta text-foreground">
            {workflow?.waitingDetail && <p>{workflow.waitingDetail}</p>}
            {agentSummary?.lastLine && <p className="text-muted-foreground">{agentSummary.lastLine}</p>}
          </div>
        )}

        <dl className="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-meta">
          <dt className="text-muted-foreground">{t('board.quickView.owner')}</dt>
          <dd className="flex min-w-0 items-center gap-1.5 text-foreground">
            {agentLabel ? (
              <>
                <AgentIcon
                  provider={workflow?.codeProvider ?? agentSummary?.provider}
                  label={t('board.card.agentAria', { name: agentLabel })}
                  className="size-3.5 shrink-0"
                />
                <span className="truncate">{agentLabel}</span>
              </>
            ) : (
              <span className="text-muted-foreground">{t('board.quickView.notStarted')}</span>
            )}
          </dd>

          {contextPercent !== null && (
            <>
              <dt className="text-muted-foreground">{t('board.quickView.context')}</dt>
              <dd className="font-mono text-code text-foreground">{contextPercent}%</dd>
            </>
          )}

          {workflow?.branch && (
            <>
              <dt className="text-muted-foreground">{t('board.quickView.branch')}</dt>
              <dd className="truncate font-mono text-code text-foreground">{workflow.branch}</dd>
            </>
          )}

          <dt className="text-muted-foreground">{t('board.quickView.ac')}</dt>
          <dd className="text-foreground">
            {ticket.acFound ? t('board.quickView.acCount', { count: ticket.acCount }) : t('board.quickView.acNone')}
          </dd>

          {workflow?.lastTest && (
            <>
              <dt className="text-muted-foreground">{t('board.quickView.tests')}</dt>
              <dd className="text-foreground">{localizedTestLabel(workflow.lastTest, t)}</dd>
            </>
          )}

          {workflow?.lastCodeReview && (
            <>
              <dt className="text-muted-foreground">{t('board.quickView.codeReview')}</dt>
              <dd className="text-foreground capitalize">{localizedReviewLabel(workflow.lastCodeReview, t)}</dd>
            </>
          )}

          <dt className="text-muted-foreground">{t('board.quickView.updated')}</dt>
          <dd className="text-muted-foreground">{relativeTime(workflow?.updatedAt ?? ticket.lastActivityAt)}</dd>
        </dl>

        <div className="mt-auto flex flex-col gap-2 border-t border-border pt-3">
          <div className="flex flex-wrap gap-2">
            <Button
              variant={preferredTab === 'plan' ? 'primary' : 'secondary'}
              onClick={() => onOpenWorkspace(ticket.id, 'plan')}
              className="flex-1"
            >
              <FileText aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{t('board.action.openPlan')}</span>
            </Button>
            <Button
              variant={preferredTab === 'test' ? 'primary' : 'secondary'}
              onClick={() => onOpenWorkspace(ticket.id, 'test')}
              className="flex-1"
            >
              <FlaskConical aria-hidden="true" className="size-3.5 shrink-0" />
              <span>{t('board.action.openVerification')}</span>
            </Button>
          </div>
          <Button variant="ghost" onClick={() => onOpenWorkspace(ticket.id)} className="w-full justify-center">
            <ExternalLink aria-hidden="true" className="size-3.5 shrink-0" />
            <span>{t('board.action.openWorkspace')}</span>
          </Button>
          <p className="text-meta text-muted-foreground">{t('board.quickView.escHint')}</p>
        </div>
      </div>
    </section>
  )
})
