import { Inbox } from 'lucide-react'

/** Workflow columns (plan §7). M1 ships the empty shell; tickets arrive with M2/M3. */
export const WORKFLOW_COLUMNS = ['Backlog', 'Explain', 'Plan', 'Plan Review', 'Implement', 'Testing', 'Code Review', 'Done'] as const

export function Board() {
  return (
    <div className="flex h-full gap-3 overflow-x-auto p-3" aria-label="Kanban board">
      {WORKFLOW_COLUMNS.map((name) => (
        <section
          key={name}
          aria-labelledby={`col-${name}`}
          className="flex h-full w-[var(--layout-column)] shrink-0 flex-col rounded-card border border-border bg-surface"
        >
          <header className="flex h-9 items-center justify-between border-b border-border px-3">
            <h2 id={`col-${name}`} className="text-[13px] font-semibold">
              {name}
            </h2>
            <span className="font-mono text-[12px] text-muted-foreground" aria-label="0 tickets">
              0
            </span>
          </header>
          <div className="flex flex-1 flex-col items-center justify-center gap-1 p-4 text-center text-[12px] text-muted-foreground">
            <Inbox aria-hidden="true" className="size-4" />
            <span>No tickets</span>
          </div>
        </section>
      ))}
    </div>
  )
}
