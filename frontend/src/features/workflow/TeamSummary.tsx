import { Globe, Network, Sigma } from 'lucide-react'
import { agentCountSummary } from './teamState'
import type { Team } from './workflowApi'

/** Verification row list shown below Code Review in Agent & options. */
export function VerificationSummary() {
  return (
    <section aria-label="Verification" className="flex flex-col gap-2.5">
      <h3 className="text-ui font-semibold text-foreground">Verification</h3>
      <ul className="flex flex-col gap-2">
        <li className="flex items-center justify-between gap-2 text-ui text-foreground">
          <span className="inline-flex min-w-0 items-center gap-2">
            <Sigma aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            <span className="truncate">Formal Verification</span>
          </span>
          <span className="shrink-0 rounded-pill bg-tint-green px-2.5 py-0.5 text-meta font-medium text-success">
            Required
          </span>
        </li>
        <li className="flex items-center justify-between gap-2 text-ui text-foreground">
          <span className="inline-flex min-w-0 items-center gap-2">
            <Globe aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            <span className="truncate">Evidence Verification</span>
          </span>
          <span className="shrink-0 rounded-pill bg-muted px-2.5 py-0.5 text-meta font-medium text-muted-foreground">
            Optional
          </span>
        </li>
      </ul>
    </section>
  )
}

/** Footer summary showing total implementation agents and reviewers (Lead included). */
export function TeamSummaryFooter({ team }: { team: Team }) {
  return (
    <div
      aria-label="Agent team summary"
      className="flex flex-wrap items-center justify-between gap-2 rounded-card border border-border bg-surface px-3 py-2 text-meta font-medium text-foreground"
    >
      <span className="inline-flex items-center gap-1.5">
        <Network aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
        <span>{agentCountSummary(team.implementation, 'code')}</span>
      </span>
      <span>{agentCountSummary(team.codeReview, 'review')}</span>
    </div>
  )
}
