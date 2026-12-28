import { AlertTriangle, CheckCircle2, Clock, HelpCircle, Loader2, MinusCircle, Terminal, XCircle, type LucideIcon } from 'lucide-react'
import { AnsiText } from '../../shared/ui/AnsiText'
import { Button } from '../../shared/ui/Button'
import { Markdown } from '../../shared/ui/Markdown'
import { relativeTime } from '../board/cardMeta'
import { columnLabel, type ReviewResult, type StepRun, type TestResult } from './workflowApi'
import { FindingFollowups } from './FindingFollowups'
import { FindingsList } from './FindingsList'

export const REVIEW_EFFECTIVE: Record<ReviewResult['effective'], { icon: LucideIcon; label: string; tone: string }> = {
  passed: { icon: CheckCircle2, label: 'Passed', tone: 'text-success' },
  rejected: { icon: XCircle, label: 'Changes requested', tone: 'text-danger' },
  invalid: { icon: AlertTriangle, label: 'Invalid', tone: 'text-warning' },
  stale: { icon: MinusCircle, label: 'Stale', tone: 'text-muted-foreground' },
}

export const REVIEW_NEEDS_ANSWER = { icon: HelpCircle, label: 'Needs your answer', tone: 'text-warning' }

export const TEST_STATUS: Record<TestResult['status'], { icon: LucideIcon; label: string; tone: string }> = {
  running: { icon: Clock, label: 'Running', tone: 'text-running' },
  passed: { icon: CheckCircle2, label: 'Passed', tone: 'text-success' },
  failed: { icon: XCircle, label: 'Failed', tone: 'text-danger' },
  blocked: { icon: AlertTriangle, label: 'Blocked', tone: 'text-warning' },
  aborted: { icon: MinusCircle, label: 'Stopped', tone: 'text-muted-foreground' },
  stale: { icon: MinusCircle, label: 'Stale', tone: 'text-muted-foreground' },
}

const STEP_STATUS: Record<string, { dot: string; text: string }> = {
  running: { dot: 'bg-running', text: 'running' },
  succeeded: { dot: 'bg-success', text: 'finished' },
  rejected: { dot: 'bg-danger', text: 'requested changes' },
  failed: { dot: 'bg-danger', text: 'failed' },
  blocked: { dot: 'bg-warning', text: 'stopped' },
  interrupted: { dot: 'bg-warning', text: 'interrupted' },
  cancelled: { dot: 'bg-muted-foreground', text: 'stopped' },
  superseded: { dot: 'bg-muted-foreground', text: 'replaced' },
}

export function TestRunList({ tests }: { tests: TestResult[] }) {
  if (tests.length === 0) {
    return <p className="text-ui text-muted-foreground">No tests have run yet.</p>
  }

  return (
    <ol className="flex flex-col gap-2">
      {tests.map((t) => (
        <TestRunItem key={t.id} test={t} />
      ))}
    </ol>
  )
}

function TestRunItem({ test }: { test: TestResult }) {
  const s = TEST_STATUS[test.status]
  return (
    <li className="rounded-card border border-border bg-surface p-2.5 text-meta">
      <p className="flex items-center gap-2">
        <span className={`inline-flex items-center gap-1 font-semibold ${s.tone}`}>
          <s.icon aria-hidden="true" className="size-3.5" /> {s.label}
        </span>
        {test.detail && <span className="min-w-0 truncate text-muted-foreground">{test.detail}</span>}
        <span className="ml-auto shrink-0 font-mono text-code text-muted-foreground">rev {test.revision}</span>
      </p>
      {test.commands.length > 0 && (
        <ul className="mt-1.5 flex flex-col gap-1">
          {test.commands.map((c) => {
            const ok = c.exitCode === 0
            const result = c.timedOut ? 'timed out' : c.exitCode === null ? 'did not finish' : `exit ${c.exitCode}`
            return (
              <li key={c.name}>
                <details>
                  <summary className="flex cursor-pointer items-center gap-2">
                    {ok ? (
                      <CheckCircle2 aria-hidden="true" className="size-3.5 shrink-0 text-success" />
                    ) : (
                      <XCircle aria-hidden="true" className={`size-3.5 shrink-0 ${c.required ? 'text-danger' : 'text-muted-foreground'}`} />
                    )}
                    <span className="font-medium text-foreground">{c.name}</span>
                    <span className="text-muted-foreground">
                      {result}
                      {c.required ? '' : ' · optional'}
                    </span>
                    <span className="ml-auto shrink-0 font-mono text-code text-muted-foreground">{(c.durationMs / 1000).toFixed(1)} s</span>
                  </summary>
                  <p className="mt-1 truncate font-mono text-code text-muted-foreground">{c.command}</p>
                  <pre className="mt-1 max-h-64 overflow-auto whitespace-pre-wrap break-words rounded-card bg-muted p-2 font-mono text-code">
                    {c.output ? <AnsiText text={c.output} /> : '(no output)'}
                  </pre>
                </details>
              </li>
            )
          })}
        </ul>
      )}
    </li>
  )
}

