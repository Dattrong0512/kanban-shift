import { useEffect, useState } from 'react'
import { AlertTriangle, CheckCircle2, CircleHelp, Play, Send, Sigma, Square, XCircle } from 'lucide-react'
import type { Realtime } from '../../lib/realtime'
import { Button, Card, CardHeader, CardTitle, Chip } from '../../shared/ui'
import { AgentActivityLog } from '../agents/AgentActivityLog'
import { useAgentActivity } from '../agents/agentActivity'
import { workflowAction } from '../workflow/workflowApi'
import { violationReport, type FormalCheck, type FormalResult, type FormalRun } from './formalApi'
import type { TestPanelProps } from './panelProps'
import { FORMAL_STATE_META, formalResult, type LaneResult } from './testLanes'
import { useFormalState, type FormalState } from './verificationState'

const RESULTS: Record<FormalResult, LaneResult> = {
  violated: { label: 'Can break', tone: 'danger', icon: XCircle },
  invalid: { label: 'Could not be checked', tone: 'warning', icon: AlertTriangle },
  unknown: { label: 'No answer', tone: 'warning', icon: CircleHelp },
  holds: { label: 'Holds', tone: 'success', icon: CheckCircle2 },
}

const ORDER: FormalResult[] = ['violated', 'invalid', 'unknown', 'holds']

interface Props extends TestPanelProps {
  realtime: Realtime | null
  /** Gets every new state of the latest run. */
  onRun?: (run: FormalRun | null) => void
  /** Optional shared state lifted into TestWorkspace. */
  state?: FormalState
  /** Render directly inside the Formal Verification expandable row without an outer card. */
  embedded?: boolean
}

/** Rules of the ticket that the Z3 solver checks in a model of the code. It never blocks Done. */
export function FormalPanel({ projectId, ticketId, ticket, realtime, onRun, state, embedded = false }: Props) {
  const internal = useFormalState(projectId, ticketId, ticket.workflow, realtime, !state)
  const active = state ?? internal
  const { formal, error, busy, start, cancel, setAutomatic } = active
  const [sent, setSent] = useState<ReadonlySet<string>>(new Set())
  const [sendFailed, setSendFailed] = useState(false)

  useEffect(() => {
    onRun?.(formal?.run ?? null)
  }, [formal, onRun])

  const send = async (key: string, check: FormalCheck) => {
    const ok = await ticket.run(() => workflowAction(ticketId, 'changeCode', violationReport(check)))
    setSendFailed(!ok)

    if (ok) {
      setSent((old) => new Set(old).add(key))
    }
  }

  const workflow = ticket.workflow
  const live = formal?.run?.status === 'running' ? formal.run : null
  const activity = useAgentActivity({ realtime, id: live?.id ?? null, kind: 'activity', projectId, ticketId })

  if (!workflow || (!formal && !error)) {
    return null
  }

  const run = formal?.run ?? null
  const running = run?.status === 'running' || formal?.state === 'running'
  const stateMeta = formal?.state ? FORMAL_STATE_META[formal.state] : null
  const result = formalResult(run, formal?.state)
  const hasWorkspace = !!workflow.workspacePath
  const checks = [...(run?.checks ?? [])].sort((a, b) => ORDER.indexOf(a.result) - ORDER.indexOf(b.result) || a.number - b.number)

  const actionButton = running ? (
    <Button variant="secondary" disabled={busy} onClick={() => void cancel()}>
      <Square aria-hidden="true" className="size-4" />
      {busy ? 'Cancelling…' : 'Cancel'}
    </Button>
  ) : (
    <Button variant={run ? 'secondary' : 'primary'} disabled={busy || !hasWorkspace} onClick={() => void start()}>
      <Play aria-hidden="true" className="size-4" />
      {run ? 'Check again' : 'Check the rules'}
    </Button>
  )

  const body = (
    <div className={embedded ? 'flex flex-col gap-4' : 'flex flex-col gap-4 p-4'}>
      {embedded && (
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div className="flex min-w-0 flex-1 flex-col gap-1.5">
            {stateMeta && (
              <div className="flex flex-wrap items-center gap-2">
                <span role="status">
                  <Chip tone={stateMeta.tone} icon={stateMeta.icon} spin={formal?.state === 'running'}>
                    {stateMeta.label}
                  </Chip>
                </span>
              </div>
            )}
            <p className="text-ui text-muted-foreground">
              This checks a model of the business rules written from the code, not the running code itself. Z3 looks for a counterexample that breaks a rule.
            </p>
          </div>
          {actionButton}
        </div>
      )}
      {formal?.waiver && (
        <div className="rounded-card border border-success/35 bg-surface px-3 py-2 text-ui">
          <p className="flex flex-wrap items-center gap-2 font-medium text-foreground">
            <CheckCircle2 aria-hidden="true" className="size-4 shrink-0 text-success" />
            <span>Not applicable</span>
            <time className="text-meta font-normal text-muted-foreground" dateTime={new Date(formal.waiver.approvedAt).toISOString()}>
              {new Date(formal.waiver.approvedAt).toLocaleString()}
            </time>
          </p>
          <p className="mt-1 break-words text-ui text-foreground">{formal.waiver.reason}</p>
        </div>
      )}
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
        <p className="text-meta text-muted-foreground">Z3 checks the rules as the AI read them from the code. It doesn&apos;t prove the code itself.</p>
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
  )

  if (embedded) {
    return body
  }

  return (
    <Card as="section" id="test-lane-formal" aria-label="Formal verification" padding="none">
      <CardHeader>
        <div className="flex min-w-0 flex-col gap-1.5">
          <span className="inline-flex flex-wrap items-center gap-2">
            <Sigma aria-hidden="true" className="size-4 text-muted-foreground" />
            <CardTitle serif>Formal verification</CardTitle>
            {(run || stateMeta) && (
              <span role="status">
                <Chip tone={(stateMeta ?? result).tone} icon={(stateMeta ?? result).icon} spin={running}>
                  {(stateMeta ?? result).label}
                </Chip>
              </span>
            )}
          </span>
          <p className="text-ui text-muted-foreground">
            This checks a model of the rules written from the code, not the running code itself. The Z3 solver looks for a case that breaks one. It never blocks Done.
          </p>
        </div>
        {actionButton}
      </CardHeader>
      {body}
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
