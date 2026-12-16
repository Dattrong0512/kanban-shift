import { useCallback, useEffect, useState, type FormEvent } from 'react'
import { AlertTriangle, FastForward, Loader2, Play, RotateCcw, Square, XCircle } from 'lucide-react'
import { gitBranches, gitFetch, type BranchList } from '../../lib/git'
import { ApiError } from '../../lib/api'
import { listProviders, type ProviderKind, type ProviderStatus } from '../../lib/providers'
import { useRealtimeEvents, type Realtime } from '../../lib/realtime'
import {
  answerReview,
  COLUMNS,
  columnLabel,
  confirmAc,
  dragTicket,
  editPlan,
  markFinding,
  getWorkflow,
  previewStart,
  startTicket,
  workflowAction,
  type Column,
  type StartPreview,
  type Workflow,
  type WorkspaceMode,
} from '../../lib/workflow'
import { AcEditor } from './AcEditor'
import { WorkflowBadge } from './WorkflowBadge'
import { PlanSection } from './PlanSection'
import { ReviewQuestions } from './ReviewQuestions'
import { VerificationSettings } from './VerificationSettings'
import { PermissionSettings } from './PermissionSettings'
import { WorkflowResults } from './WorkflowResults'
import { DeliveryPanel } from './DeliveryPanel'

export const WORKFLOW_EVENTS = ['WorkflowChanged', 'WorkflowWaitingChanged'] as const

const REASON_TEXT: Record<string, string> = {
  confirmAc: 'Confirm the acceptance criteria to continue.',
  manualChanges: 'Files changed outside an agent step. Run the tests when you are done, or ask the agent to change code.',
  invalidStructuredOutput: 'The agent answered twice without the required structure.',
  retryBudgetExhausted: 'The retry limit for this revision is reached. Change code or scope to start a new revision.',
  stepFailed: 'The step failed.',
  providerUnavailable: 'The agent is not available. Check Settings → Providers.',
  rateLimited: "The provider's usage limit was reached. KanbanShift does not retry on its own: retry after the limit resets (see Settings → Providers).",
  providerPolicy:
    'The provider refused requests from this account. Check its usage policy. KanbanShift never switches to API billing for you; choose an API key profile in Settings → Providers if you want to, then retry.',
  ticketBusy: 'Another agent session is active on this ticket. End it in the Chat tab, then retry.',
  noVerificationCommands: 'No approved verification commands. Approve or add one below, then retry.',
  verificationError: 'A verification command could not run or timed out.',
  verificationStale: 'Files changed while the tests ran. Run them again.',
  testsFailed: 'Required verification commands failed.',
  testEvidenceStale: 'The review cannot count: the test results do not match this code or configuration. Run the tests again.',
  reviewInvalid: 'Files changed while the review ran. Retry the review.',
  reviewQuestion: 'The review raised a question only you can answer. Answer it below; your answer goes to the agents as a decision.',
  ticketChanged: 'The Jira requirement changed. Review the ticket and its acceptance criteria, then continue to plan again.',
  cancelled: 'The step was stopped.',
  appRestarted: 'KanbanShift was closed while this step was running.',
}

const usable = (p: ProviderStatus) => p.installed && (p.auth.state === 'loggedIn' || p.profiles.some((f) => f.isDefault && f.authMode === 'apiKey'))

interface Props {
  ticketId: string
  projectId: string
  realtime: Realtime | null
}

