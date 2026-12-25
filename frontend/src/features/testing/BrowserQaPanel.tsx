import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Bug, Play, Settings2, Square } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import { Button, Card, CardHeader, CardTitle, Chip, Field, FIELD_INPUT_CLASS } from '../../shared/ui'
import { AgentActivityLog } from '../agents/AgentActivityLog'
import { useAgentActivity } from '../agents/agentActivity'
import { providerLabel } from '../board/cardMeta'
import type { ProviderKind } from '../providers/providerApi'
import { workflowAction } from '../workflow/workflowApi'
import { bugReport, cancelQa, getQa, runQa, type BrowserQa, type QaBug, type QaRun } from './browserQaApi'
import type { TestPanelProps } from './panelProps'
import { QaRunReport, qaResult } from './QaRunReport'
import { countCombinations, loadTicks, saveTicks, selectionOf, type QaTicks } from './qaSelection'
import { QaTargetPicker } from './QaTargetPicker'

const EVENTS = ['BrowserQaChanged'] as const

interface Props extends TestPanelProps {
  realtime: Realtime | null
  /** Counterexamples of formal verification that the agent tries in the app. */
  solverCases?: number
  /** Gets every new state of the latest run. */
  onRun?: (run: QaRun | null) => void
  /** Opens Browser QA in the project settings. */
  onOpenSettings?: () => void
}

