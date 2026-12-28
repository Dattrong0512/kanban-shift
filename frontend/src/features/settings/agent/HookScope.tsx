import { AGENT_WORKFLOW_STEP_OPTIONS, type AutomationRule } from './automationApi'

interface Props {
  rule: AutomationRule
  change: (patch: Partial<AutomationRule>) => void
}

export function HookScope({ rule, change }: Props) {
  const all = rule.step === '*'
  const selected = all ? [] : rule.step.split(',')
  const worker = rule.event === 'BeforeWorkerWorktree' || rule.event === 'BeforeWorkerSession'
  const toggle = (step: string) => {
    const next = selected.includes(step) ? selected.filter((s) => s !== step) : [...selected, step]
    const steps = next.length ? next : ['*']
    change({ steps, step: steps.join(',') })
  }
  return (
    <fieldset className="flex min-w-0 flex-wrap items-center gap-1.5 rounded-control bg-surface p-3 text-meta">
      <legend className="font-medium">Run for all providers</legend>
      {worker ? (
        <p>{rule.event === 'BeforeWorkerSession' ? 'Before each implementation worker session, including resumed attempts.' : 'Once when each implementation worker worktree is created.'}</p>
      ) : (
        <>
          <button type="button" aria-pressed={all} className="rounded-control px-2 py-1 hover:bg-muted aria-pressed:bg-primary/15 aria-pressed:text-brand-text"
            onClick={() => change({ step: '*', steps: ['*'] })}>All</button>
          {AGENT_WORKFLOW_STEP_OPTIONS.map(({ value, label }) => (
            <button key={value} type="button" aria-pressed={selected.includes(value)}
              className="rounded-control border border-border px-2 py-1 hover:bg-muted aria-pressed:bg-primary/15 aria-pressed:text-brand-text"
              onClick={() => toggle(value)}>{label}</button>
          ))}
        </>
      )}
      <p className="w-full text-muted-foreground">
        {rule.global ? 'All projects' : 'This project'} · {rule.event.replace(/([a-z])([A-Z])/g, '$1 $2').toLowerCase()} · {rule.timeout}s · {rule.blocking ? 'Block on failure' : 'Continue on failure'}
      </p>
    </fieldset>
  )
}
