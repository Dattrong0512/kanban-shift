import { AlertTriangle, CheckCircle2, Clock, HelpCircle, MinusCircle, XCircle, type LucideIcon } from 'lucide-react'
import { AnsiText } from '../../components/AnsiText'
import { Markdown } from '../../components/Markdown'
import { columnLabel, type ReviewResult, type StepRun, type TestResult, type Workflow } from '../../lib/workflow'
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

const STEP_STATUS: Record<string, { icon: LucideIcon; tone: string }> = {
  running: { icon: Clock, tone: 'text-running' },
  succeeded: { icon: CheckCircle2, tone: 'text-success' },
  rejected: { icon: XCircle, tone: 'text-danger' },
  failed: { icon: XCircle, tone: 'text-danger' },
  blocked: { icon: AlertTriangle, tone: 'text-danger' },
}

export function TestRunList({ tests }: { tests: TestResult[] }) {
  if (tests.length === 0) {
    return <p className="text-[13px] text-muted-foreground">No tests have run yet.</p>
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
    <li className="rounded-card border border-border bg-surface p-2.5 text-[12px]">
      <p className="flex items-center gap-2">
        <span className={`inline-flex items-center gap-1 font-semibold ${s.tone}`}>
          <s.icon aria-hidden="true" className="size-3.5" /> {s.label}
        </span>
        {test.detail && <span className="min-w-0 truncate text-muted-foreground">{test.detail}</span>}
        <span className="ml-auto shrink-0 font-mono text-[12.5px] text-muted-foreground">rev {test.revision}</span>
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
                    <span className="ml-auto shrink-0 font-mono text-[12.5px] text-muted-foreground">{(c.durationMs / 1000).toFixed(1)} s</span>
                  </summary>
                  <p className="mt-1 truncate font-mono text-[12.5px] text-muted-foreground">{c.command}</p>
                  <pre className="mt-1 max-h-64 overflow-auto whitespace-pre-wrap break-words rounded-card bg-muted p-2 font-mono text-[12.5px]">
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
  emptyText?: string
}

export function ReviewRunList({ ticketId, reviews, steps, busy = false, onMark = () => {}, emptyText = 'No review has run yet.' }: ReviewListProps) {
  if (reviews.length === 0) {
    return <p className="text-[13px] text-muted-foreground">{emptyText}</p>
  }

  return (
    <ol className="flex flex-col gap-2">
      {reviews.map((r) => {
        const e = r.questions.length > 0 && !r.answers ? REVIEW_NEEDS_ANSWER : REVIEW_EFFECTIVE[r.effective]
        return (
          <li key={r.id} className="rounded-card border border-border bg-surface p-2.5 text-[12px]">
            <p className="flex items-center gap-2">
              <span className="font-semibold text-foreground">{r.kind === 'plan' ? 'Plan review' : 'Code review'}</span>
              <span className={`inline-flex items-center gap-1 font-medium ${e.tone}`}>
                <e.icon aria-hidden="true" className="size-3.5" /> {e.label}
              </span>
              <span className="ml-auto font-mono text-[12.5px] text-muted-foreground">rev {r.revision}</span>
            </p>
            {r.summary && <Markdown text={r.summary} className="mt-1.5 text-[13px]" />}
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
              threads={steps.find((s) => s.id === r.stepRunId)?.openFindings ?? []}
              answers={r.answers}
            />
          </li>
        )
      })}
    </ol>
  )
}

export function StepHistoryList({ steps }: { steps: StepRun[] }) {
  if (steps.length === 0) {
    return <p className="text-[12px] text-muted-foreground">No step runs yet.</p>
  }

  return (
    <ol className="flex flex-col gap-1.5 text-[12px]">
      {steps.map((step) => {
        const s = STEP_STATUS[step.status] ?? { icon: MinusCircle, tone: 'text-muted-foreground' }
        const duration = step.endedAt && step.startedAt ? `${Math.max(0, (step.endedAt - step.startedAt) / 1000).toFixed(1)} s` : null
        return (
          <li key={step.id} className="flex items-start gap-2">
            <s.icon aria-hidden="true" className={`mt-0.5 size-3.5 shrink-0 ${s.tone}`} />
            <span className="w-24 shrink-0 font-medium text-foreground">
              {columnLabel(step.step)}
              {step.attempt > 1 ? ` #${step.attempt}` : ''}
            </span>
            <span className="w-20 shrink-0 text-muted-foreground">{step.status}</span>
            <span className="min-w-0 flex-1 truncate text-muted-foreground" title={step.outcomeDetail ?? undefined}>
              {step.outcomeDetail}
            </span>
            {duration && <span className="shrink-0 font-mono text-[12.5px] text-muted-foreground">{duration}</span>}
            <span className="shrink-0 font-mono text-[12.5px] text-muted-foreground">rev {step.revision}</span>
          </li>
        )
      })}
    </ol>
  )
}

interface Props {
  workflow: Workflow
  busy?: boolean
  onMark?: (reviewId: string, findingId: string, resolved: boolean) => void
}

/** Standalone workflow results sections (kept exported for direct consumers). */
export function WorkflowResults({ workflow, busy = false, onMark = () => {} }: Props) {
  return (
    <div className="flex flex-col gap-3">
      {workflow.tests.length > 0 && (
        <section aria-label="Test results" className="flex flex-col gap-2">
          <h3 className="text-[13px] font-semibold text-muted-foreground">Test results</h3>
          <TestRunList tests={workflow.tests} />
        </section>
      )}
      {workflow.reviews.length > 0 && (
        <section aria-label="Reviews" className="flex flex-col gap-2">
          <h3 className="text-[13px] font-semibold text-muted-foreground">Reviews</h3>
          <ReviewRunList ticketId={workflow.ticketId} reviews={workflow.reviews} steps={workflow.steps} busy={busy} onMark={onMark} />
        </section>
      )}
      {workflow.steps.length > 0 && (
        <section aria-label="Step history" className="flex flex-col gap-2">
          <h3 className="text-[13px] font-semibold text-muted-foreground">Step history</h3>
          <StepHistoryList steps={workflow.steps} />
        </section>
      )}
    </div>
  )
}
