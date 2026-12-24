import type { CauseSource, TestCause, TestResult, UserTestCause, Workflow } from '../workflow/workflowApi'

/** One thing that failed: a single test, or a command that left no single tests. */
export interface TestFailure {
  key: string
  title: string
  where: string | null
  cause: TestCause
  detail: string | null
  source: CauseSource | null
  target: { caseId: string } | { commandName: string }
}

export const CAUSE_OPTIONS: { value: UserTestCause; label: string }[] = [
  { value: 'codeBug', label: 'Code bug' },
  { value: 'regression', label: 'Regression' },
  { value: 'testOutdated', label: 'Test outdated' },
  { value: 'environment', label: 'Environment' },
  { value: 'unknown', label: 'Unclear' },
]

const SOURCE_LABEL: Record<CauseSource, string> = {
  rule: 'found by KanbanShift',
  agent: 'found by AI',
  user: 'set by you',
}

export const sourceLabel = (source: CauseSource | null) => (source ? SOURCE_LABEL[source] : null)

/** The failures that stopped the workflow. Commands that are not required never stop it. */
export function blockingFailures(run: TestResult): TestFailure[] {
  const failed = run.commands.filter((command) => command.required && command.exitCode !== 0)
  return failed.flatMap((command): TestFailure[] => {
    const cases = (run.cases ?? []).filter((test) => test.commandName === command.name && test.status === 'failed')

    if (cases.length === 0) {
      return [
        {
          key: `command:${command.name}`,
          title: command.name,
          where: command.command,
          cause: command.cause ?? 'unknown',
          detail: command.causeDetail ?? null,
          source: command.causeSource ?? null,
          target: { commandName: command.name },
        },
      ]
    }

    return cases.map((test) => ({
      key: test.id,
      title: test.title,
      where: test.file ? `${test.file}${test.line ? `:${test.line}` : ''}` : test.suite,
      cause: test.cause ?? 'unknown',
      detail: test.causeDetail ?? test.error,
      source: test.causeSource ?? null,
      target: { caseId: test.id },
    }))
  })
}

export const flakyTests = (run: TestResult | undefined) => (run?.cases ?? []).filter((test) => test.status === 'flaky')

export interface TestActivity {
  kind: 'triage' | 'fix' | 'updateTest'
  text: string
}

/** What the AI does about the latest failed run right now, or null. */
export function testActivity(workflow: Workflow): TestActivity | null {
  const run = workflow.tests[0]
  const step = workflow.steps.find((s) => s.step === workflow.column && s.status === 'running')

  // The run must be the reason for the step, and not a run that failed long before it.
  if (run?.status !== 'failed' || run.endedAt === null || workflow.substate !== 'running' || !step) {
    return null
  }

  if (workflow.column === 'testing' && run.endedAt >= step.startedAt) {
    return { kind: 'triage', text: 'Finding out why the tests failed' }
  }

  if (workflow.column !== 'implement' || step.startedAt < run.endedAt) {
    return null
  }

  const failures = blockingFailures(run)
  const decided = failures.some((f) => f.source === 'user')

  if (decided && failures.some((f) => f.source === 'user' && f.cause === 'testOutdated')) {
    return { kind: 'updateTest', text: 'AI is updating the test' }
  }

  // A round that the user asked for does not count towards the limit.
  const { testingUsed, limits } = workflow.budget
  return { kind: 'fix', text: decided || testingUsed === 0 ? 'Fixing with AI' : `Fixing with AI (${testingUsed}/${limits.testing})` }
}
