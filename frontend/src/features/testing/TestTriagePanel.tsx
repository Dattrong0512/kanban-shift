import { AlertTriangle, Loader2, RotateCcw, Shuffle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card, CardTitle } from '../../shared/ui/Card'
import { Chip } from '../../shared/ui/Chip'
import { Disclosure } from '../../shared/ui/Disclosure'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { decideTests, setTestCause, workflowAction, type TestResult, type UserTestCause, type WorkflowReason } from '../workflow/workflowApi'
import { CAUSE_META } from './causeMeta'
import type { TestPanelProps } from './panelProps'
import { TestProtectionCard } from './TestProtectionCard'
import { CAUSE_OPTIONS, blockingFailures, flakyTests, sourceLabel, testActivity, type TestFailure } from './testTriageModel'

const SHOWN = 5

const TITLE: Partial<Record<WorkflowReason, string>> = {
  testOutdated: 'A test expects the old behavior',
  testCauseUnknown: 'It is not clear why the tests failed',
  testsFailed: 'The tests failed',
  testEnvironment: 'This computer is not ready for the tests',
  verificationError: 'A test command could not finish',
}

const HELP: Partial<Record<WorkflowReason, string>> = {
  testOutdated: 'Approve: the AI updates only the test. Fix code instead: the test is right and the AI changes the code.',
  testCauseUnknown: 'Choose what is wrong. If you know the cause, you can also set it for each test.',
  testsFailed: 'Automatic fixing is off for this project, so nothing starts by itself.',
}

function FailureItem({ failure, disabled, onChange }: { failure: TestFailure; disabled: boolean; onChange: ((cause: UserTestCause) => void) | null }) {
  const meta = CAUSE_META[failure.cause]
  const source = sourceLabel(failure.source)
  const known = CAUSE_OPTIONS.some((option) => option.value === failure.cause)

  return (
    <li className="flex min-w-0 flex-col gap-1.5 py-2.5">
      <p className="break-words text-ui font-medium text-foreground">{failure.title}</p>
      {failure.where && <p className="break-all font-mono text-code text-muted-foreground">{failure.where}</p>}
      {failure.detail && (
        <p className="line-clamp-4 whitespace-pre-line break-words text-ui text-muted-foreground">
          <InlineCodeText text={failure.detail} />
        </p>
      )}
      <div className="flex flex-wrap items-center gap-2">
        <Chip tone={meta.tone} icon={meta.icon}>
          {meta.label}
        </Chip>
        {source && <span className="text-meta text-muted-foreground">{source}</span>}
        {onChange && (
          <select
            aria-label={`Cause of ${failure.title}`}
            value={known ? failure.cause : 'unknown'}
            disabled={disabled}
            onChange={(e) => onChange(e.target.value as UserTestCause)}
            className="ml-auto h-8 rounded-input border border-input bg-card px-2 text-ui text-foreground disabled:cursor-not-allowed disabled:opacity-50"
          >
            {CAUSE_OPTIONS.map((option) => (
              <option key={option.value} value={option.value}>
                {option.label}
              </option>
            ))}
          </select>
        )}
      </div>
    </li>
  )
}

