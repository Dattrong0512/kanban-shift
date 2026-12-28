import { memo } from 'react'
import { ArrowRight, Eye, Hand } from 'lucide-react'
import { useT } from '../../lib/useLanguage'
import { AgentIcon } from '../../shared/ui/AgentIcon'
import { Button } from '../../shared/ui/Button'
import type { AgentSummary } from '../agents/agentApi'
import type { Column, Substate, WorkflowCard, WorkflowReason } from '../workflow/workflowApi'
import { StatusPill } from './BoardCard'
import {
  localizedColumnLabel,
  providerLabel,
  resolveCardStatus,
  resolveNextStep,
  resolveReason,
  type PreferredTab,
} from './cardMeta'

export interface NeedsYouItem {
  id: string
  issueKey: string
  title: string
  column: Column
  substate: Substate
  reason: WorkflowReason | null
  signInRestored: boolean
  needsUser: boolean
  needsUserReason: string | null
  agentStatus: AgentSummary['status'] | null
  provider: AgentSummary['provider'] | null
  preferredTab: PreferredTab
}

export interface BoardNeedsYouProps {
  items: readonly NeedsYouItem[]
  onQuickView: (ticketId: string) => void
  onOpenTab: (ticketId: string, tab: PreferredTab) => void
}

/** Compact action queue shown directly below the board when 1-5 visible tickets include pending user actions. */
export const BoardNeedsYou = memo(function BoardNeedsYou({
  items,
  onQuickView,
  onOpenTab,
}: BoardNeedsYouProps) {
  const t = useT()

  if (items.length === 0) {
    return null
  }

  return (
    <section aria-label={t('board.needsYou.title')} className="ks-board-needs-you">
      <div className="flex flex-wrap items-center gap-2">
        <Hand aria-hidden="true" className="size-3.5 shrink-0 text-warning" />
        <h2 className="text-ui font-semibold text-foreground">{t('board.needsYou.title')}</h2>
        <span
          aria-label={t('board.needsYou.pendingAria', { count: items.length })}
          className="rounded-pill bg-tint-amber px-2 py-0.5 font-mono text-code text-foreground tabular-nums"
        >
          {items.length}
        </span>
        <span className="text-meta text-muted-foreground">{t('board.needsYou.subtitle')}</span>
      </div>
      <ul data-needs-you-layout="rows" className="ks-board-needs-list">
        {items.map((item) => {
          const fakeWorkflow: WorkflowCard | null = item.reason || item.substate !== 'idle'
            ? {
                ticketId: item.id,
                column: item.column,
                substate: item.substate,
                reason: item.reason,
                revision: 1,
                branch: null,
                codeProvider: item.provider,
                lastTest: null,
                lastCodeReview: null,
                updatedAt: 0,
                signInRestored: item.signInRestored,
              }
            : null
          const fakeAgent: AgentSummary | null =
            item.needsUser || item.agentStatus
              ? {
                  ticketId: item.id,
                  projectId: '',
                  status: item.agentStatus ?? 'needs_user',
                  provider: item.provider,
                  model: null,
                  effort: null,
                  lastLine: null,
                  contextPercent: null,
                  needsUser: item.needsUser,
                  needsUserReason: item.needsUserReason,
                  updatedAt: 0,
                }
              : null
          const reasonLabel = resolveReason(item.reason, item.signInRestored, t)
          const status = resolveCardStatus(item.column, item.substate, fakeWorkflow, reasonLabel, fakeAgent, t)
          const nextStep = resolveNextStep(item.column, item.substate, fakeWorkflow, fakeAgent, t)
          const ownerName = providerLabel(item.provider)
          const tabLabel =
            item.preferredTab === 'plan'
              ? t('board.action.openPlan')
              : item.preferredTab === 'test'
                ? t('board.action.openVerification')
                : t('board.action.open')

          return (
            <li key={item.id} className="ks-board-needs-item">
              <div className="flex min-w-0 flex-1 flex-wrap items-center gap-x-3 gap-y-1">
                <span className="shrink-0 font-mono text-code text-muted-foreground">{item.issueKey}</span>
                <span className="min-w-0 truncate text-body font-medium text-foreground">{item.title}</span>
                <span className="shrink-0 text-meta text-muted-foreground">{localizedColumnLabel(item.column, t)}</span>
                {status && <StatusPill status={status} />}
                <span className="truncate text-meta text-muted-foreground">{t('board.nextPrefix', { step: nextStep })}</span>
              </div>
              <div className="flex shrink-0 items-center gap-1.5 text-meta text-muted-foreground">
                {ownerName ? (
                  <>
                    <AgentIcon
                      provider={item.provider}
                      label={t('board.card.agentAria', { name: ownerName })}
                      className="size-3.5 shrink-0"
                    />
                    <span className="truncate">{ownerName}</span>
                  </>
                ) : (
                  <span>{t('board.needsYou.ownerUnassigned')}</span>
                )}
              </div>
              <div className="flex shrink-0 items-center gap-1.5">
                <Button
                  variant="ghost"
                  aria-label={t('board.action.quickViewAria', { issueKey: item.issueKey })}
                  onClick={() => onQuickView(item.id)}
                  className="h-7 px-2 text-meta"
                >
                  <Eye aria-hidden="true" className="size-3.5" />
                  <span>{t('board.action.quickView')}</span>
                </Button>
                <Button
                  variant="secondary"
                  aria-label={t('board.action.openTabAria', { action: tabLabel, issueKey: item.issueKey })}
                  onClick={() => onOpenTab(item.id, item.preferredTab)}
                  className="h-7 px-2.5 text-meta"
                >
                  <span>{tabLabel}</span>
                  <ArrowRight aria-hidden="true" className="size-3.5" />
                </Button>
              </div>
            </li>
          )
        })}
      </ul>
    </section>
  )
})