/** Workflow tab: start (BeforeTicketStart), current step, AC confirmation, rework, retry/cancel, plan and review results. */
export function WorkflowPanel({ ticketId, projectId, realtime }: Props) {
  const [workflow, setWorkflow] = useState<Workflow | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)

  const load = useCallback(() => {
    getWorkflow(ticketId)
      .then((w) => {
        setWorkflow(w)
        setError(null)
      })
      .catch((e: unknown) => setError(e instanceof ApiError ? e.message : 'Could not load the workflow.'))
  }, [ticketId])

  useEffect(() => {
    load()
  }, [load])

  useRealtimeEvents(realtime, WORKFLOW_EVENTS, projectId, load)

  const run = async (action: () => Promise<Workflow>) => {
    setBusy(true)
    setError(null)

    try {
      setWorkflow(await action())
      return true
    } catch (e) {
      setError(e instanceof ApiError ? e.message : 'The action failed.')
      return false
    } finally {
      setBusy(false)
    }
  }

  if (!workflow) {
    return error ? (
      <p role="alert" className="p-3 text-danger">
        {error}
      </p>
    ) : (
      <p className="flex items-center gap-2 p-3 text-muted-foreground">
        <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> Loading workflow…
      </p>
    )
  }

  const can = (a: string) => workflow.allowedActions.includes(a as never)
  const reason = workflow.reason ? (REASON_TEXT[workflow.reason] ?? workflow.reason) : null
  const pendingQuestions = workflow.reviews.find((r) => r.questions.length > 0 && !r.answers)

  return (
    <div className="flex min-h-0 flex-1 flex-col overflow-y-auto">
      <header className="flex flex-col gap-1.5 border-b border-border p-3">
        <div className="flex flex-wrap items-center gap-2">
          <h2 className="text-[15px] font-semibold">{columnLabel(workflow.column)}</h2>
          <WorkflowBadge substate={workflow.substate} waiting={!!workflow.waiting} />
          <span className="ml-auto font-mono text-[12px] text-muted-foreground">rev {workflow.revision}</span>
        </div>
        {reason && <p className="text-[12px] text-muted-foreground">{reason}</p>}
        {workflow.substate === 'running' && workflow.waitingDetail && (
          <p className="text-[12px] text-muted-foreground">{workflow.waitingDetail}</p>
        )}
        {workflow.detail && workflow.detail !== reason && (
          <pre className="max-h-32 overflow-auto whitespace-pre-wrap break-words font-sans text-[12px] text-muted-foreground">{workflow.detail}</pre>
        )}
        {workflow.branch && (
          <p className="truncate text-[12px] text-muted-foreground" title={workflow.workspacePath ?? undefined}>
            <span className="font-mono">{workflow.branch}</span> · {workflow.workspaceMode === 'localBranch' ? 'local branch' : 'worktree'}
          </p>
        )}
        <div className="flex flex-wrap gap-2">
          {can('cancel') && (
            <ActionButton icon={Square} label="Stop step" busy={busy} onClick={() => void run(() => workflowAction(ticketId, 'cancel'))} />
          )}
          {can('retry') && (
            <ActionButton icon={RotateCcw} label="Retry step" busy={busy} onClick={() => void run(() => workflowAction(ticketId, 'retry'))} />
          )}
          {can('approveImplementation') && (
            <ActionButton icon={Play} label="Approve & Implement" busy={busy} onClick={() => void run(() => workflowAction(ticketId, 'approveImplementation'))} />
          )}
          {can('continue') && (
            <ActionButton icon={FastForward} label="Continue with new requirement" busy={busy} onClick={() => void run(() => workflowAction(ticketId, 'continue'))} />
          )}
          {can('runTests') && <ActionButton icon={Play} label="Run tests" busy={busy} onClick={() => void run(() => workflowAction(ticketId, 'runTests'))} />}
          {workflow.column !== 'backlog' && <MoveBack workflow={workflow} busy={busy} onMove={(c) => void run(() => dragTicket(ticketId, c))} />}
        </div>
        {error && (
          <p role="alert" className="flex items-center gap-1 text-[12px] text-danger">
            <XCircle aria-hidden="true" className="size-3.5" /> {error}
          </p>
        )}
      </header>

      {workflow.column === 'backlog' ? (
        <StartForm projectId={projectId} ticketId={ticketId} busy={busy} onStart={(body) => run(() => startTicket(ticketId, body))} />
      ) : (
        <>
          {can('answer') && pendingQuestions && (
            <ReviewQuestions key={pendingQuestions.id} review={pendingQuestions} busy={busy}
              onAnswer={(answers) => run(() => answerReview(ticketId, answers))} />
          )}
          {can('confirmAc') && workflow.acceptanceCriteria && (
            <AcEditor key={workflow.acceptanceCriteria.ticketVersion} initial={workflow.acceptanceCriteria.items.map((a) => a.text)} busy={busy}
              onConfirm={(items) => run(() => confirmAc(ticketId, items))} />
          )}
          {(workflow.column === 'testing' || workflow.column === 'codeReview' || workflow.column === 'done') && (
            <VerificationSettings projectId={projectId} open={workflow.reason === 'noVerificationCommands'} />
          )}
          <PermissionSettings projectId={projectId} />
          <Rework busy={busy} onSend={(scope, text) => run(() => workflowAction(ticketId, scope ? 'changeScope' : 'changeCode', text))} />
          {workflow.plan && (
            <PlanSection
              key={workflow.plan.id}
              ticketId={ticketId}
              plan={workflow.plan}
              canEdit={workflow.substate !== 'running'}
              busy={busy}
              onSave={(markdown) => run(() => editPlan(ticketId, markdown))}
            />
          )}
          <WorkflowResults workflow={workflow} busy={busy} onMark={(reviewId, findingId, resolved) => void run(() => markFinding(ticketId, reviewId, findingId, resolved))} />
          {workflow.workspacePath && (
            <DeliveryPanel ticketId={ticketId} realtime={realtime} refreshKey={`${workflow.revision}:${workflow.column}:${workflow.substate}`} />
          )}
        </>
      )}
    </div>
  )
}

