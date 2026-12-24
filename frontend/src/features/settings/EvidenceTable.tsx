import { ArrowDown, ArrowUp, ArrowUpDown, Ban, CheckCircle2, CircleHelp, FileQuestion, Loader2, PauseCircle, Trash2, XCircle, type LucideIcon } from 'lucide-react'
import { Button, Chip, type ChipTone } from '../../shared/ui'
import { countOf, formatBytes, type EvidenceEntry } from './evidenceApi'

export type SizeSort = 'none' | 'descending' | 'ascending'

const RESULTS: Record<string, { label: string; tone: ChipTone; icon: LucideIcon }> = {
  passed: { label: 'Passed', tone: 'success', icon: CheckCircle2 },
  failed: { label: 'Failed', tone: 'danger', icon: XCircle },
  blocked: { label: 'Blocked', tone: 'warning', icon: Ban },
  aborted: { label: 'Stopped', tone: 'warning', icon: PauseCircle },
  stale: { label: 'Out of date', tone: 'warning', icon: PauseCircle },
  running: { label: 'Running', tone: 'running', icon: Loader2 },
  bugs: { label: 'Bugs found', tone: 'danger', icon: XCircle },
  noBugs: { label: 'No bugs found', tone: 'success', icon: CheckCircle2 },
}

const UNMATCHED = { label: 'No run', tone: 'neutral' as ChipTone, icon: FileQuestion }

export function resultOf(entry: EvidenceEntry): { label: string; tone: ChipTone; icon: LucideIcon } {
  if (!entry.result) {
    return UNMATCHED
  }

  return RESULTS[entry.result] ?? { label: entry.result, tone: 'neutral', icon: CircleHelp }
}

export function ticketLabel(entry: EvidenceEntry): string {
  return entry.issueKey ?? (entry.kind ? 'Removed ticket' : 'Unknown files')
}

export function runLabel(entry: EvidenceEntry): string {
  if (!entry.runNumber) {
    return '–'
  }

  return entry.kind === 'qa' ? `QA #${entry.runNumber}` : `#${entry.runNumber}`
}

/** Nothing can be deleted in a run that still writes, or in an entry that only holds links. */
export function canDelete(entry: EvidenceEntry): boolean {
  return !entry.running && entry.files > 0
}

interface Props {
  entries: EvidenceEntry[]
  selected: ReadonlySet<string>
  onSelect: (keys: string[], selected: boolean) => void
  sort: SizeSort
  onSort: (sort: SizeSort) => void
  onDelete: (entry: EvidenceEntry) => void
}

const HEAD = 'px-2 py-2 text-left font-semibold whitespace-nowrap'
const CELL = 'px-2 py-2 align-top'

export function EvidenceTable({ entries, selected, onSelect, sort, onSort, onDelete }: Props) {
  const deletable = entries.filter(canDelete)
  const chosen = deletable.filter((e) => selected.has(e.key)).length
  const all = deletable.length > 0 && chosen === deletable.length
  const SortIcon = sort === 'none' ? ArrowUpDown : sort === 'descending' ? ArrowDown : ArrowUp

  return (
    <div className="overflow-x-auto">
      <table className="w-full border-collapse text-ui text-foreground">
        <caption className="sr-only">Evidence files by run</caption>
        <thead className="border-b border-border text-meta text-muted-foreground">
          <tr>
            <th scope="col" className={HEAD}>
              <input
                type="checkbox"
                aria-label="Select all shown runs"
                className="size-4 cursor-pointer accent-primary"
                checked={all}
                disabled={deletable.length === 0}
                ref={(box) => {
                  if (box) {
                    box.indeterminate = chosen > 0 && !all
                  }
                }}
                onChange={(e) => onSelect(deletable.map((entry) => entry.key), e.target.checked)}
              />
            </th>
            <th scope="col" className={HEAD}>Ticket</th>
            <th scope="col" className={HEAD}>Run</th>
            <th scope="col" className={HEAD}>Result</th>
            <th scope="col" className={HEAD}>Evidence</th>
            <th scope="col" className={HEAD} aria-sort={sort}>
              <button
                type="button"
                onClick={() => onSort(sort === 'descending' ? 'ascending' : 'descending')}
                className="inline-flex cursor-pointer items-center gap-1 font-semibold hover:text-foreground"
              >
                Size
                <SortIcon aria-hidden="true" className="size-3.5" />
              </button>
            </th>
            <th scope="col" className={HEAD}>
              <span className="sr-only">Delete</span>
            </th>
          </tr>
        </thead>
        <tbody>
          {entries.map((entry) => {
            const result = resultOf(entry)
            const name = `${ticketLabel(entry)} ${runLabel(entry)}`
            const allowed = canDelete(entry)
            return (
              <tr key={entry.key} className="border-b border-border last:border-b-0">
                <td className={CELL}>
                  <input
                    type="checkbox"
                    aria-label={`Select ${name}`}
                    className="size-4 cursor-pointer accent-primary disabled:cursor-not-allowed"
                    checked={allowed && selected.has(entry.key)}
                    disabled={!allowed}
                    onChange={(e) => onSelect([entry.key], e.target.checked)}
                  />
                </td>
                <td className={CELL}>
                  <span className="font-mono text-code whitespace-nowrap">{ticketLabel(entry)}</span>
                  <span className="block text-meta text-muted-foreground wrap-anywhere">{entry.kind ? entry.projectName ?? 'Removed project' : entry.key}</span>
                </td>
                <td className={`${CELL} font-mono text-code whitespace-nowrap tabular-nums`}>{runLabel(entry)}</td>
                <td className={CELL}>
                  <Chip tone={result.tone} icon={result.icon} spin={entry.running} className="whitespace-nowrap">
                    {result.label}
                  </Chip>
                </td>
                <td className={`${CELL} whitespace-nowrap`}>
                  {countOf(entry.files, 'file')}
                  {entry.links > 0 && (
                    <span className="block text-meta text-muted-foreground" title="KanbanShift does not follow or delete links.">
                      {countOf(entry.links, 'link')} left alone
                    </span>
                  )}
                </td>
                <td className={`${CELL} whitespace-nowrap tabular-nums`}>{formatBytes(entry.sizeBytes)}</td>
                <td className={`${CELL} text-right`}>
                  <Button
                    variant="icon"
                    className="size-8"
                    aria-label={`Delete evidence of ${name}`}
                    title={entry.running ? 'This run is in progress' : undefined}
                    disabled={!allowed}
                    onClick={() => onDelete(entry)}
                  >
                    <Trash2 aria-hidden="true" className="size-4" />
                  </Button>
                </td>
              </tr>
            )
          })}
        </tbody>
      </table>
    </div>
  )
}
