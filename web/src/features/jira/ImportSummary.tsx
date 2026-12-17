import { CheckCircle2, XCircle } from 'lucide-react'
import type { ImportResult } from '../../lib/jira'

const OUTCOME_TEXT: Record<ImportResult['outcome'], string> = {
  imported: 'Imported',
  updated: 'New version',
  unchanged: 'Up to date',
  failed: 'Failed',
}

export interface ImportSummaryProps {
  results: ImportResult[]
  onOpenTicket?: (ticketId: string) => void
}

/** Displays per-issue import outcomes with status icon + text and an optional Open link. */
export function ImportSummary({ results, onOpenTicket }: ImportSummaryProps) {
  return (
    <ul aria-label="Import results" className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3">
      {results.map((r) => {
        const ok = r.outcome !== 'failed'
        const Icon = ok ? CheckCircle2 : XCircle

        return (
          <li key={r.issueKey} className="flex items-center gap-2 text-[13px]">
            <Icon aria-hidden="true" className={`size-4 shrink-0 ${ok ? 'text-success' : 'text-danger'}`} />
            <span className="font-mono text-[12.5px] text-foreground">{r.issueKey}</span>
            <span className="text-foreground">{OUTCOME_TEXT[r.outcome]}</span>
            {r.version !== null && <span className="text-muted-foreground">v{r.version}</span>}
            {r.error && <span className="text-muted-foreground">— {r.error}</span>}
            {r.ticketId && onOpenTicket && (
              <button
                type="button"
                className="ml-auto cursor-pointer text-[13px] font-medium text-link underline"
                onClick={() => onOpenTicket(r.ticketId!)}
              >
                Open
              </button>
            )}
          </li>
        )
      })}
    </ul>
  )
}