/** Exploratory browser QA that the user starts by hand. It never blocks Done. */
export function BrowserQaPanel({ projectId, ticketId, ticket, realtime, solverCases = 0, onRun, onOpenSettings }: Props) {
  const [qa, setQa] = useState<BrowserQa | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [chosen, setChosen] = useState<QaTicks | null>(null)
  const [instructions, setInstructions] = useState('')
  const [agent, setAgent] = useState<ProviderKind | null>(null)
  const [sent, setSent] = useState<ReadonlySet<string>>(new Set())
  const [sendFailed, setSendFailed] = useState(false)
  const requestRef = useRef(0)

  const load = useCallback(() => {
    const request = ++requestRef.current
    return getQa(ticketId)
      .then((next) => {
        if (request === requestRef.current) {
          setQa(next)
        }
      })
      .catch((e: unknown) => {
        if (request === requestRef.current) {
          setError(apiErrorMessage(e, 'Could not load browser QA.'))
        }
      })
  }, [ticketId])

  useEffect(() => {
    void load()
  }, [load])

  useEffect(() => {
    onRun?.(qa?.run ?? null)
  }, [qa, onRun])

  const onEvent = useCallback(
    (events?: EventEnvelope[]) => {
      if (!events || events.some((e) => e.ticketId === ticketId)) {
        void load()
      }
    },
    [load, ticketId],
  )
  useRealtimeEvents(realtime, EVENTS, projectId, onEvent)

  const act = async (action: () => Promise<BrowserQa>, fallback: string) => {
    setBusy(true)
    setError(null)

    try {
      const next = await action()
      requestRef.current += 1
      setQa(next)
    } catch (e) {
      setError(apiErrorMessage(e, fallback))
    } finally {
      setBusy(false)
    }
  }

  const send = async (bug: QaBug) => {
    const ok = await ticket.run(() => workflowAction(ticketId, 'changeCode', bugReport(bug)))
    setSendFailed(!ok)

    if (ok) {
      setSent((old) => new Set(old).add(bug.id))
    }
  }

  const live = qa?.run?.status === 'running' ? qa.run : null
  const activity = useAgentActivity({ realtime, id: live?.sessionId ?? null, kind: 'session', projectId, ticketId })

  if (!ticket.workflow || (!qa && !error)) {
    return null
  }

  const run = qa?.run ?? null
  const applications = qa?.applications ?? []
  const ticks = chosen ?? loadTicks(projectId, applications)
  const selection = selectionOf(applications, ticks)
  const combinations = countCombinations(selection)
  const running = run?.status === 'running'
  const hasWorkspace = !!ticket.workflow.workspacePath
  const canInstall = !!qa && (qa.setup.cliFound || qa.setup.nodeFound)
  const agents = qa?.setup.providers ?? []
  const { reviewProvider, codeProvider } = ticket.workflow
  const provider =
    [agent, reviewProvider, codeProvider, ...agents.map((a) => a.kind)].find((kind) => agents.some((a) => a.kind === kind && a.available)) ?? undefined
  const ready = canInstall && !!qa.setup.browser && hasWorkspace && combinations > 0 && !!provider
  const result = run ? qaResult(run) : null

  return (
    <Card as="section" id="test-lane-browser" aria-label="Browser QA" padding="none">
      <CardHeader>
        <div className="flex min-w-0 flex-col gap-1.5">
          <span className="inline-flex flex-wrap items-center gap-2">
            <Bug aria-hidden="true" className="size-4 text-muted-foreground" />
            <CardTitle serif>Browser QA</CardTitle>
            {result && (
              <span role="status">
                <Chip tone={result.tone} icon={result.icon} spin={running}>
                  {result.label}
                </Chip>
              </span>
            )}
          </span>
          <p className="text-ui text-muted-foreground">An agent uses the app like a person and reports bugs. It is optional and never blocks Done.</p>
        </div>
        <div className="flex shrink-0 items-center gap-2">
          {onOpenSettings && applications.length > 0 && (
            <Button variant="icon" aria-label="Browser QA settings" onClick={onOpenSettings}>
              <Settings2 aria-hidden="true" className="size-4" />
            </Button>
          )}
          {running && (
            <Button variant="secondary" disabled={busy} onClick={() => void act(() => cancelQa(ticketId), 'Could not cancel QA.')}>
              <Square aria-hidden="true" className="size-4" />
              {busy ? 'Cancelling…' : 'Cancel'}
            </Button>
          )}
        </div>
      </CardHeader>

      <div className="flex flex-col gap-4 p-4">
        {error && (
          <p role="alert" className="flex items-start gap-2 text-ui text-danger">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}
        {qa && !canInstall && (
          <div className="flex flex-col items-start gap-1.5 text-ui text-foreground">
            <p>QA needs Node.js 20 or newer. Install it from nodejs.org and restart KanbanShift.</p>
          </div>
        )}
        {qa && !qa.setup.browser && <p className="text-ui text-foreground">QA needs Microsoft Edge or Google Chrome.</p>}
        {qa && !hasWorkspace && <p className="text-ui text-muted-foreground">Start the ticket first. QA tests the code in its workspace.</p>}
        {qa && applications.length === 0 && (
          <div className="flex flex-col items-start gap-2 text-ui text-foreground">
            <p>Add the applications of this project first. KanbanShift can find them for you.</p>
            {onOpenSettings && (
              <Button variant="primary" onClick={onOpenSettings}>
                <Settings2 aria-hidden="true" className="size-4" />
                Set up Browser QA
              </Button>
            )}
          </div>
        )}
        {applications.length > 0 && !running && (
          <form
            aria-label="Run browser QA"
            className="flex flex-col gap-4"
            onSubmit={(e) => {
              e.preventDefault()
              void act(() => runQa(ticketId, { applications: selection, instructions, provider }), 'Could not start QA.')
            }}
          >
            <QaTargetPicker
              applications={applications}
              ticks={ticks}
              disabled={busy}
              onChange={(next) => {
                setChosen(next)
                saveTicks(projectId, next)
              }}
            />
            <Field label="Agent">
              <select
                value={provider ?? ''}
                disabled={busy}
                onChange={(e) => setAgent(e.target.value as ProviderKind)}
                className={`${FIELD_INPUT_CLASS} w-full max-w-72`}
              >
                {!provider && <option value="">No agent is ready</option>}
                {agents.map((a) => (
                  <option key={a.kind} value={a.kind} disabled={!a.available}>
                    {a.available ? a.name : `${a.name} · ${a.reason}`}
                  </option>
                ))}
              </select>
            </Field>
            <Field label="Additional instructions (optional)">
              <textarea
                rows={3}
                maxLength={4000}
                value={instructions}
                onChange={(e) => setInstructions(e.target.value)}
                placeholder="Check that a premium user can export, and a default user cannot."
                className={`${FIELD_INPUT_CLASS} h-auto resize-y py-2`}
              />
            </Field>
            {solverCases > 0 && (
              <p className="text-ui text-foreground">
                The agent also tries {solverCases === 1 ? 'the case' : `the ${solverCases} cases`} that formal verification found.
              </p>
            )}
            <div className="flex flex-wrap items-center gap-3">
              <Button type="submit" variant="primary" disabled={busy || !ready}>
                <Play aria-hidden="true" className="size-4" />
                Run QA
              </Button>
              <span className="text-ui text-muted-foreground">
                {combinations === 0
                  ? 'Choose at least one account or Guest.'
                  : `${combinations} test ${combinations === 1 ? 'combination' : 'combinations'}`}
              </span>
              {qa && !qa.setup.cliFound && qa.setup.nodeFound && (
                <span className="text-meta text-muted-foreground">The first run installs the Playwright CLI (about 20 MB).</span>
              )}
            </div>
          </form>
        )}
        {run && running && (
          <p className="text-ui text-muted-foreground">
            {run.actions} browser {run.actions === 1 ? 'action' : 'actions'} so far. The workspace is locked until QA ends.
          </p>
        )}
        {live && live.phase === 'testing' && <AgentActivityLog activity={activity} startedAt={live.startedAt} agent={providerLabel(live.provider)} />}
        {run && (
          <QaRunReport
            run={run}
            canSend={!ticket.busy && ticket.workflow.allowedActions.includes('changeCode')}
            sent={sent}
            onSend={(bug) => void send(bug)}
          />
        )}
        {sendFailed && ticket.error && (
          <p role="alert" className="text-ui text-danger">
            {ticket.error}
          </p>
        )}
      </div>
    </Card>
  )
}