function ActionButton({ icon: Icon, label, busy, onClick }: { icon: typeof Play; label: string; busy: boolean; onClick: () => void }) {
  return (
    <button
      type="button"
      onClick={onClick}
      disabled={busy}
      className="inline-flex h-7 items-center gap-1.5 rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted disabled:opacity-50"
    >
      <Icon aria-hidden="true" className="size-3.5" /> {label}
    </button>
  )
}

/** Keyboard-accessible alternative to dragging a card back (D27: a new revision; the running step stops). */
function MoveBack({ workflow, busy, onMove }: { workflow: Workflow; busy: boolean; onMove: (c: Column) => void }) {
  const index = COLUMNS.findIndex((c) => c.id === workflow.column)
  const earlier = COLUMNS.slice(0, index)

  if (earlier.length === 0) {
    return null
  }

  return (
    <label className="ml-auto flex items-center gap-1.5 text-[12px] text-muted-foreground">
      Move back to
      <select
        value=""
        disabled={busy}
        onChange={(e) => {
          const target = e.target.value as Column

          if (target && window.confirm(`Move this ticket back to ${columnLabel(target)}? The running step stops and a new revision starts.`)) {
            onMove(target)
          }
        }}
        className="h-7 rounded-card border border-border bg-background px-1.5 text-[12px] text-foreground"
      >
        <option value="">Choose…</option>
        {earlier.map((c) => (
          <option key={c.id} value={c.id}>
            {c.label}
          </option>
        ))}
      </select>
    </label>
  )
}

