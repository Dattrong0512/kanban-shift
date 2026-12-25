import { ArrowUpRight, FlaskConical, Folder, Globe, Sigma, type LucideIcon } from 'lucide-react'
import { Button, Chip } from '../../shared/ui'
import { relativeTime } from '../board/cardMeta'
import type { TestResult } from '../workflow/workflowApi'
import type { QaRun } from './browserQaApi'
import type { FormalRun } from './formalApi'
import { qaResult } from './QaRunReport'
import { formatDuration } from './testFormat'
import { formalResult, testsResult, type LaneResult } from './testLanes'

interface HistoryEntry {
  key: string
  kind: 'Automated Tests' | 'Formal Verification' | 'Browser QA'
  icon: LucideIcon
  label: string | null
  result: LaneResult
  startedAt: number
  endedAt: number | null
  actionLabel: string
  onOpen: () => void
}

interface Props {
  tests: TestResult[]
  formal: FormalRun | null
  qa: QaRun | null
  onOpenTestRun: (runId: string) => void
  onOpenFormal: () => void
  onOpenQa: () => void
}

/** Unified chronological list of Automated Tests, Formal Verification and Browser QA runs, newest first. */
export function RunHistoryPanel({ tests, formal, qa, onOpenTestRun, onOpenFormal, onOpenQa }: Props) {
  const entries: HistoryEntry[] = []

  for (const run of tests) {
    const hasEvidence = (run.evidence?.length ?? 0) > 0
    entries.push({
      key: `test-${run.id}`,
      kind: 'Automated Tests',
      icon: FlaskConical,
      label: run.runNumber !== undefined ? `Run #${run.runNumber}` : null,
      result: testsResult(run),
      startedAt: run.startedAt,
      endedAt: run.endedAt,
      actionLabel: hasEvidence ? 'Report & evidence' : 'View report',
      onOpen: () => onOpenTestRun(run.id),
    })
  }

  if (formal) {
    entries.push({
      key: `formal-${formal.id}`,
      kind: 'Formal Verification',
      icon: Sigma,
      label: null,
      result: formalResult(formal),
      startedAt: formal.startedAt,
      endedAt: formal.endedAt ?? null,
      actionLabel: 'View report',
      onOpen: onOpenFormal,
    })
  }

  if (qa) {
    const hasEvidence = qa.files.some((file) => !file.deleted)
    entries.push({
      key: `qa-${qa.id}`,
      kind: 'Browser QA',
      icon: Globe,
      label: `Run #${qa.number}`,
      result: qaResult(qa),
      startedAt: qa.startedAt,
      endedAt: qa.endedAt ?? null,
      actionLabel: hasEvidence ? 'Report & evidence' : 'View report',
      onOpen: onOpenQa,
    })
  }

  entries.sort((a, b) => b.startedAt - a.startedAt)

  return (
    <section aria-label="Run History" className="flex flex-col gap-3">
      <div className="flex items-center justify-between gap-2">
        <h2 className="text-title font-semibold text-foreground">Run History</h2>
        <Folder aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
      </div>

      {entries.length === 0 ? (
        <div className="flex flex-col items-center justify-center gap-2 rounded-card border border-border bg-surface px-4 py-8 text-center">
          <Folder aria-hidden="true" className="size-5 text-muted-foreground" />
          <p className="text-ui text-muted-foreground">No verification runs yet</p>
        </div>
      ) : (
        <ol aria-label="Verification run history" className="divide-y divide-border rounded-card border border-border bg-card shadow-card">
          {entries.map((entry) => {
            const Icon = entry.icon
            const duration = entry.endedAt !== null ? formatDuration(Math.max(0, entry.endedAt - entry.startedAt)) : null
            return (
              <li key={entry.key} className="flex flex-wrap items-center gap-x-3 gap-y-2 px-4 py-3 text-ui">
                <span className="inline-flex min-w-0 items-center gap-2 font-medium text-foreground">
                  <Icon aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
                  <span className="truncate">{entry.kind}</span>
                  {entry.label && <span className="font-mono text-code text-muted-foreground">{entry.label}</span>}
                </span>
                <Chip tone={entry.result.tone} icon={entry.result.icon} spin={entry.result.tone === 'running'}>
                  {entry.result.label}
                </Chip>
                <span className="text-meta text-muted-foreground">
                  <time dateTime={new Date(entry.startedAt).toISOString()} title={new Date(entry.startedAt).toLocaleString('en')}>
                    {relativeTime(entry.startedAt)}
                  </time>
                  {duration ? ` · ${duration}` : ''}
                </span>
                <Button variant="ghost" onClick={entry.onOpen} className="ml-auto h-8 px-2.5 text-meta">
                  {entry.actionLabel}
                  <ArrowUpRight aria-hidden="true" className="size-3.5" />
                </Button>
              </li>
            )
          })}
        </ol>
      )}
    </section>
  )
}