function FailureDecision({ ticketId, ticket, run }: Pick<TestPanelProps, 'ticketId' | 'ticket'> & { run: TestResult }) {
  const { workflow, busy, error } = ticket
  const reason = workflow?.reason

  if (!workflow || !reason) {
    return null
  }

  const failures = blockingFailures(run)
  const canDecide = workflow.allowedActions.includes('fixTests')
  const again = workflow.allowedActions.includes('runTests') ? 'runTests' : workflow.allowedActions.includes('retry') ? 'retry' : null
  const blocked = workflow.substate === 'blocked'
  const detail = workflow.detail ?? run.causeDetail
  const only = failures.length === 1 && failures[0]?.detail === detail
  const change = (failure: TestFailure) => (cause: UserTestCause) => void ticket.run(() => setTestCause(ticketId, run.id, failure.target, cause))
  const decide = (action: 'fixCode' | 'updateTest') => void ticket.run(() => decideTests(ticketId, action, run.id))
  const list = (items: TestFailure[]) => (
    <ul className="divide-y divide-border">
      {items.map((failure) => (
        <FailureItem key={failure.key} failure={failure} disabled={busy} onChange={canDecide ? change(failure) : null} />
      ))}
    </ul>
  )

  return (
    <Card as="section" aria-label="Failed tests" padding="md" className={blocked ? 'border-danger/40' : 'border-warning/45'}>
      <div className="flex min-w-0 flex-col gap-3">
        <div className="flex items-start gap-2">
          <AlertTriangle aria-hidden="true" className={`mt-0.5 size-4 shrink-0 ${blocked ? 'text-danger' : 'text-warning'}`} />
          <div className="flex min-w-0 flex-col gap-0.5">
            <CardTitle>{TITLE[reason]}</CardTitle>
            {detail && !only && (
              <p className="whitespace-pre-line break-words text-ui text-foreground">
                <InlineCodeText text={detail} />
              </p>
            )}
            {HELP[reason] && <p className="text-ui text-muted-foreground">{HELP[reason]}</p>}
          </div>
        </div>

        {failures.length > 0 && list(failures.slice(0, SHOWN))}
        {failures.length > SHOWN && <Disclosure title={`${failures.length - SHOWN} more failed tests`}>{list(failures.slice(SHOWN))}</Disclosure>}

        {error && (
          <p role="alert" className="text-ui text-danger">
            {error}
          </p>
        )}

        <div className="flex flex-wrap items-center gap-2">
          {canDecide && reason === 'testOutdated' && (
            <>
              <Button variant="primary" disabled={busy} onClick={() => decide('updateTest')}>
                Approve
              </Button>
              <Button variant="secondary" disabled={busy} onClick={() => decide('fixCode')}>
                Fix code instead
              </Button>
            </>
          )}
          {canDecide && (reason === 'testCauseUnknown' || reason === 'testsFailed') && (
            <>
              <Button variant="primary" disabled={busy} onClick={() => decide('fixCode')}>
                Fix with AI
              </Button>
              <Button variant="secondary" disabled={busy} onClick={() => decide('updateTest')}>
                Update test
              </Button>
            </>
          )}
          {again && (
            <Button variant={blocked ? 'primary' : 'secondary'} disabled={busy} onClick={() => void ticket.run(() => workflowAction(ticketId, again))}>
              <RotateCcw aria-hidden="true" className="size-4" /> Run again
            </Button>
          )}
        </div>
      </div>
    </Card>
  )
}

/** What stopped the tests and what the user can do about it. */
export function TestTriagePanel(props: TestPanelProps) {
  const { workflow } = props.ticket

  if (!workflow) {
    return null
  }

  const run = workflow.tests[0]
  const activity = testActivity(workflow)
  const flaky = flakyTests(run)
  const waits = workflow.column === 'testing' && (workflow.substate === 'awaitingUser' || workflow.substate === 'blocked')
  const showDecision = waits && run && workflow.reason !== null && TITLE[workflow.reason] !== undefined

  return (
    <>
      {activity && (
        <p role="status" className="flex items-center gap-2 rounded-card border border-border bg-card px-4 py-3 text-ui text-foreground">
          <Loader2 aria-hidden="true" className="size-4 shrink-0 animate-spin text-running motion-reduce:animate-none" />
          {activity.text}
        </p>
      )}
      <TestProtectionCard {...props} />
      {showDecision && <FailureDecision ticketId={props.ticketId} ticket={props.ticket} run={run} />}
      {flaky.length > 0 && (
        <section aria-label="Flaky tests" className="flex items-start gap-2 rounded-card border border-warning/45 bg-card px-4 py-3 text-ui">
          <Shuffle aria-hidden="true" className="mt-0.5 size-4 shrink-0 text-warning" />
          <div className="min-w-0">
            <p className="font-medium text-foreground">
              Warning: {flaky.length === 1 ? '1 flaky test' : `${flaky.length} flaky tests`} passed only after a retry
            </p>
            <p className="break-words text-muted-foreground">
              {flaky.slice(0, 3).map((test) => test.title).join(', ')}
              {flaky.length > 3 && ` and ${flaky.length - 3} more`}
            </p>
          </div>
        </section>
      )}
    </>
  )
}
