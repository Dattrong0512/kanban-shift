import { useEffect, useMemo, useState } from 'react'
import { Info, Loader2, RotateCcw } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { Button, Disclosure, TabPanel, Tabs } from '../../shared/ui'
import { FormFeedback } from '../../shared/ui/FormFeedback'
import { relativeTime } from '../board/cardMeta'
import { TEST_STATUS, TestRunList } from '../workflow/WorkflowResults'
import { decideTests, workflowAction, type TestResult, type Workflow } from '../workflow/workflowApi'
import { ExportReport } from './ExportReport'
import type { TestPanelProps } from './panelProps'
import { TestCaseTable } from './TestCaseTable'
import { CASE_STATUS, runSummary, runTotals, type RunTotals } from './testFormat'
import { listTestCases, type TestCaseRow } from './testReportApi'

type View = 'all' | 'failed' | 'passed' | 'history'

const TABS_ID = 'test-report'
const NO_CASES: TestCaseRow[] = []

interface Props extends TestPanelProps {
  /** Optional externally selected run id (for example when picked from Run History). */
  selectedRunId?: string | null
  onSelectRunId?: (id: string | null) => void
  /** Omit redundant header chrome when embedded inside the Automated Tests check row. */
  embedded?: boolean
}

/** The latest test run with its cases, evidence and history. */
export function TestReport({ ticketId, ticket, selectedRunId, onSelectRunId, embedded = false }: Props) {
  const { workflow, loadError, busy, error, run: runAction } = ticket
  const [internalPickedRunId, setInternalPickedRunId] = useState<string | null>(null)
  const pickedRunId = selectedRunId !== undefined ? selectedRunId : internalPickedRunId
  const setPickedRunId = onSelectRunId ?? setInternalPickedRunId
  const tests = workflow?.tests ?? []

  if (loadError) {
    return (
      <p role="alert" className="text-ui text-danger">
        {loadError}
      </p>
    )
  }

  const shown = tests.find((t) => t.id === pickedRunId) ?? tests[0]

  if (!workflow || !shown) {
    return (
      <div className="flex flex-col gap-2">
        <p className="text-ui text-muted-foreground">No test run yet.</p>
        {embedded && workflow && !waitsForDecision(workflow) && <FormFeedback error={error} />}
      </div>
    )
  }

  const action = rerunAction(workflow)
  return (
    <section aria-label="Test report" className="@container flex flex-col gap-3">
      <RunReport
        // Another run starts with its own filter and its own open test.
        key={shown.id}
        ticketId={ticketId}
        run={shown}
        runs={tests}
        workflow={workflow}
        busy={busy}
        // The decision card above shows the error next to its own buttons.
        error={waitsForDecision(workflow) ? null : error}
        onPickRun={setPickedRunId}
        onRunAgain={
          action
            ? () => {
                setPickedRunId(null)
                void runAction(() => workflowAction(ticketId, action))
              }
            : null
        }
        onFix={
          shown === tests[0] && shown.status === 'failed' && workflow.allowedActions.includes('fixTests') && (workflow.reason === 'testCauseUnknown' || workflow.reason === 'testsFailed')
            ? () => void runAction(() => decideTests(ticketId, 'fixCode', shown.id))
            : null
        }
      />
    </section>
  )
}

/** The user has to decide first, in the card above the report. */
const waitsForDecision = (workflow: Workflow) =>
  workflow.allowedActions.includes('fixTests') || workflow.allowedActions.includes('approveTestChanges')

/** Null when the server would refuse to run the tests now. */
export function rerunAction(workflow: Workflow): 'runTests' | 'retry' | null {
  if (workflow.allowedActions.includes('runTests')) {
    return 'runTests'
  }

  return workflow.column === 'testing' && workflow.allowedActions.includes('retry') ? 'retry' : null
}

interface RunReportProps {
  ticketId: string
  run: TestResult
  runs: TestResult[]
  workflow: Workflow
  busy: boolean
  error: string | null
  onPickRun: (id: string | null) => void
  onRunAgain: (() => void) | null
  /** Null when the failed run is not waiting for the user. */
  onFix: (() => void) | null
}

