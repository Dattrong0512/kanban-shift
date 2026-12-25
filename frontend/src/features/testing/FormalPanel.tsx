import { useCallback, useEffect, useRef, useState } from 'react'
import { AlertTriangle, CheckCircle2, CircleHelp, Play, Send, Sigma, Square, XCircle } from 'lucide-react'
import { apiErrorMessage } from '../../lib/api'
import { useRealtimeEvents, type EventEnvelope, type Realtime } from '../../lib/realtime'
import { Button, Card, CardHeader, CardTitle, Chip } from '../../shared/ui'
import { AgentActivityLog } from '../agents/AgentActivityLog'
import { useAgentActivity } from '../agents/agentActivity'
import { workflowAction } from '../workflow/workflowApi'
import {
  cancelFormal,
  getFormal,
  runFormal,
  saveFormalSettings,
  violationReport,
  type FormalCheck,
  type FormalResult,
  type FormalRun,
  type FormalVerification,
} from './formalApi'
import type { TestPanelProps } from './panelProps'
import { formalResult, type LaneResult } from './testLanes'

const EVENTS = ['FormalVerificationChanged'] as const

const RESULTS: Record<FormalResult, LaneResult> = {
  violated: { label: 'Can break', tone: 'danger', icon: XCircle },
  invalid: { label: 'Not checked', tone: 'warning', icon: AlertTriangle },
  unknown: { label: 'No answer', tone: 'warning', icon: CircleHelp },
  holds: { label: 'Holds', tone: 'success', icon: CheckCircle2 },
}

const ORDER: FormalResult[] = ['violated', 'invalid', 'unknown', 'holds']

interface Props extends TestPanelProps {
  realtime: Realtime | null
  /** Gets every new state of the latest run. */
  onRun?: (run: FormalRun | null) => void
}

/** Rules of the ticket that the Z3 solver checks in a model of the code. It never blocks Done. */
export function FormalPanel({ projectId, ticketId, ticket, realtime, onRun }: Props) {
  const [formal, setFormal] = useState<FormalVerification | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  const [sent, setSent] = useState<ReadonlySet<string>>(new Set())
  const [sendFailed, setSendFailed] = useState(false)
  const requestRef = useRef(0)

  const load = useCallback(() => {
    const request = ++requestRef.current
    return getFormal(ticketId)
      .then((next) => {
        if (request === requestRef.current) {
          setFormal(next)
        }
      })
      .catch((e: unknown) => {
        if (request === requestRef.current) {
          setError(apiErrorMessage(e, 'Could not load formal verification.'))
        }
      })
  }, [ticketId])

  // A new state of the ticket can mean new code, which makes the run out of date.
  const workflow = ticket.workflow
  useEffect(() => {
    void load()
  }, [load, workflow])

  useEffect(() => {
    onRun?.(formal?.run ?? null)
  }, [formal, onRun])

  const onEvent = useCallback(
    (events?: EventEnvelope[]) => {
      if (!events || events.some((e) => e.ticketId === ticketId)) {
        void load()
      }
    },
    [load, ticketId],
  )
  useRealtimeEvents(realtime, EVENTS, projectId, onEvent)

  const act = async (action: () => Promise<FormalVerification>, fallback: string) => {
    setBusy(true)
    setError(null)

    try {
      const next = await action()
      requestRef.current += 1
      setFormal(next)
    } catch (e) {
      setError(apiErrorMessage(e, fallback))
    } finally {
      setBusy(false)
    }
  }

  const setAutomatic = async (automatic: boolean) => {
    setError(null)

    try {
      await saveFormalSettings(projectId, automatic)
      setFormal((old) => (old ? { ...old, automatic } : old))
    } catch (e) {
      setError(apiErrorMessage(e, 'Could not save this setting.'))
    }
  }

  const send = async (key: string, check: FormalCheck) => {
    const ok = await ticket.run(() => workflowAction(ticketId, 'changeCode', violationReport(check)))
    setSendFailed(!ok)

    if (ok) {
      setSent((old) => new Set(old).add(key))
    }
  }

  const live = formal?.run?.status === 'running' ? formal.run : null
  const activity = useAgentActivity({ realtime, id: live?.id ?? null, kind: 'activity', projectId, ticketId })

  if (!workflow || (!formal && !error)) {
    return null
  }

  const run = formal?.run ?? null
  const running = run?.status === 'running'
  const result = formalResult(run)
  const hasWorkspace = !!workflow.workspacePath
  const checks = [...(run?.checks ?? [])].sort((a, b) => ORDER.indexOf(a.result) - ORDER.indexOf(b.result) || a.number - b.number)

  return (
    <Card as="section" id="test-lane-formal" aria-label="Formal verification" padding="none">
      <CardHeader>
        <div className="flex min-w-0 flex-col gap-1.5">
          <span className="inline-flex flex-wrap items-center gap-2">
            <Sigma aria-hidden="true" className="size-4 text-muted-foreground" />
            <CardTitle serif>Formal verification</CardTitle>
            {run && (
              <span role="status">
                <Chip tone={result.tone} icon={result.icon} spin={running}>
                  {result.label}
                </Chip>
              </span>
            )}
          </span>
          <p className="text-ui text-muted-foreground">
            An agent writes the rules in the code as logic, and the Z3 solver looks for a case that breaks one. It never blocks Done.
          </p>
        </div>
        {running ? (
          <Button variant="secondary" disabled={busy} onClick={() => void act(() => cancelFormal(ticketId), 'Could not cancel the check.')}>
            <Square aria-hidden="true" className="size-4" />
            {busy ? 'Cancelling…' : 'Cancel'}
          </Button>
        ) : (
          <Button
            variant={run ? 'secondary' : 'primary'}
            disabled={busy || !hasWorkspace}
            onClick={() => void act(() => runFormal(ticketId), 'Could not start the check.')}
          >
            <Play aria-hidden="true" className="size-4" />
            {run ? 'Check again' : 'Check the rules'}
          </Button>
        )}
      </CardHeader>

      <div className="flex flex-col gap-4 p-4">
        {error && (
          <p role="alert" className="flex items-start gap-2 text-ui text-danger">
            <AlertTriangle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>{error}</span>
          </p>
        )}
        {!hasWorkspace && <p className="text-ui text-muted-foreground">Start the ticket first. The check reads the code in its workspace.</p>}
        {run?.stale && !running && <p className="text-ui text-foreground">The code changed after this check. Check again before you rely on it.</p>}
        {live && live.phase !== 'installing' && <AgentActivityLog activity={activity} startedAt={live.startedAt} />}
        {run?.detail && <p className="break-words text-ui text-foreground">{run.detail}</p>}
        {run?.summary && <p className="break-words text-ui text-foreground">{run.summary}</p>}
        {checks.length > 0 && run && (
          <ul aria-label="Rules" className="flex flex-col divide-y divide-border rounded-card border border-border">
            {checks.map((check) => {
              const key = `${run.id}-${check.number}`
              return (
                <RuleRow
                  key={key}
                  check={check}
                  canSend={!run.stale && !ticket.busy && workflow.allowedActions.includes('changeCode')}
                  sent={sent.has(key)}
                  onSend={() => void send(key, check)}
                />
              )
            })}
          </ul>
        )}
        {sendFailed && ticket.error && (
          <p role="alert" className="text-ui text-danger">
            {ticket.error}
          </p>
        )}
        {run?.status === 'completed' && checks.length > 0 && (
          <p className="text-meta text-muted-foreground">Z3 checks the rules as the AI read them from the code. It doesn't prove the code itself.</p>
        )}
        {formal && (
          <div className="flex flex-wrap items-center gap-x-3 gap-y-1">
            <label className="inline-flex cursor-pointer items-center gap-2 text-ui text-foreground">
              <input type="checkbox" checked={formal.automatic} onChange={(e) => void setAutomatic(e.target.checked)} className="size-4 accent-primary" />
              Run with every Testing step of this project
            </label>
            {!formal.solverFound && <span className="text-meta text-muted-foreground">The first check downloads Z3 {formal.solverVersion} (about 74 MB).</span>}
          </div>
        )}
      </div>
    </Card>
  )
}

