import { ChevronRight, Globe, Network, Sigma } from 'lucide-react'
import { agentCountSummary } from './teamState'
import type { Team } from './workflowApi'

const checks = [
  { kind: 'formal', name: 'Formal Verification', icon: Sigma, required: true },
  { kind: 'evidence', name: 'Evidence Verification', icon: Globe, required: false },
] as const

export function VerificationSummary({ disabled, onConfigure }: {
  disabled: boolean
  onConfigure: (kind: (typeof checks)[number]['kind']) => void
}) {
  return (
    <section aria-label="Verification" className="flex flex-col gap-2.5">
      <h3 className="text-ui font-semibold text-foreground">Verification</h3>
      <ul className="flex flex-col gap-2">
        {checks.map(({ kind, name, icon: Icon, required }) => (
          <li key={kind}>
            <button
              type="button"
              aria-label={`${name} ${required ? 'Required' : 'Optional'}`}
              aria-haspopup="dialog"
              disabled={disabled}
              onClick={() => onConfigure(kind)}
              className="flex w-full cursor-pointer items-center gap-2 rounded-control border border-border px-2.5 py-2 text-left text-ui text-foreground hover:bg-muted disabled:cursor-not-allowed disabled:opacity-60"
            >
              <Icon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
              <span className="min-w-0 flex-1">{name}</span>
              <span className={`shrink-0 rounded-pill px-2.5 py-0.5 text-meta font-medium ${required ? 'bg-tint-green text-success' : 'bg-muted text-muted-foreground'}`}>
                {required ? 'Required' : 'Optional'}
              </span>
              <ChevronRight aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
            </button>
          </li>
        ))}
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