function RunReport({ ticketId, run, runs, workflow, busy, error, onPickRun, onRunAgain, onFix }: RunReportProps) {
  const totals = useMemo(() => runTotals(run), [run])
  const { cases, loading, loadError } = useCases(ticketId, run, totals)
  const [view, setView] = useState<View>('all')
  // undefined: the user has not opened or closed a test yet, so the first failure is open.
  const [picked, setPicked] = useState<string | null | undefined>(undefined)
  const firstFailure = cases.find((c) => c.status === 'failed')?.id ?? null
  const openId = picked === undefined ? firstFailure : picked
  const visible = useMemo(() => (view === 'failed' || view === 'passed' ? cases.filter((c) => c.status === view) : cases), [cases, view])
  const status = TEST_STATUS[run.status]
  const isLatest = run.id === runs[0]?.id

  return (
    <>
      <header className="flex flex-col gap-2">
        <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
          <h3 className="text-title font-semibold text-foreground">{runSummary(run, totals)}</h3>
          <span role="status" className="inline-flex items-center gap-1 text-ui font-medium text-foreground">
            {run.status === 'running' ? (
              <Loader2 aria-hidden="true" className="size-4 animate-spin text-running motion-reduce:animate-none" />
            ) : (
              <status.icon aria-hidden="true" className={`size-4 ${status.tone}`} />
            )}
            {status.label}
            {run.status === 'passed' && totals.flaky > 0 ? ` with ${totals.flaky} flaky` : ''}
          </span>
        </div>
        {!isLatest && (
          <p className="flex flex-wrap items-center gap-2 text-ui text-muted-foreground">
            This is an older run.
            <Button variant="ghost" onClick={() => onPickRun(null)}>
              Show the latest run
            </Button>
          </p>
        )}
        {totals.total > 0 && <Totals totals={totals} />}
        {run.detail && run.status !== 'passed' && <p className="break-words text-ui text-muted-foreground">{run.detail}</p>}
        <div className="flex flex-wrap items-start gap-2">
          <Button onClick={() => onRunAgain?.()} disabled={!onRunAgain || busy} title={onRunAgain ? undefined : 'Tests cannot run in this step.'}>
            <RotateCcw aria-hidden="true" className="size-4" />
            Run again
          </Button>
          <ExportReport ticketId={ticketId} />
        </div>
        <FormFeedback error={error} />
      </header>

      {totals.notes.length > 0 && (
        <ul aria-label="Notes" className="flex flex-col gap-1">
          {totals.notes.map((note) => (
            <li key={note} className="flex items-start gap-1.5 text-ui text-muted-foreground">
              <Info aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
              <span className="min-w-0 break-words">{note}</span>
            </li>
          ))}
        </ul>
      )}

      <Tabs<View>
        label="Filter tests"
        idPrefix={TABS_ID}
        value={view}
        onChange={setView}
        items={[
          { id: 'all', label: 'All', badge: totals.total },
          { id: 'failed', label: 'Failed', badge: totals.failed },
          { id: 'passed', label: 'Passed', badge: totals.passed },
          { id: 'history', label: 'History' },
        ]}
      />
      <TabPanel idPrefix={TABS_ID} tabId={view} active>
        {view === 'history' ? (
          <History runs={runs} shownId={run.id} onPick={onPickRun} />
        ) : loadError ? (
          <p role="alert" className="text-ui text-danger">
            {loadError}
          </p>
        ) : loading ? (
          <p role="status" className="flex items-center gap-1.5 text-ui text-muted-foreground">
            <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" />
            Loading tests…
          </p>
        ) : visible.length > 0 ? (
          <TestCaseTable
            key={view}
            ticketId={ticketId}
            cases={visible}
            openId={openId}
            onOpenChange={setPicked}
            acceptanceCriteria={workflow.acceptanceCriteria}
            onRunAgain={onRunAgain}
            onFix={onFix}
            busy={busy}
          />
        ) : (
          <p className="text-ui text-muted-foreground">{emptyText(run, totals, view)}</p>
        )}
      </TabPanel>

      {run.commands.length > 0 && (
        <Disclosure title="Commands and log" summary={`${run.commands.length}`} defaultOpen={totals.total === 0}>
          <TestRunList tests={[run]} />
        </Disclosure>
      )}
    </>
  )
}