function StartForm({ projectId, ticketId, busy, onStart }: { projectId: string; ticketId: string; busy: boolean; onStart: (body: Parameters<typeof startTicket>[1]) => Promise<boolean> }) {
  const [providers, setProviders] = useState<ProviderStatus[]>([])
  const [mode, setMode] = useState<WorkspaceMode>('worktree')
  const [baseBranch, setBaseBranch] = useState('')
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [fetching, setFetching] = useState(false)
  const [branchError, setBranchError] = useState<string | null>(null)

  useEffect(() => {
    gitBranches(projectId).then(setBranches).catch(() => setBranchError('Could not list branches. Enter a base ref or fetch again.'))
  }, [projectId])

  const fetchBranches = async () => {
    setFetching(true)
    setBranchError(null)
    setPreview(null)
    try {
      await gitFetch(projectId)
      setBranches(await gitBranches(projectId))
    } catch (e) {
      setBranchError(e instanceof Error ? e.message : 'Fetch failed.')
    } finally {
      setFetching(false)
    }
  }

  const [reuse, setReuse] = useState(false)
  const [code, setCode] = useState<ProviderKind | ''>('')
  const [review, setReview] = useState<ProviderKind | ''>('')
  const [preview, setPreview] = useState<StartPreview | null>(null)
  const [previewError, setPreviewError] = useState<string | null>(null)

  useEffect(() => {
    if (fetching) {
      return
    }
    const controller = new AbortController()
    const timer = setTimeout(() => {
      previewStart(ticketId, { workspaceMode: mode, baseBranch: baseBranch.trim() || undefined, reuseExisting: reuse }, controller.signal)
        .then((p) => {
          if (controller.signal.aborted) {
            return
          }
          setPreview(p)
          setPreviewError(null)
        })
        .catch((e: unknown) => {
          if (controller.signal.aborted) {
            return
          }

          setPreview(null)
          setPreviewError(e instanceof Error ? e.message : String(e))
        })
    }, 300)

    return () => {
      clearTimeout(timer)
      controller.abort()
    }
  }, [ticketId, mode, baseBranch, reuse, fetching])

  const problems = previewError ? [previewError] : (preview?.problems ?? [])

  useEffect(() => {
    listProviders()
      .then((list) => {
        setProviders(list.filter(usable))
        setCode((c) => c || (list.find(usable)?.kind ?? ''))
      })
      .catch(() => setProviders([]))
  }, [])

  const submit = (e: FormEvent) => {
    e.preventDefault()

    if (!code || !preview || problems.length || fetching || busy) {
      return
    }

    void onStart({
      workspaceMode: mode,
      baseBranch: baseBranch.trim() || undefined,
      reuseExisting: reuse,
      codeProvider: code,
      reviewProvider: review || undefined,
    })
  }

  return (
    <form onSubmit={submit} aria-label="Start ticket" className="flex flex-col gap-3 p-3 text-[13px]">
      <p className="text-muted-foreground">Starting runs Explain → Plan → Plan Review → Implement → Testing → Code Review. Nothing is committed or pushed for you.</p>
      <fieldset className="flex flex-col gap-1.5">
        <legend className="mb-1 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Workspace</legend>
        <label className="flex items-center gap-2">
          <input type="radio" name="mode" checked={mode === 'worktree'} onChange={() => {
            setPreview(null)
            setMode('worktree')
          }} /> Separate worktree (recommended)
        </label>
        <label className="flex items-center gap-2">
          <input type="radio" name="mode" checked={mode === 'localBranch'} onChange={() => {
            setPreview(null)
            setMode('localBranch')
          }} /> Branch in my checkout
        </label>
        {mode === 'localBranch' && <p className="text-[12px] text-warning">The agent will write directly into your working folder.</p>}
        <label className="flex flex-col gap-1">
          <span className="text-[12px] text-muted-foreground">Base branch (empty = default branch)</span>
          <input list="ticket-base-refs" value={baseBranch} onChange={(e) => {
            setPreview(null)
            setBaseBranch(e.target.value)
          }} className="h-8 rounded-card border border-border bg-background px-2 font-mono text-[12px]" />
        </label>
        <datalist id="ticket-base-refs">
          {branches?.local?.map((b) => <option key={b.name} value={b.name} />)}
        </datalist>
        <div className="flex items-center gap-2">
          <select aria-label="Remote base branch" className="h-8 min-w-0 flex-1 rounded-card border border-border bg-background px-2"
            value={branches?.remote?.some((b) => b.name === baseBranch) ? baseBranch : ''}
            onChange={(e) => {
              setPreview(null)
              setBaseBranch(e.target.value)
            }}>
            <option value="">Choose a remote base…</option>
            {branches?.remote?.map((b) => <option key={b.name} value={b.name}>{b.name}</option>)}
          </select>
          <button type="button" className="h-8 rounded-card border border-border px-2" disabled={fetching || busy} onClick={() => void fetchBranches()}>
            {fetching ? 'Fetching…' : 'Fetch branches'}
          </button>
        </div>
        {branchError && <p role="alert" className="text-danger">{branchError}</p>}
        <label className="flex items-center gap-2">
          <input type="checkbox" checked={reuse} onChange={(e) => {
            setPreview(null)
            setReuse(e.target.checked)
          }} /> Reuse an existing branch/worktree for this ticket
        </label>
      </fieldset>
      <section aria-label="Workspace preview" className="flex flex-col gap-1 rounded-card border border-border p-2 text-[12px]">
        {preview && (
          <dl className="grid grid-cols-[auto_1fr] gap-x-2 gap-y-0.5">
            <dt className="text-muted-foreground">Branch</dt>
            <dd className="break-all font-mono">{preview.branch}{preview.branchExists && <span className="text-muted-foreground"> (exists)</span>}</dd>
            <dt className="text-muted-foreground">Folder</dt>
            <dd className="break-all font-mono">{preview.path}</dd>
            <dt className="text-muted-foreground">Base</dt>
            <dd className="break-all font-mono">{preview.baseBranch}</dd>
          </dl>
        )}
        {preview && preview.commands.length > 0 && (
          <details>
            <summary className="cursor-pointer text-muted-foreground">Git commands that will run</summary>
            <ul className="mt-1 flex flex-col gap-0.5 font-mono">
              {preview.commands.map((c) => (
                <li key={c} className="break-all">{c}</li>
              ))}
            </ul>
          </details>
        )}
        {!preview && !previewError && <p className="text-muted-foreground">Checking workspace…</p>}
        {problems.length > 0 && (
          <ul role="alert" className="flex flex-col gap-0.5 text-warning">
            {problems.map((p) => (
              <li key={p} className="flex items-start gap-1">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" /> {p}
              </li>
            ))}
          </ul>
        )}
      </section>
      <fieldset className="flex flex-col gap-1.5">
        <legend className="mb-1 text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Agents</legend>
        <label className="flex items-center justify-between gap-2">
          Code agent
          <select value={code} onChange={(e) => setCode(e.target.value as ProviderKind)} className="h-8 rounded-card border border-border bg-background px-1.5">
            {providers.length === 0 && <option value="">No agent ready</option>}
            {providers.map((p) => (
              <option key={p.kind} value={p.kind}>
                {p.displayName}
              </option>
            ))}
          </select>
        </label>
        <label className="flex items-center justify-between gap-2">
          Review agent
          <select value={review} onChange={(e) => setReview(e.target.value as ProviderKind | '')} className="h-8 rounded-card border border-border bg-background px-1.5">
            <option value="">Same as code agent</option>
            {providers.map((p) => (
              <option key={p.kind} value={p.kind}>
                {p.displayName}
              </option>
            ))}
          </select>
        </label>
      </fieldset>
      <button
        type="submit"
        disabled={busy || !code || !preview || fetching || problems.length > 0}
        className="inline-flex h-8 items-center justify-center gap-1.5 rounded-card bg-primary px-3 font-semibold text-primary-foreground disabled:opacity-50"
      >
        {busy ? <Loader2 aria-hidden="true" className="size-3.5 animate-spin motion-reduce:animate-none" /> : <Play aria-hidden="true" className="size-3.5" />}
        Start ticket
      </button>
    </form>
  )
}

