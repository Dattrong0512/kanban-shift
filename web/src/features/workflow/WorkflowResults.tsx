import { AlertTriangle, CheckCircle2, Clock, MinusCircle, XCircle, type LucideIcon } from 'lucide-react'
import { columnLabel, type ReviewResult, type StepRun, type Workflow } from '../../lib/workflow'

const EFFECTIVE: Record<ReviewResult['effective'], { icon: LucideIcon; label: string; tone: string }> = {
  passed: { icon: CheckCircle2, label: 'Passed', tone: 'text-success' },
  rejected: { icon: XCircle, label: 'Changes requested', tone: 'text-danger' },
  invalid: { icon: AlertTriangle, label: 'Invalid', tone: 'text-warning' },
  stale: { icon: MinusCircle, label: 'Stale', tone: 'text-muted-foreground' },
}

const STEP_STATUS: Record<string, { icon: LucideIcon; tone: string }> = {
  running: { icon: Clock, tone: 'text-running' },
  succeeded: { icon: CheckCircle2, tone: 'text-success' },
  rejected: { icon: XCircle, tone: 'text-danger' },
  failed: { icon: XCircle, tone: 'text-danger' },
  blocked: { icon: AlertTriangle, tone: 'text-danger' },
}

/** Plan, AC, review results and the step history of the ticket. Agent text is shown as plain text. */
export function WorkflowResults({ workflow }: { workflow: Workflow }) {
  const ac = workflow.acceptanceCriteria

  return (
    <>
      {ac && ac.status === 'confirmed' && (
        <section aria-label="Acceptance criteria" className="border-b border-border p-3">
          <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">
            Acceptance criteria · {ac.source === 'jira' ? 'from Jira' : 'KanbanShift-defined'}
          </h3>
          <ul className="flex flex-col gap-1 text-[13px]">
            {ac.items.map((a) => (
              <li key={a.key} className="flex gap-2">
                <span className="w-11 shrink-0 font-mono text-[12px] text-muted-foreground">{a.key}</span>
                <span>{a.text}</span>
              </li>
            ))}
          </ul>
        </section>
      )}

      {workflow.plan && (
        <section aria-label="Plan" className="border-b border-border p-3">
          <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">
            Plan v{workflow.plan.version} · {workflow.plan.status === 'approved' ? 'approved' : 'draft'}
          </h3>
          <pre className="whitespace-pre-wrap break-words font-sans text-[13px]">{workflow.plan.markdown}</pre>
          {workflow.plan.acMapping.length > 0 && (
            <ul className="mt-2 flex flex-col gap-1 text-[12px]">
              {workflow.plan.acMapping.map((m) => (
                <li key={m.criterionId} className="flex gap-2">
                  <span className="w-11 shrink-0 font-mono text-muted-foreground">{m.criterionId}</span>
                  <span>{m.approach}</span>
                </li>
              ))}
            </ul>
          )}
        </section>
      )}

      {workflow.reviews.length > 0 && (
        <section aria-label="Reviews" className="border-b border-border p-3">
          <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Reviews</h3>
          <ol className="flex flex-col gap-2">
            {workflow.reviews.map((r) => {
              const e = EFFECTIVE[r.effective]
              return (
                <li key={r.id} className="rounded-card border border-border p-2 text-[12px]">
                  <p className="flex items-center gap-2">
                    <span className="font-semibold">{r.kind === 'plan' ? 'Plan review' : 'Code review'}</span>
                    <span className={`inline-flex items-center gap-1 ${e.tone}`}>
                      <e.icon aria-hidden="true" className="size-3.5" /> {e.label}
                    </span>
                    <span className="ml-auto font-mono text-muted-foreground">rev {r.revision}</span>
                  </p>
                  {r.summary && <p className="mt-1 whitespace-pre-wrap break-words">{r.summary}</p>}
                  {r.gateProblems.length > 0 && (
                    <ul className="mt-1 list-disc pl-4 text-danger">
                      {r.gateProblems.map((p) => (
                        <li key={p}>{p}</li>
                      ))}
                    </ul>
                  )}
                  {r.findings.length > 0 && (
                    <ul className="mt-1 flex flex-col gap-0.5">
                      {r.findings.map((f) => (
                        <li key={f.id}>
                          <span className={`font-mono ${f.severity === 'blocker' || f.severity === 'major' ? 'text-danger' : 'text-muted-foreground'}`}>
                            [{f.severity}]
                          </span>{' '}
                          {f.title}
                          {f.file && (
                            <span className="font-mono text-muted-foreground">
                              {' '}
                              ({f.file}
                              {f.line ? `:${f.line}` : ''})
                            </span>
                          )}
                        </li>
                      ))}
                    </ul>
                  )}
                </li>
              )
            })}
          </ol>
        </section>
      )}

      {workflow.steps.length > 0 && (
        <section aria-label="Step history" className="p-3">
          <h3 className="mb-2 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Step history</h3>
          <ol className="flex flex-col gap-1 text-[12px]">
            {workflow.steps.map((s) => (
              <StepRow key={s.id} step={s} />
            ))}
          </ol>
        </section>
      )}
    </>
  )
}

function StepRow({ step }: { step: StepRun }) {
  const s = STEP_STATUS[step.status] ?? { icon: MinusCircle, tone: 'text-muted-foreground' }
  return (
    <li className="flex items-start gap-2">
      <s.icon aria-hidden="true" className={`mt-0.5 size-3.5 shrink-0 ${s.tone}`} />
      <span className="w-24 shrink-0">
        {columnLabel(step.step)}
        {step.attempt > 1 ? ` #${step.attempt}` : ''}
      </span>
      <span className="w-20 shrink-0 text-muted-foreground">{step.status}</span>
      <span className="min-w-0 flex-1 truncate text-muted-foreground" title={step.outcomeDetail ?? undefined}>
        {step.outcomeDetail}
      </span>
      <span className="shrink-0 font-mono text-muted-foreground">rev {step.revision}</span>
    </li>
  )
}