function emptyText(run: TestResult, totals: RunTotals, view: View): string {
  if (run.status === 'running') {
    return 'The tests are running. Results show up when they finish.'
  }

  if (totals.total === 0) {
    return 'This run has no single tests. For runners other than Playwright and dotnet test, set a report file on the command in Settings.'
  }

  return view === 'failed' ? 'No failed tests.' : 'No passed tests.'
}

/** The payload already has every test of a small latest run. Everything else is loaded when the run is shown. */
function useCases(ticketId: string, run: TestResult, totals: RunTotals): { cases: TestCaseRow[]; loading: boolean; loadError: string | null } {
  const inPayload = run.cases ?? NO_CASES
  const isComplete = inPayload.length >= totals.stored
  const [loaded, setLoaded] = useState<TestCaseRow[] | null>(null)
  const [loadError, setLoadError] = useState<string | null>(null)

  useEffect(() => {
    if (isComplete) {
      return
    }

    const abort = new AbortController()
    listTestCases(ticketId, run.id, abort.signal)
      .then((rows) => {
        setLoaded(rows)
        setLoadError(null)
      })
      .catch((e: unknown) => {
        if (!abort.signal.aborted) {
          setLoadError(apiErrorMessage(e, 'Could not load the tests.'))
        }
      })
    return () => abort.abort()
  }, [ticketId, run.id, isComplete])

  // The first tests of the payload are the most important ones, so they show while the rest loads.
  const cases = isComplete ? inPayload : (loaded ?? inPayload)
  return { cases, loading: !isComplete && loaded === null && inPayload.length === 0, loadError }
}

function Totals({ totals }: { totals: RunTotals }) {
  return (
    <dl aria-label="Totals" className="grid grid-cols-2 gap-2 @[480px]:grid-cols-4">
      {(['passed', 'failed', 'flaky', 'skipped'] as const).map((key) => {
        const { icon: Icon, label, tone } = CASE_STATUS[key]
        return (
          <div key={key} className="flex items-center gap-2 rounded-card border border-border bg-surface px-3 py-2">
            <Icon aria-hidden="true" className={`size-4 shrink-0 ${totals[key] > 0 ? tone : 'text-muted-foreground'}`} />
            <dt className="text-ui text-muted-foreground">{label}</dt>
            <dd className="ml-auto text-ui font-semibold text-foreground">{totals[key]}</dd>
          </div>
        )
      })}
    </dl>
  )
}

function History({ runs, shownId, onPick }: { runs: TestResult[]; shownId: string; onPick: (id: string) => void }) {
  return (
    <div className="flex flex-col gap-2">
      <ol aria-label="Test runs" className="flex flex-col gap-2">
        {runs.map((run) => {
          const status = TEST_STATUS[run.status]
          const totals = runTotals(run)
          const isShown = run.id === shownId
          return (
            <li key={run.id}>
              <button
                type="button"
                aria-current={isShown ? 'true' : undefined}
                onClick={() => onPick(run.id)}
                className={`flex w-full cursor-pointer flex-wrap items-center gap-x-3 gap-y-1 rounded-card border px-3 py-2 text-left text-ui hover:bg-muted/60 ${isShown ? 'border-primary' : 'border-border'}`}
              >
                <span className="inline-flex items-center gap-1 font-medium text-foreground">
                  <status.icon aria-hidden="true" className={`size-4 ${status.tone}`} />
                  {status.label}
                </span>
                <span className="text-foreground">{runSummary(run, totals)}</span>
                {totals.total > 0 && (
                  <span className="text-meta text-muted-foreground">
                    {totals.failed} failed, {totals.flaky} flaky
                  </span>
                )}
                <span className="ml-auto text-meta text-muted-foreground">{relativeTime(run.startedAt)}</span>
              </button>
            </li>
          )
        })}
      </ol>
      <p className="text-meta text-muted-foreground">The last 5 runs. Open a test to see how it did in the last 10.</p>
    </div>
  )
}
