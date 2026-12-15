import { useState } from 'react'
import { AlertOctagon, AlertTriangle, FileCode2, HelpCircle, Info, Loader2, MessageSquareWarning, type LucideIcon } from 'lucide-react'
import { Markdown } from '../../components/Markdown'
import { ApiError } from '../../lib/api'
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
  const [error, setError] = useState<string | null>(null)

  const toggleFile = (f: ReviewFinding) => {
    if (open === f.id) {
      setOpen(null)
      return
    }

    setOpen(f.id)
    setDiff(null)
    setError(null)
    workspaceDiff(ticketId, f.file!)
      .then(setDiff)
      .catch((e: unknown) => setError(e instanceof ApiError ? e.message : 'Could not load the diff.'))
  }

  const resolvedCount = review.findings.filter((f) => review.resolved.includes(f.id)).length

  if (review.findings.length === 0) {
    return null
  }

  return (
    <div className="mt-1">
      <p className="text-muted-foreground">
        {review.findings.length} findings · {resolvedCount} marked resolved <span className="text-[11px]">(tracking only, does not change the review)</span>
      </p>
      <ul className="mt-1 flex flex-col gap-1.5">
        {review.findings.map((f) => {
          const s = SEVERITY[f.severity] ?? SEVERITY.nit
          const resolved = review.resolved.includes(f.id)
          return (
            <li key={f.id} className={`rounded-badge border border-border p-1.5 ${resolved ? 'opacity-70' : ''}`}>
              <div className="flex items-start gap-2">
                <input
                  type="checkbox"
                  checked={resolved}
                  disabled={busy}
                  onChange={(e) => onMark(f.id, e.target.checked)}
                  aria-label={`Mark ${f.id} resolved`}
                  className="mt-0.5"
                />
                <div className="min-w-0 flex-1">
                  <p className="flex flex-wrap items-center gap-x-2">
                    <span className={`inline-flex items-center gap-1 font-semibold ${s.tone}`}>
                      <s.icon aria-hidden="true" className="size-3.5" /> {f.severity}
                    </span>
                    <span className={resolved ? 'line-through' : ''}>{f.title}</span>
                    <span className="font-mono text-muted-foreground">{f.id}</span>
                  </p>
                  {f.file && (
                    <button
                      type="button"
                      aria-expanded={open === f.id}
                      onClick={() => toggleFile(f)}
                      className="mt-0.5 inline-flex items-center gap-1 font-mono text-link underline"
                    >
                      <FileCode2 aria-hidden="true" className="size-3.5" />
                      {f.file}
                      {f.line ? `:${f.line}` : ''}
                    </button>
                  )}
                  {f.detail && <Markdown text={f.detail} className="mt-0.5 text-muted-foreground" />}
                </div>
              </div>
              {open === f.id && (
                <div className="mt-1.5 max-h-80 overflow-auto rounded-badge border border-border">
                  {error ? (
                    <p role="alert" className="p-2 text-danger">
                      {error}
                    </p>
                  ) : diff ? (
                    <DiffView diff={diff} highlightLine={f.line ?? undefined} />
                  ) : (
                    <p className="flex items-center gap-1 p-2 text-muted-foreground">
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
