import { useEffect, useRef, useState, type FormEvent } from 'react'
import { AlertTriangle, GitBranch, Loader2, Play } from 'lucide-react'
import { Button } from '../../components/Button'
import { Card } from '../../components/Card'
import { Disclosure } from '../../components/Disclosure'
import { FIELD_INPUT_CLASS } from '../../components/Field'
import { gitBranches, gitFetch, type BranchList } from '../../lib/git'
import { isProviderReady, listAdditionalProviders, listProviders, type ProviderKind, type ProviderModel } from '../../lib/providers'
import { DEFAULT_CHOICE, ModelEffortPicker, type ModelChoice } from '../providers/ModelEffortPicker'
import { previewStart, type StartPreview, type StartTicketBody, type WorkspaceMode } from '../../lib/workflow'

interface Props {
  projectId: string
  ticketId: string
  busy: boolean
  embedded?: boolean
  onStart: (body: StartTicketBody) => Promise<boolean>
  onCancel?: () => void
}

/**
 * Start form: pick the agent and go. The workspace (a separate worktree from the default branch) is prepared on its own;
 * "Workspace options" holds the mode, base branch and reuse choices for anyone who wants to change them.
 */
export function StartTicketForm({ projectId, ticketId, busy, embedded = false, onStart, onCancel }: Props) {
  const [providers, setProviders] = useState<Array<{ kind: ProviderKind; displayName: string; models: ProviderModel[] }>>([])
  const [mode, setMode] = useState<WorkspaceMode>('worktree')
  const [baseBranch, setBaseBranch] = useState('')
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [fetching, setFetching] = useState(false)
  const [branchError, setBranchError] = useState<string | null>(null)
  const [reuse, setReuse] = useState(false)
  const [code, setCode] = useState<ProviderKind | ''>('')
  const [review, setReview] = useState<ProviderKind | ''>('')
  const [codeChoice, setCodeChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [reviewChoice, setReviewChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [preview, setPreview] = useState<StartPreview | null>(null)
  const [previewError, setPreviewError] = useState<string | null>(null)

  useEffect(() => {
    gitBranches(projectId)
      .then(setBranches)
      .catch(() => setBranchError('Could not list branches. Enter a base ref or fetch again.'))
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

  useEffect(() => {
    if (fetching) {
      return undefined
    }

    const controller = new AbortController()
    const timer = setTimeout(() => {
      previewStart(
        ticketId,
        {
          workspaceMode: mode,
          baseBranch: baseBranch.trim() || undefined,
          reuseExisting: reuse,
        },
        controller.signal,
      )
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
  // With an empty field the preview resolves the default base: show it faded as the recommendation.
  const recommendedBase = baseBranch.trim() === '' && preview ? preview.baseBranch : null
  const [lastRecommendedBase, setLastRecommendedBase] = useState<string | null>(null)

  if (recommendedBase && recommendedBase !== lastRecommendedBase) {
    setLastRecommendedBase(recommendedBase)
  }
  const autoReused = useRef(false)

  // A ticket that already has its worktree (moved back to Backlog earlier) just continues in it.
  useEffect(() => {
    if (preview?.canReuse && !reuse && !autoReused.current) {
      autoReused.current = true
      setPreview(null)
      setReuse(true)
    }
  }, [preview, reuse])

  useEffect(() => {
    Promise.all([
      listProviders().catch(() => []),
      listAdditionalProviders().catch(() => []),
    ])
      .then(([primary, additional]) => {
        const readyPrimary = (Array.isArray(primary) ? primary : [])
          .filter(isProviderReady)
          .map((p) => ({ kind: p.kind, displayName: p.displayName, models: Array.isArray(p.models) ? p.models : [] }))
        const readyAdditional = (Array.isArray(additional) ? additional : [])
          .filter((a) => a.readyForAsk && a.allowedModes.includes('write') && a.capabilities?.approvalRequests)
          .map((a) => ({ kind: a.kind, displayName: a.name, models: [] as ProviderModel[] }))
        const ready = [...readyPrimary, ...readyAdditional]
        setProviders(ready)
        setCode((c) => c || (ready[0]?.kind ?? ''))
      })
      .catch(() => setProviders([]))
  }, [])

  const submit = (e: FormEvent) => {
    e.preventDefault()

    if (!code || !preview || problems.length > 0 || fetching || busy) {
      return
    }

    void onStart({
      workspaceMode: mode,
      baseBranch: baseBranch.trim() || undefined,
      reuseExisting: reuse,
      codeProvider: code,
      reviewProvider: review || undefined,
      codeModel: codeChoice.model || undefined,
      codeEffort: codeChoice.effort || undefined,
      reviewModel: review ? reviewChoice.model || undefined : undefined,
      reviewEffort: review ? reviewChoice.effort || undefined : undefined,
    })
  }

  const workspaceSummary = `${mode === 'worktree' ? 'Separate worktree' : 'Branch in my checkout'}${preview ? ` · ${preview.baseBranch}` : ''}`

  const formContent = (
    <form onSubmit={submit} aria-label="Start ticket" className="flex flex-col gap-3 text-[13px]">
      <p className="text-muted-foreground">Choose the agent. The workspace is prepared for you; nothing is committed or pushed until you click.</p>

      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 text-[13px] font-semibold text-muted-foreground">Agents</legend>
        <label className="flex items-center justify-between gap-3">
          <span>Code agent</span>
          <select
            value={code}
            onChange={(e) => {
              setCode(e.target.value as ProviderKind)
              setCodeChoice(DEFAULT_CHOICE)
            }}
            className="h-9 min-w-44 rounded-input border border-input bg-card px-3 text-[13px] text-foreground"
          >
            {providers.length === 0 && <option value="">No agent ready</option>}
            {providers.map((p) => (
              <option key={p.kind} value={p.kind}>
                {p.displayName}
              </option>
            ))}
          </select>
        </label>
        <div className="flex flex-wrap items-center justify-end gap-2">
          <ModelEffortPicker
            idPrefix={`start-${ticketId}-code`}
            models={providers.find((p) => p.kind === code)?.models ?? []}
            value={codeChoice}
            disabled={busy}
            onChange={setCodeChoice}
          />
        </div>
        <label className="flex items-center justify-between gap-3">
          <span>Review agent</span>
          <select
            value={review}
            onChange={(e) => {
              setReview(e.target.value as ProviderKind | '')
              setReviewChoice(DEFAULT_CHOICE)
            }}
            className="h-9 min-w-44 rounded-input border border-input bg-card px-3 text-[13px] text-foreground"
          >
            <option value="">Same as code agent</option>
            {providers.map((p) => (
              <option key={p.kind} value={p.kind}>
                {p.displayName}
              </option>
            ))}
          </select>
        </label>
        {review && (
          <div className="flex flex-wrap items-center justify-end gap-2">
            <ModelEffortPicker
              idPrefix={`start-${ticketId}-review`}
              models={providers.find((p) => p.kind === review)?.models ?? []}
              value={reviewChoice}
              disabled={busy}
              onChange={setReviewChoice}
            />
          </div>
        )}
      </fieldset>

      <div aria-label="Branch preview" className="flex items-start gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[12px]">
        <GitBranch aria-hidden="true" className="mt-0.5 size-3.5 shrink-0 text-muted-foreground" />
        <div className="flex min-w-0 flex-1 flex-col gap-0.5">
          <span className="font-medium text-muted-foreground">Branch preview</span>
          {preview ? (
            <span className="break-all font-mono text-[12.5px] text-foreground">
              {preview.branch}
              {preview.branchExists && <span className="font-sans text-[12px] text-muted-foreground"> (exists)</span>}
            </span>
          ) : previewError ? (
            <span className="text-warning">Unable to preview branch</span>
          ) : (
            <span className="text-muted-foreground">Checking workspace…</span>
          )}
        </div>
      </div>

      <Disclosure title="Workspace options" summary={workspaceSummary}>
        <div className="flex flex-col gap-3">
          <fieldset className="flex flex-col gap-2">
            <legend className="mb-1 text-[13px] font-semibold text-muted-foreground">Workspace</legend>
            <label className="flex cursor-pointer items-center gap-2 text-[14px]">
              <input
                type="radio"
                name="mode"
                checked={mode === 'worktree'}
                onChange={() => {
                  setPreview(null)
                  setMode('worktree')
                }}
              />
              Separate worktree (recommended)
            </label>
            <label className="flex cursor-pointer items-center gap-2 text-[14px]">
              <input
                type="radio"
                name="mode"
                checked={mode === 'localBranch'}
                onChange={() => {
                  setPreview(null)
                  setMode('localBranch')
                }}
              />
              Branch in my checkout
            </label>
            {mode === 'localBranch' && (
              <p className="flex items-center gap-1.5 text-[12px] text-warning">
                <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
                <span>The agent writes directly into your working folder.</span>
              </p>
            )}

            <label className="flex flex-col gap-1">
              <span className="text-[12px] font-medium text-muted-foreground">Base branch</span>
              <input
                list="ticket-base-refs"
                value={baseBranch}
                placeholder={lastRecommendedBase ? `${lastRecommendedBase} (recommended)` : 'Default branch (recommended)'}
                onChange={(e) => {
                  setPreview(null)
                  setBaseBranch(e.target.value)
                }}
                className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`}
              />
            </label>
            <datalist id="ticket-base-refs">
              {branches?.local?.map((b) => (
                <option key={b.name} value={b.name} />
              ))}
            </datalist>

            <div className="flex items-center gap-2">
              <select
                aria-label="Remote base branch"
                className={`${FIELD_INPUT_CLASS} min-w-0 flex-1 text-[13px]`}
                value={branches?.remote?.some((b) => b.name === baseBranch) ? baseBranch : ''}
                onChange={(e) => {
                  setPreview(null)
                  setBaseBranch(e.target.value)
                }}
              >
                <option value="">Choose a remote base…</option>
                {branches?.remote?.map((b) => (
                  <option key={b.name} value={b.name}>
                    {b.name}
                  </option>
                ))}
              </select>
              <Button variant="secondary" disabled={fetching || busy} onClick={() => void fetchBranches()} className="px-3 text-[13px]">
                {fetching ? 'Fetching…' : 'Fetch branches'}
              </Button>
            </div>
            {branchError && (
              <p role="alert" className="text-[12px] text-danger">
                {branchError}
              </p>
            )}
            <label className="flex cursor-pointer items-center gap-2 text-[13px]">
              <input
                type="checkbox"
                checked={reuse}
                onChange={(e) => {
                  setPreview(null)
                  setReuse(e.target.checked)
                }}
              />
              Reuse an existing branch or worktree
            </label>
          </fieldset>

          <section aria-label="Workspace preview" className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3 text-[12px]">
            {preview && (
              <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
                <dt className="text-muted-foreground">Folder</dt>
                <dd className="break-all font-mono text-[12.5px]">{preview.path}</dd>
                <dt className="text-muted-foreground">Base</dt>
                <dd className="break-all font-mono text-[12.5px]">{preview.baseBranch}</dd>
              </dl>
            )}
            {preview && preview.commands.length > 0 && (
              <Disclosure title="Git commands" summary={`${preview.commands.length}`}>
                <ul className="flex flex-col gap-1 font-mono text-[12.5px]">
                  {preview.commands.map((c) => (
                    <li key={c} className="break-all">
                      {c}
                    </li>
                  ))}
                </ul>
              </Disclosure>
            )}
            {!preview && !previewError && <p className="text-muted-foreground">Checking workspace…</p>}
          </section>
        </div>
      </Disclosure>

      {problems.length > 0 && (
        <ul role="alert" className="flex flex-col gap-1 text-[12px] text-warning">
          {problems.map((p) => (
            <li key={p} className="flex items-start gap-1.5">
              <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
              <span>{p}</span>
            </li>
          ))}
        </ul>
      )}

      <div className="flex items-center justify-end gap-2 pt-1">
        {onCancel && (
          <Button variant="ghost" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
        )}
        <Button variant="primary" type="submit" disabled={busy || !code || !preview || fetching || problems.length > 0}>
          {busy ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <Play aria-hidden="true" className="size-4" />}
          Start
        </Button>
      </div>
    </form>
  )

  if (embedded) {
    return formContent
  }

  return (
    <Card as="div" padding="md">
      {formContent}
    </Card>
  )
}
