import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, Bug, Play, Settings2, Square } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import { Button, Card, CardHeader, CardTitle, Chip } from '../../shared/ui'
import { workflowAction } from '../workflow/workflowApi'
import { bugReport, cancelQa, getQa, runQa, type BrowserQa, type QaBug } from './browserQaApi'
import type { TestPanelProps } from './panelProps'
import { QaRunReport, qaResult } from './QaRunReport'
import { QaSettingsForm } from './QaSettingsForm'

const EVENTS = ['BrowserQaChanged'] as const

/** Exploratory browser QA that the user starts by hand. It never blocks Done. */
export function BrowserQaPanel({ projectId, ticketId, ticket, realtime }: TestPanelProps & { realtime: Realtime | null }) {
  const [qa, setQa] = useState<BrowserQa | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [editing, setEditing] = useState(false)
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

  if (!ticket.workflow || (!qa && !error)) {
    return null
  }

  const run = qa?.run ?? null
  const settings = qa?.settings ?? null
  const running = run?.status === 'running'
  const hasWorkspace = !!ticket.workflow.workspacePath
  const ready = !!qa && qa.setup.cliFound && !!qa.setup.browser && !!settings && hasWorkspace
  const result = run ? qaResult(run) : null
  const unavailable = qa?.setup.providers.filter((p) => !p.available) ?? []

  return (
    <Card as="section" aria-label="Browser QA" padding="none">
      <CardHeader>
        <div className="flex min-w-0 flex-col gap-0.5">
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
          {settings && !running && !editing && (
            <Button variant="icon" aria-label="QA settings" onClick={() => setEditing(true)}>
              <Settings2 aria-hidden="true" className="size-4" />
            </Button>
          )}
          {running ? (
            <Button variant="secondary" disabled={busy} onClick={() => void act(() => cancelQa(ticketId), 'Could not cancel QA.')}>
              <Square aria-hidden="true" className="size-4" />
              {busy ? 'Cancelling…' : 'Cancel'}
            </Button>
          ) : (
            <Button variant="secondary" disabled={busy || !ready || editing} onClick={() => void act(() => runQa(ticketId), 'Could not start QA.')}>
              <Play aria-hidden="true" className="size-4" />
              Run QA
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
        {qa && !qa.setup.cliFound && (
          <div className="flex flex-col gap-1.5 text-ui text-foreground">
            <p>QA needs the Playwright CLI and Node.js 20 or newer. Install it in a terminal, then check again:</p>
            <code className="self-start rounded-control bg-muted px-2 py-1 font-mono text-meta select-all">{qa.setup.installCommand}</code>
            <Button variant="ghost" className="self-start" onClick={() => void load()}>
              Check again
            </Button>
          </div>
        )}
        {qa && qa.setup.cliFound && !qa.setup.browser && <p className="text-ui text-foreground">QA needs Microsoft Edge or Google Chrome.</p>}
        {qa && !hasWorkspace && <p className="text-ui text-muted-foreground">Start the ticket first. QA tests the code in its workspace.</p>}
        {qa && !running && (!settings || editing) && (
          <QaSettingsForm
            projectId={projectId}
            settings={settings}
            onSaved={() => {
              setEditing(false)
              void load()
            }}
            onCancel={settings ? () => setEditing(false) : undefined}
          />
        )}
        {run && running && (
          <p className="text-ui text-muted-foreground">
            {run.actions} browser {run.actions === 1 ? 'action' : 'actions'} so far. The workspace is locked until QA ends.
          </p>
        )}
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
        {unavailable.length > 0 && (
          <details className="text-meta text-muted-foreground">
            <summary className="cursor-pointer">QA runs with {qa?.setup.providers.find((p) => p.available)?.name}. Why not another agent?</summary>
            <ul className="mt-1.5 flex flex-col gap-1">
              {unavailable.map((p) => (
                <li key={p.name}>{p.reason}</li>
              ))}
            </ul>
          </details>
        )}
      </div>
    </Card>
  )
}
