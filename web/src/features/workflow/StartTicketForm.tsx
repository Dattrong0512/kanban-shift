import { useEffect, useRef, useState, type FormEvent } from 'react'
import { AlertTriangle, FolderGit2, GitBranch, Loader2, Play, RotateCcw, Terminal } from 'lucide-react'
import { Button } from '../../components/Button'
import { Card } from '../../components/Card'
import { Disclosure } from '../../components/Disclosure'
import { FIELD_INPUT_CLASS } from '../../components/Field'
import { gitBranches, gitFetch, type BranchList } from '../../lib/git'
import { isProviderReady, listAdditionalProviders, listProviders, type ProviderKind, type ProviderModel } from '../../lib/providers'
import { DEFAULT_CHOICE, ModelEffortPicker, type ModelChoice } from '../providers/ModelEffortPicker'
import { previewStart, type Column, type StartPreview, type StartTicketBody, type WorkspaceMode } from '../../lib/workflow'

interface Props {
  projectId: string
  ticketId: string
  ticketKey?: string
  busy: boolean
  embedded?: boolean
  previewRefreshKey?: number
  defaultOpenTerminal?: boolean
  targetColumn?: Column
  onStart: (body: StartTicketBody) => Promise<boolean>
  onCancel?: () => void
}

/**
 * Start form: pick agents, workspace mode (worktree vs current folder), editable Title-Case branch name,
 * optional reuse of current/existing branch, and base branch options.
 */