function RuleRow({ check, canSend, sent, onSend }: { check: FormalCheck; canSend: boolean; sent: boolean; onSend: () => void }) {
  const result = RESULTS[check.result]
  return (
    <li className="flex flex-col gap-2 px-4 py-3 text-ui">
      <div className="flex flex-wrap items-center gap-2">
        <Chip tone={result.tone} icon={result.icon}>
          {result.label}
        </Chip>
        <span className="font-medium text-foreground">{check.title}</span>
        {check.criterion && <span className="font-mono text-code text-muted-foreground">{check.criterion}</span>}
      </div>
      <p className="break-words text-foreground">{check.rule}</p>
      {check.counterexample.length > 0 && (
        <dl aria-label="Counterexample" className="flex flex-wrap gap-x-4 gap-y-1 font-mono text-code">
          {check.counterexample.map((v) => (
            <div key={v.name} className="flex gap-1.5">
              <dt className="text-muted-foreground">{v.name}</dt>
              <dd className="break-all text-foreground">{v.value}</dd>
            </div>
          ))}
        </dl>
      )}
      {check.explanation && <p className="break-words text-foreground">{check.explanation}</p>}
      {check.note && <p className="break-words text-muted-foreground">{check.note}</p>}
      <div className="flex flex-wrap items-center gap-3">
        <span className="break-all font-mono text-code text-muted-foreground">{check.source}</span>
        {check.result === 'violated' && (
          <Button variant="secondary" disabled={!canSend || sent} onClick={onSend} aria-label={`Send to agent: ${check.title}`}>
            <Send aria-hidden="true" className="size-4" />
            {sent ? 'Sent' : 'Send to agent'}
          </Button>
        )}
      </div>
      <details className="text-meta text-muted-foreground">
        <summary className="cursor-pointer">Show the model</summary>
        <pre tabIndex={0} aria-label={`Model of ${check.title}`} className="mt-1.5 max-h-80 overflow-auto rounded-card bg-muted p-3 font-mono text-code text-foreground">
          {check.script}
        </pre>
      </details>
    </li>
  )
}
