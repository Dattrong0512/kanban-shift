import { useState } from 'react'
import { AlertOctagon, AlertTriangle, FileCode2, HelpCircle, Info, Loader2, MessageSquareWarning, type LucideIcon } from 'lucide-react'
import { Markdown } from '../../components/Markdown'
import { apiErrorMessage } from '../../lib/api'
import type { FileDiff } from '../../lib/git'
import { workspaceDiff, type ReviewFinding, type ReviewResult } from '../../lib/workflow'
import { DiffView } from '../git/DiffView'

const SEVERITY: Record<ReviewFinding['severity'], { icon: LucideIcon; tone: string }> = {
  blocker: { icon: AlertOctagon, tone: 'text-danger' },
  major: { icon: AlertTriangle, tone: 'text-danger' },
  minor: { icon: MessageSquareWarning, tone: 'text-warning' },
  nit: { icon: Info, tone: 'text-muted-foreground' },
  question: { icon: HelpCircle, tone: 'text-warning' },
}

interface Props {
  ticketId: string
  review: ReviewResult
  busy: boolean
  onMark: (findingId: string, resolved: boolean) => void
}

/** D11 findings: severity as icon + text, file/line opens the file's diff in the ticket workspace, "resolved" is tracking only. */
export function FindingsList({ ticketId, review, busy, onMark }: Props) {
  const [open, setOpen] = useState<string | null>(null)
  const [diff, setDiff] = useState<FileDiff | null>(null)
  const [loadingAnyway, setLoadingAnyway] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const toggleFile = (f: ReviewFinding) => {
    if (open === f.id) {
      setOpen(null)
      return
    }

    setOpen(f.id)
    setDiff(null)
    setLoadingAnyway(false)
    setError(null)
    workspaceDiff(ticketId, f.file!)
      .then(setDiff)
      .catch((e: unknown) => setError(apiErrorMessage(e, 'Could not load the diff.')))
  }

  const loadFindingDiffAnyway = (file: string) => {
    setLoadingAnyway(true)
    setError(null)
    workspaceDiff(ticketId, file, { force: true })
      .then((d) => {
        setDiff(d)
        setLoadingAnyway(false)
      })
      .catch((e: unknown) => {
        setError(apiErrorMessage(e, 'Could not load the diff.'))
        setLoadingAnyway(false)
      })
  }

  const resolvedCount = review.findings.filter((f) => review.resolved.includes(f.id)).length

  if (review.findings.length === 0) {
    return null
  }

  return (
    <div className="mt-2">
      <p className="text-[12px] text-muted-foreground">
        {review.findings.length} {review.findings.length === 1 ? 'finding' : 'findings'} · {resolvedCount} marked resolved (tracking only)
      </p>
      <ul className="mt-1.5 flex flex-col gap-2">
        {review.findings.map((f) => {
          const s = SEVERITY[f.severity] ?? SEVERITY.nit
          const resolved = review.resolved.includes(f.id)
          return (
            <li key={f.id} className={`rounded-card border border-border bg-surface p-2.5 text-[13px] ${resolved ? 'opacity-70' : ''}`}>
              <div className="flex items-start gap-2">
                <input
                  type="checkbox"
                  checked={resolved}
                  disabled={busy}
                  onChange={(e) => onMark(f.id, e.target.checked)}
                  aria-label={`Mark ${f.id} resolved`}
                  className="mt-1"
                />
                <div className="min-w-0 flex-1">
                  <p className="flex flex-wrap items-center gap-x-2 gap-y-0.5">
                    <span className={`inline-flex items-center gap-1 text-[12px] font-semibold ${s.tone}`}>
                      <s.icon aria-hidden="true" className="size-3.5" /> {f.severity}
                    </span>
                    <span className={`font-medium text-foreground ${resolved ? 'line-through' : ''}`}>{f.title}</span>
                    <span className="font-mono text-[12.5px] text-muted-foreground">{f.id}</span>
                  </p>
                  {f.file && (
                    <button
                      type="button"
                      aria-expanded={open === f.id}
                      onClick={() => toggleFile(f)}
                      className="mt-1 inline-flex cursor-pointer items-center gap-1 font-mono text-[12.5px] text-link underline"
                    >
                      <FileCode2 aria-hidden="true" className="size-3.5" />
                      {f.file}
                      {f.line ? `:${f.line}` : ''}
                    </button>
                  )}
                  {f.detail && <Markdown text={f.detail} className="mt-1 text-[13px] text-muted-foreground" />}
                </div>
              </div>
              {open === f.id && (
                <div className="mt-2 flex max-h-80 flex-col overflow-hidden rounded-card border border-border bg-card">
                  {error ? (
                    <p role="alert" className="p-2.5 text-[12px] text-danger">
                      {error}
                    </p>
                  ) : diff ? (
                    <DiffView
                      diff={diff}
                      highlightLine={f.line ?? undefined}
                      onLoadAnyway={f.file ? () => loadFindingDiffAnyway(f.file!) : undefined}
                      loadingAnyway={loadingAnyway}
                    />
                  ) : (
                    <p className="flex items-center gap-1.5 p-2.5 text-[12px] text-muted-foreground">
                      <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> Loading diff…
                    </p>
                  )}
                </div>
              )}
            </li>
          )
        })}
      </ul>
    </div>
  )
}