export function StartTicketForm({
  projectId,
  ticketId,
  ticketKey,
  busy,
  embedded = false,
  previewRefreshKey = 0,
  defaultOpenTerminal,
  targetColumn,
  onStart,
  onCancel,
}: Props) {
  const [providers, setProviders] = useState<Array<{ kind: ProviderKind; displayName: string; models: ProviderModel[] }>>([])
  const [mode, setMode] = useState<WorkspaceMode>('worktree')
  const [baseBranch, setBaseBranch] = useState('')
  const [branchName, setBranchName] = useState('')
  const [branchEdited, setBranchEdited] = useState(false)
  const [recommendedBranch, setRecommendedBranch] = useState('')
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [fetching, setFetching] = useState(false)
  const [branchError, setBranchError] = useState<string | null>(null)
  const [reuse, setReuse] = useState(false)
  const [code, setCode] = useState<ProviderKind | ''>('')
  const [review, setReview] = useState<ProviderKind | ''>('')
  const [codeChoice, setCodeChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [reviewChoice, setReviewChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [openTerminal, setOpenTerminal] = useState<boolean>(defaultOpenTerminal ?? false)
  const [preview, setPreview] = useState<StartPreview | null>(null)
  const [previewError, setPreviewError] = useState<string | null>(null)

  const showTerminalToggle = defaultOpenTerminal !== undefined
  const canOpenInteractiveTerminal = code === 'claudeCode' || code === 'codex'

  useEffect(() => {
    gitBranches(projectId)
      .then(setBranches)
      .catch(() => setBranchError('Could not list branches. Enter a base ref or fetch again.'))
  }, [projectId])

  const currentRepoBranch = (() => {
    const current = branches?.current?.trim()

    if (current) {
      return current
    }

    const flagged = branches?.local?.find((b) => b.isCurrent)?.name?.trim()

    if (flagged) {
      return flagged
    }

    const mainBranch = branches?.local?.find((b) => b.name === 'main')?.name

    if (mainBranch) {
      return mainBranch
    }

    return branches?.local?.[0]?.name ?? 'main'
  })()

  const localBranchNames = (() => {
    const seen = new Set<string>()
    const names: string[] = []

    if (currentRepoBranch) {
      seen.add(currentRepoBranch)
      names.push(currentRepoBranch)
    }

    for (const b of branches?.local ?? []) {
      if (b.name && !seen.has(b.name)) {
        seen.add(b.name)
        names.push(b.name)
      }
    }

    if (!seen.has('main')) {
      names.push('main')
    }

    return names
  })()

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

  const effectiveBranchParam = branchEdited && branchName.trim().length > 0 ? branchName.trim() : undefined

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
          branchName: effectiveBranchParam,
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

          if (!effectiveBranchParam && p.branch) {
            setRecommendedBranch(p.branch)
          }
        })
        .catch((e: unknown) => {
          if (controller.signal.aborted) {
            return
          }

          setPreview(null)
          setPreviewError(e instanceof Error ? e.message : String(e))
        })
    }, 250)

    return () => {
      clearTimeout(timer)
      controller.abort()
    }
  }, [ticketId, mode, baseBranch, effectiveBranchParam, reuse, fetching, previewRefreshKey])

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

  const displayedBranch = branchEdited ? branchName : (preview?.branch ?? recommendedBranch)

  const handleModeChange = (nextMode: WorkspaceMode) => {
    if (nextMode === mode) {
      return
    }

    setPreview(null)
    setMode(nextMode)

    if (nextMode === 'localBranch' && reuse && !branchEdited) {
      setBranchName(currentRepoBranch)
      setBranchEdited(true)
    }
  }

  const handleReuseChange = (checked: boolean) => {
    setPreview(null)
    setReuse(checked)

    if (checked) {
      if (mode === 'localBranch') {
        setBranchName(currentRepoBranch)
        setBranchEdited(true)
      } else if (!preview?.canReuse) {
        setMode('localBranch')
        setBranchName(currentRepoBranch)
        setBranchEdited(true)
      }

      return
    }

    if (branchName === currentRepoBranch || branchEdited) {
      setBranchName('')
      setBranchEdited(false)
    }
  }

  const handleLocalBranchSelect = (selected: string) => {
    if (!selected) {
      return
    }

    setPreview(null)
    setBranchName(selected)
    setBranchEdited(true)
  }

  const resetBranchToRecommended = () => {
    setPreview(null)
    setBranchName('')
    setBranchEdited(false)
  }

  const submit = (e: FormEvent) => {
    e.preventDefault()

    if (!code || !preview || problems.length > 0 || fetching || busy) {
      return
    }

    const launchLiveTerminal = showTerminalToggle && openTerminal && canOpenInteractiveTerminal

    void onStart({
      workspaceMode: mode,
      baseBranch: baseBranch.trim() || undefined,
      branchName: effectiveBranchParam,
      reuseExisting: reuse,
      codeProvider: code,
      reviewProvider: review || undefined,
      codeModel: codeChoice.model || undefined,
      codeEffort: codeChoice.effort || undefined,
      reviewModel: review ? reviewChoice.model || undefined : undefined,
      reviewEffort: review ? reviewChoice.effort || undefined : undefined,
      openTerminal: launchLiveTerminal ? true : undefined,
      targetColumn: launchLiveTerminal ? (targetColumn ?? 'explain') : undefined,
    })
  }

  const workspaceSummary = `${preview?.baseBranch ?? lastRecommendedBase ?? 'Default base'}`
  const worktreeHint =
    mode === 'worktree' && preview?.path
      ? preview.path
      : `<repo>.worktrees\\${ticketKey ?? 'TICKET-KEY'}`
  const currentFolderHint =
    mode === 'localBranch' && preview?.path ? preview.path : 'Works directly in your current repo folder'

  const formContent = (
    <form onSubmit={submit} aria-label="Start ticket" className="flex flex-col gap-3.5 text-[13px]">
      <p className="text-muted-foreground">Choose the agent, workspace, and branch. Nothing is committed or pushed until you click.</p>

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

      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 text-[13px] font-semibold text-muted-foreground">Workspace</legend>
        <div className="grid gap-2 sm:grid-cols-2">
          <label
            className={`flex cursor-pointer items-start gap-2.5 rounded-card border p-2.5 transition-colors duration-150 ${
              mode === 'worktree' ? 'border-primary bg-surface' : 'border-border bg-card hover:bg-muted/50'
            }`}
          >
            <input
              type="radio"
              name="mode"
              checked={mode === 'worktree'}
              onChange={() => handleModeChange('worktree')}
              className="mt-1 shrink-0"
            />
            <span className="flex min-w-0 flex-1 flex-col gap-0.5">
              <span className="text-[13px] font-medium text-foreground">
                Create new worktree <span className="text-[12px] font-normal text-muted-foreground">(recommended)</span>
              </span>
              <span className="break-all font-mono text-[12px] text-muted-foreground" title={worktreeHint}>
                {worktreeHint}
              </span>
            </span>
          </label>

          <label
            className={`flex cursor-pointer items-start gap-2.5 rounded-card border p-2.5 transition-colors duration-150 ${
              mode === 'localBranch' ? 'border-primary bg-surface' : 'border-border bg-card hover:bg-muted/50'
            }`}
          >
            <input
              type="radio"
              name="mode"
              checked={mode === 'localBranch'}
              onChange={() => handleModeChange('localBranch')}
              className="mt-1 shrink-0"
            />
            <span className="flex min-w-0 flex-1 flex-col gap-0.5">
              <span className="text-[13px] font-medium text-foreground">Use current folder</span>
              <span className="break-all font-mono text-[12px] text-muted-foreground" title={currentFolderHint}>
                {currentFolderHint}
              </span>
            </span>
          </label>
        </div>

        {mode === 'localBranch' && (
          <p className="flex items-center gap-1.5 text-[12px] text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>The agent writes directly into your working folder.</span>
          </p>
        )}
      </fieldset>

      <div aria-label="Branch preview" className="flex flex-col gap-2 rounded-card border border-border bg-surface p-3">
        <div className="flex items-center justify-between gap-2">
          <label htmlFor={`start-${ticketId}-branch`} className="inline-flex items-center gap-1.5 text-[12.5px] font-medium text-foreground">
            <GitBranch aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
            <span>Branch name</span>
          </label>
          <div className="flex items-center gap-2 text-[12px]">
            {preview?.branchExists && <span className="rounded-pill bg-muted px-2 py-0.5 text-muted-foreground">exists</span>}
            {!preview && !previewError && <span className="text-muted-foreground">Checking workspace…</span>}
            {branchEdited && recommendedBranch && branchName !== recommendedBranch && (
              <button
                type="button"
                onClick={resetBranchToRecommended}
                className="inline-flex cursor-pointer items-center gap-1 text-[12px] text-link hover:underline"
              >
                <RotateCcw aria-hidden="true" className="size-3" />
                <span>Recommended</span>
              </button>
            )}
          </div>
        </div>

        <input
          id={`start-${ticketId}-branch`}
          type="text"
          value={displayedBranch}
          disabled={busy}
          placeholder={recommendedBranch || 'Recommended Title-Case branch name'}
          onChange={(e) => {
            setPreview(null)
            setBranchName(e.target.value)
            setBranchEdited(true)
          }}
          className={`${FIELD_INPUT_CLASS} font-mono text-[12.5px]`}
        />

        <label className="flex cursor-pointer items-center gap-2 text-[12.5px] text-foreground">
          <input
            type="checkbox"
            checked={reuse}
            disabled={busy}
            onChange={(e) => handleReuseChange(e.target.checked)}
          />
          <span>Reuse existing branch (code on current branch)</span>
        </label>

        {reuse && (
          <label className="flex items-center justify-between gap-2 text-[12px] text-muted-foreground">
            <span className="shrink-0">Existing local branch</span>
            <select
              aria-label="Existing local branch"
              value={localBranchNames.includes(displayedBranch) ? displayedBranch : ''}
              disabled={busy}
              onChange={(e) => handleLocalBranchSelect(e.target.value)}
              className={`${FIELD_INPUT_CLASS} h-8 min-w-0 flex-1 font-mono text-[12px]`}
            >
              <option value="">Choose a local branch…</option>
              {localBranchNames.map((name) => (
                <option key={name} value={name}>
                  {name === currentRepoBranch ? `${name} (current)` : name}
                </option>
              ))}
            </select>
          </label>
        )}
      </div>

      <Disclosure title="Workspace options" summary={workspaceSummary}>
        <div className="flex flex-col gap-3">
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

          <section aria-label="Workspace preview" className="flex flex-col gap-1.5 rounded-card border border-border bg-surface p-3 text-[12px]">
            {preview && (
              <dl className="grid grid-cols-[auto_1fr] gap-x-3 gap-y-1">
                <dt className="flex items-center gap-1 text-muted-foreground">
                  <FolderGit2 aria-hidden="true" className="size-3.5" />
                  <span>Folder</span>
                </dt>
                <dd className="break-all font-mono text-[12.5px]">{preview.path}</dd>
                <dt className="text-muted-foreground">Branch</dt>
                <dd className="break-all font-mono text-[12.5px]">{preview.branch}</dd>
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

      {showTerminalToggle && (
        <label className="flex cursor-pointer items-start gap-2 rounded-card border border-border bg-surface px-3 py-2 text-[12.5px]">
          <input
            type="checkbox"
            checked={openTerminal && canOpenInteractiveTerminal}
            disabled={busy || !canOpenInteractiveTerminal}
            onChange={(e) => setOpenTerminal(e.target.checked)}
            className="mt-0.5 shrink-0"
          />
          <span className="flex flex-col gap-0.5">
            <span className="inline-flex items-center gap-1.5 font-medium text-foreground">
              <Terminal aria-hidden="true" className="size-3.5 text-primary" />
              <span>Open live interactive terminal</span>
            </span>
            <span className="text-[12px] text-muted-foreground">
              {canOpenInteractiveTerminal
                ? 'Starts the workspace and opens the interactive CLI live in the bottom dock.'
                : 'Interactive terminals currently support Claude Code and Codex; automated workflow will run instead.'}
            </span>
          </span>
        </label>
      )}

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