interface ReviewListProps {
  ticketId: string
  reviews: ReviewResult[]
  steps: StepRun[]
  busy?: boolean
  onMark?: (reviewId: string, findingId: string, resolved: boolean) => void
  onOpenReviewInTerminal?: (review: ReviewResult, step: StepRun) => void
  emptyText?: string
}

export function ReviewRunList({
  ticketId,
  reviews,
  steps,
  busy = false,
  onMark = () => {},
  onOpenReviewInTerminal,
  emptyText = 'No review has run yet.',
}: ReviewListProps) {
  if (reviews.length === 0) {
    return <p className="text-ui text-muted-foreground">{emptyText}</p>
  }

  return (
    <ol className="flex flex-col gap-2">
      {reviews.map((r) => {
        const e = r.questions.length > 0 && !r.answers ? REVIEW_NEEDS_ANSWER : REVIEW_EFFECTIVE[r.effective]
        const step = steps.find((s) => s.id === r.stepRunId)
        return (
          <li key={r.id} className="rounded-card border border-border bg-surface p-2.5 text-meta">
            <p className="flex items-center gap-2">
              <span className="font-semibold text-foreground">{r.kind === 'plan' ? 'Plan check' : 'Code review'}</span>
              <span className={`inline-flex items-center gap-1 font-medium ${e.tone}`}>
                <e.icon aria-hidden="true" className="size-3.5" /> {e.label}
              </span>
              <span className="ml-auto font-mono text-code text-muted-foreground">rev {r.revision}</span>
            </p>
            {r.summary && <Markdown text={r.summary} className="mt-1.5 text-ui" />}
            {r.gateProblems.length > 0 && (
              <ul className="mt-1.5 list-disc pl-4 text-danger">
                {r.gateProblems.map((p) => (
                  <li key={p}>{p}</li>
                ))}
              </ul>
            )}
            <FindingsList ticketId={ticketId} review={r} busy={busy} onMark={(id, v) => onMark(r.id, id, v)} />
            <FindingFollowups
              followups={r.followups}
              threads={step?.openFindings ?? []}
              answers={r.answers}
            />
            {onOpenReviewInTerminal && step?.sessionId && (
              <div className="mt-2 flex flex-wrap items-center gap-2 border-t border-border pt-2">
                <Button
                  variant="secondary"
                  disabled={busy}
                  onClick={() => onOpenReviewInTerminal(r, step)}
                  className="h-7 px-2.5 text-meta"
                >
                  <Terminal aria-hidden="true" className="size-3.5" />
                  Open in terminal
                </Button>
                <span className="text-meta text-muted-foreground">Read-only · does not change the verdict</span>
              </div>
            )}
          </li>
        )
      })}
    </ol>
  )
}