function Rework({ busy, onSend }: { busy: boolean; onSend: (scope: boolean, text: string) => Promise<boolean> }) {
  const [text, setText] = useState('')

  const send = async (scope: boolean) => {
    if (text.trim() && (await onSend(scope, text.trim()))) {
      setText('')
    }
  }

  return (
    <section aria-label="Request a change" className="flex flex-col gap-2 border-b border-border p-3">
      <h3 className="text-[12px] font-semibold uppercase tracking-wide text-muted-foreground">Request a change</h3>
      <label htmlFor="rework-text" className="sr-only">
        What should change
      </label>
      <textarea
        id="rework-text"
        value={text}
        onChange={(e) => setText(e.target.value)}
        rows={2}
        placeholder="Describe what should change…"
        className="w-full resize-y rounded-card border border-border bg-background px-2 py-1.5 text-[13px] placeholder:text-muted-foreground"
      />
      <div className="flex gap-2">
        <button
          type="button"
          disabled={busy || !text.trim()}
          onClick={() => void send(false)}
          title="Back to Implement with this request (new revision)"
          className="inline-flex h-7 items-center rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted disabled:opacity-50"
        >
          Change code
        </button>
        <button
          type="button"
          disabled={busy || !text.trim()}
          onClick={() => void send(true)}
          title="Back to Plan with this request (new revision)"
          className="inline-flex h-7 items-center rounded-card border border-border px-2 text-[12px] font-semibold hover:bg-muted disabled:opacity-50"
        >
          Change scope
        </button>
      </div>
    </section>
  )
}
