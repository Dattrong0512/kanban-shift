import { AlertTriangle, AppWindow, Ban, CheckCircle2, CircleHelp, FileText, Loader2, PauseCircle, Send, XCircle } from 'lucide-react'
import { Button, Chip, Disclosure, type ChipTone } from '../../shared/ui'
import { qaFileUrl, type QaBug, type QaCriterion, type QaRun, type QaSeverity } from './browserQaApi'

import type { LaneResult } from './testLanes'

const PHASES: Record<string, string> = {
  installing: 'Installing the Playwright CLI',
  startingApp: 'Starting the apps',
  openingBrowser: 'Opening the browser',
  testing: 'Testing',
  finishing: 'Finishing',
}

const SEVERITIES: Record<QaSeverity, { label: string; tone: ChipTone }> = {
  critical: { label: 'Critical', tone: 'danger' },
  high: { label: 'High', tone: 'danger' },
  medium: { label: 'Medium', tone: 'warning' },
  low: { label: 'Low', tone: 'neutral' },
}

const SEVERITY_ORDER: QaSeverity[] = ['critical', 'high', 'medium', 'low']

const CRITERIA: Record<QaCriterion['result'], LaneResult> = {
  passed: { label: 'Worked', tone: 'success', icon: CheckCircle2 },
  failed: { label: 'Failed', tone: 'danger', icon: XCircle },
  notTested: { label: 'Not tested', tone: 'neutral', icon: CircleHelp },
}

/** "No bugs found" needs a run that finished, tested every criterion and left the code unchanged. */
export function qaResult(run: QaRun): LaneResult {
  if (run.status === 'running') {
    return { label: PHASES[run.phase] ?? 'Running', tone: 'running', icon: Loader2 }
  }

  if (run.bugs.length > 0) {
    return { label: run.bugs.length === 1 ? '1 bug found' : `${run.bugs.length} bugs found`, tone: 'danger', icon: XCircle }
  }

  if (run.status === 'cancelled') {
    return { label: 'Cancelled', tone: 'neutral', icon: Ban, inconclusive: true }
  }

  if (run.status === 'interrupted') {
    return { label: 'Interrupted', tone: 'warning', icon: PauseCircle, inconclusive: true }
  }

  if (run.status === 'failed') {
    return { label: 'Could not be checked', tone: 'warning', icon: AlertTriangle, inconclusive: true }
  }

  if (run.workspaceChanged) {
    return { label: 'Code changed during QA', tone: 'warning', icon: AlertTriangle, inconclusive: true }
  }

  return run.criteria.some((c) => c.result !== 'passed')
    ? { label: 'Partly tested', tone: 'warning', icon: CircleHelp, inconclusive: true }
    : { label: 'No bugs found', tone: 'success', icon: CheckCircle2 }
}

interface Props {
  run: QaRun
  /** The workflow accepts a change request now. */
  canSend: boolean
  sent: ReadonlySet<string>
  onSend: (bug: QaBug) => void
}