function stepStatus(step: StepRun, reviews: readonly ReviewResult[]): { dot: string; text: string } {
  if (reviews.some((r) => r.stepRunId === step.id && r.questions.length > 0 && !r.answers)) {
    return { dot: 'bg-warning', text: 'needs your answer' }
  }

  if (step.step === 'testing' && step.status === 'rejected') {
    return STEP_STATUS.failed!
  }

  return STEP_STATUS[step.status] ?? { dot: 'bg-muted-foreground', text: step.status }
}

function durationLabel(ms: number): string {
  const seconds = Math.max(0, Math.round(ms / 1000))
  return seconds < 60 ? `${seconds} s` : `${Math.floor(seconds / 60)} min ${seconds % 60} s`
}

/** The latest run of each step, newest first. The status is part of the text; the dot only repeats it. */
export function StepTimeline({
  steps,
  reviews = [],
  onOpenStepInTerminal,
  openingStepId = null,
  stepError = null,
  showDiagnostics = false,
}: {
  steps: StepRun[]
  reviews?: readonly ReviewResult[]
  onOpenStepInTerminal?: (step: StepRun) => void | Promise<void>
  openingStepId?: string | null
  stepError?: { stepId: string; message: string } | null
  showDiagnostics?: boolean
}) {
  return (
    <ol className="flex flex-col">
      {steps.map((step, index) => {
        const status = stepStatus(step, reviews)
        const name = columnLabel(step.step)
        const at = step.endedAt ?? step.startedAt
        const isReviewStep = step.step === 'codeReview'
        const isOpening = openingStepId === step.id
        const errorForStep = stepError?.stepId === step.id ? stepError.message : null
        const isFilled = index === 0 || step.status === 'running'
        const failed = step.status === 'failed' || step.status === 'blocked' || (showDiagnostics && step.status === 'interrupted')
        return (
          <li key={step.id} className="group relative flex items-start gap-3 pb-3 last:pb-0">
            {index < steps.length - 1 && <span aria-hidden="true" className="absolute bottom-0 left-[4.5px] top-3 w-px bg-border" />}
            <span
              aria-hidden="true"
              className={`relative mt-1.5 size-2.5 shrink-0 rounded-full ${isFilled ? status.dot : 'border border-muted-foreground bg-card'}`}
            />
            <div className="min-w-0 flex-1">
              <p className="text-ui text-foreground">
                {name} {status.text}
              </p>
              <p className="text-meta text-muted-foreground">
                <time dateTime={new Date(at).toISOString()} title={new Date(at).toLocaleString('en')}>
                  {relativeTime(at)}
                </time>
                {step.endedAt !== null && ` · ${durationLabel(step.endedAt - step.startedAt)}`}
                {showDiagnostics && failed && ` · Attempt ${step.attempt}`}
              </p>
              {showDiagnostics && failed && step.outcomeCode && <p className="font-mono text-code text-muted-foreground">{step.outcomeCode}</p>}
              {failed && step.outcomeDetail && (
                <p
                  className={`text-meta text-muted-foreground ${showDiagnostics ? 'whitespace-pre-wrap [overflow-wrap:anywhere]' : 'truncate'}`}
                  title={showDiagnostics ? undefined : step.outcomeDetail}
                >
                  {step.outcomeDetail}
                </p>
              )}
              {errorForStep && (
                <p role="alert" className="flex items-center gap-1.5 text-meta text-danger">
                  <XCircle aria-hidden="true" className="size-3.5 shrink-0" />
                  <span>{errorForStep}</span>
                </p>
              )}
            </div>
            {onOpenStepInTerminal && step.sessionId && (
              <Button
                variant="icon"
                disabled={isOpening}
                aria-label={`Open ${name} in terminal`}
                title={isReviewStep ? 'Open in terminal (read-only, does not change the verdict)' : 'Open in terminal'}
                onClick={() => void onOpenStepInTerminal(step)}
                className={`size-7 shrink-0 focus-visible:opacity-100 group-hover:opacity-100 ${isOpening ? '' : 'opacity-0'}`}
              >
                {isOpening ? (
                  <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
                ) : (
                  <Terminal aria-hidden="true" className="size-4" />
                )}
              </Button>
            )}
          </li>
        )
      })}
    </ol>
  )
}