/** What the latest QA run found: bugs first, then each criterion, then the files. */
export function QaRunReport({ run, canSend, sent, onSend }: Props) {
  const bugs = [...run.bugs].sort((a, b) => SEVERITY_ORDER.indexOf(a.severity) - SEVERITY_ORDER.indexOf(b.severity) || a.number - b.number)
  const files = run.files.filter((f) => !f.deleted)
  const available = new Set(files.map((f) => f.id))

  return (
    <div className="flex flex-col gap-3">
      {run.status !== 'running' && run.detail && <p className="text-ui text-foreground">{run.detail}</p>}
      {run.workspaceChanged && (
        <p className="flex items-start gap-2 text-ui text-foreground">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <span>Files in the workspace changed during this run, so its result may not match the code.</span>
        </p>
      )}
      {(run.scope?.length ?? 0) > 0 && (
        <p className="text-meta text-muted-foreground">Tested: {run.scope!.map((s) => `${s.application} · ${s.account ?? 'Guest'}`).join(', ')}</p>
      )}
      {run.instructions && <p className="text-meta whitespace-pre-wrap text-muted-foreground">Your instructions: {run.instructions}</p>}
      {run.summary && <p className="text-ui whitespace-pre-wrap text-foreground">{run.summary}</p>}

      {bugs.length > 0 && (
        <ul aria-label="Bugs" className="flex flex-col gap-2">
          {bugs.map((bug) => (
            <li key={bug.id}>
              <Disclosure title={`${bug.number}. ${bug.title}`} summary={SEVERITIES[bug.severity].label} defaultOpen={bugs.length === 1}>
                <div className="flex flex-col gap-3 text-ui text-foreground">
                  <div className="flex flex-wrap gap-2">
                    <Chip tone={SEVERITIES[bug.severity].tone} icon={AlertTriangle}>
                      {SEVERITIES[bug.severity].label}
                    </Chip>
                    {bug.criterion && <Chip>{bug.criterion}</Chip>}
                    {bug.place && <Chip icon={AppWindow}>{bug.place}</Chip>}
                  </div>
                  <div>
                    <p className="font-semibold">Steps</p>
                    <ol className="list-decimal pl-5">
                      {bug.steps.map((step, index) => (
                        <li key={index}>{step}</li>
                      ))}
                    </ol>
                  </div>
                  <p>
                    <span className="font-semibold">Expected: </span>
                    {bug.expected}
                  </p>
                  <p>
                    <span className="font-semibold">Actual: </span>
                    {bug.actual}
                  </p>
                  {bug.screenshotId &&
                    (available.has(bug.screenshotId) ? (
                      <a href={qaFileUrl(bug.screenshotId)} target="_blank" rel="noreferrer" className="self-start">
                        <img
                          src={qaFileUrl(bug.screenshotId)}
                          alt={`Screenshot of bug ${bug.number}: ${bug.title}`}
                          loading="lazy"
                          className="max-h-72 rounded-card border border-border object-contain"
                        />
                      </a>
                    ) : (
                      <p className="text-muted-foreground">The screenshot was deleted.</p>
                    ))}
                  {run.status !== 'running' && (
                    <div className="flex flex-wrap items-center gap-2">
                      <Button variant="secondary" disabled={!canSend || sent.has(bug.id)} onClick={() => onSend(bug)}>
                        <Send aria-hidden="true" className="size-4" />
                        {sent.has(bug.id) ? 'Sent' : 'Send to agent'}
                      </Button>
                      {!canSend && !sent.has(bug.id) && <span className="text-meta text-muted-foreground">The ticket cannot take a change request right now.</span>}
                    </div>
                  )}
                </div>
              </Disclosure>
            </li>
          ))}
        </ul>
      )}

      {run.criteria.length > 0 && (
        <ul aria-label="Criteria tested by QA" className="flex flex-col gap-2">
          {run.criteria.map((criterion) => {
            const result = CRITERIA[criterion.result]
            return (
              <li key={criterion.key} className="flex flex-wrap items-start gap-2 text-ui text-foreground">
                <Chip tone={result.tone} icon={result.icon}>
                  {result.label}
                </Chip>
                <span className="min-w-0 flex-1">
                  <span className="font-semibold">{criterion.key}</span> {criterion.text}
                  {criterion.note && <span className="block text-muted-foreground">{criterion.note}</span>}
                </span>
              </li>
            )
          })}
        </ul>
      )}

      {files.length > 0 && (
        <Disclosure title="Evidence" summary={files.length === 1 ? '1 file' : `${files.length} files`}>
          <ul className="flex flex-col gap-1.5">
            {files.map((file) => (
              <li key={file.id}>
                <a href={qaFileUrl(file.id)} target="_blank" rel="noreferrer" className="inline-flex items-center gap-2 text-ui text-primary underline-offset-2 hover:underline">
                  <FileText aria-hidden="true" className="size-4 shrink-0" />
                  {file.label}
                </a>
              </li>
            ))}
          </ul>
        </Disclosure>
      )}
    </div>
  )
}
