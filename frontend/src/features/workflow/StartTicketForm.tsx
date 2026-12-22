import { useEffect, useMemo, useRef, useState, type FormEvent } from 'react'
import { AlertTriangle, Folder, FolderGit2, GitBranch, Loader2, Play, RotateCcw, Terminal, XCircle } from 'lucide-react'
import { Button } from '../../shared/ui/Button'
import { Card } from '../../shared/ui/Card'
import { Disclosure } from '../../shared/ui/Disclosure'
import { FIELD_INPUT_CLASS } from '../../shared/ui/Field'
import { InlineCodeText } from '../../shared/ui/InlineCodeText'
import { gitBranches, gitFetch, type BranchList } from '../git/gitApi'
import {
  checkAdditionalProviders,
  isProviderReady,
  listAdditionalProviders,
  listProviders,
  refreshProvider,
  type ProviderKind,
  type ProviderModel,
} from '../providers/providerApi'
import type { TerminalPermissionMode } from '../agents/terminalApi'
import {
  columnLabel,
  getProjectWorkflowDefaults,
  previewStart,
  type Column,
  type StartPreview,
  type StartTicketBody,
  type WorkspaceMode,
} from './workflowApi'
import { permissionModesForProvider } from '../agents/terminalPermissions'
import { BaseBranchCombobox, resolveRecommendedBase } from '../git/BaseBranchCombobox'
import { DEFAULT_CHOICE, ModelEffortPicker, type ModelChoice } from '../providers/ModelEffortPicker'
import { ProviderSignIn } from '../providers/ProviderSignIn'

interface ProviderOption {
  kind: ProviderKind
  displayName: string
  models: ProviderModel[]
  modelsUnavailableReason?: string | null
  needsSignIn?: boolean
}

/** Returns true when a preview/start warning can be immediately resolved by switching to a worktree. */
export function needsWorktreeEscapeHatch(message: string): boolean {
  const lower = message.toLowerCase()
  return lower.includes('main working tree has uncommitted changes') || lower.includes('is already working on a local branch')
}

export function defaultSetupPermissionMode(provider: ProviderKind | ''): TerminalPermissionMode {
  return provider === 'claudeCode' ? 'acceptEdits' : 'default'
}

interface Props {
  projectId: string
  ticketId: string
  ticketKey?: string
  busy: boolean
  embedded?: boolean
  compact?: boolean
  previewRefreshKey?: number
  startError?: string | null
  defaultOpenTerminal?: boolean
  targetColumn?: Column
  onStart: (body: StartTicketBody) => Promise<boolean>
  onCancel?: () => void
  onClearStartError?: () => void
}

/**
 * Start form: pick code & review agents (with independent review model/effort), explicit CLI permission mode,
 * workspace mode (worktree vs current folder with escape hatch), editable Title-Case branch name,
 * optional reuse of current/existing branch, and a single searchable BaseBranchCombobox.
 */
export function StartTicketForm({
  projectId,
  ticketId,
  ticketKey,
  busy,
  embedded = false,
  compact = false,
  previewRefreshKey = 0,
  startError = null,
  defaultOpenTerminal,
  targetColumn,
  onStart,
  onCancel,
  onClearStartError,
}: Props) {
  const [providers, setProviders] = useState<ProviderOption[]>([])
  const [reviewProviders, setReviewProviders] = useState<ProviderOption[]>([])
  const [refreshingKind, setRefreshingKind] = useState<ProviderKind | null>(null)
  const [mode, setMode] = useState<WorkspaceMode>('worktree')
  const modeBeforeReuse = useRef<WorkspaceMode>('worktree')
  const [baseBranch, setBaseBranch] = useState('')
  const [baseEdited, setBaseEdited] = useState(false)
  const [branchName, setBranchName] = useState('')
  const [branchEdited, setBranchEdited] = useState(false)
  const [recommendedBranch, setRecommendedBranch] = useState('')
  const [branches, setBranches] = useState<BranchList | null>(null)
  const [fetching, setFetching] = useState(false)
  const [branchError, setBranchError] = useState<string | null>(null)
  const [reuse, setReuse] = useState(false)
  const [code, setCode] = useState<ProviderKind | ''>('')
  const [review, setReview] = useState<ProviderKind | ''>('')
  const [codeProfileId, setCodeProfileId] = useState<string | null>(null)
  const [reviewProfileId, setReviewProfileId] = useState<string | null>(null)
  const [codeChoice, setCodeChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [reviewChoice, setReviewChoice] = useState<ModelChoice>(DEFAULT_CHOICE)
  const [permissionMode, setPermissionMode] = useState<TerminalPermissionMode>('acceptEdits')
  const [openTerminal, setOpenTerminal] = useState<boolean>(defaultOpenTerminal ?? false)
  const [preview, setPreview] = useState<StartPreview | null>(null)
  const [previewError, setPreviewError] = useState<string | null>(null)
  const [agentOptionsOpen, setAgentOptionsOpen] = useState(false)
  const userToggledAgentOptionsRef = useRef(false)
  const userPickedCodeRef = useRef(false)
  const userPickedReviewRef = useRef(false)

  const showTerminalToggle = defaultOpenTerminal !== undefined
  const canOpenInteractiveTerminal = code === 'claudeCode' || code === 'codex'

  useEffect(() => {
    gitBranches(projectId)
      .then(setBranches)
      .catch(() => setBranchError('Could not list branches. Enter a base ref or fetch again.'))
  }, [projectId])

  useEffect(() => {
    let cancelled = false
    Promise.all([
      listProviders().catch(() => []),
      listAdditionalProviders().catch(() => []),
      compact ? getProjectWorkflowDefaults(projectId).catch(() => null) : Promise.resolve(null),
    ])
      .then(([primary, additional, defaults]) => {
        if (cancelled) {
          return
        }

        const installed: ProviderOption[] = (Array.isArray(primary) ? primary : [])
          .filter((p) => p.installed)
          .map((p) => ({
            kind: p.kind,
            displayName: p.displayName,
            needsSignIn: !isProviderReady(p),
            models: Array.isArray(p.models) ? p.models : [],
          }))
        const writeAdditional: ProviderOption[] = (Array.isArray(additional) ? additional : [])
          .filter((a) => a.readyForAsk && a.allowedModes.includes('write') && a.capabilities?.approvalRequests)
          .map((a) => ({
            kind: a.kind,
            displayName: a.name,
            models: Array.isArray(a.models) ? a.models : [],
            modelsUnavailableReason: a.modelsUnavailableReason ?? null,
          }))
        const reviewAdditional: ProviderOption[] = (Array.isArray(additional) ? additional : [])
          .filter((a) => a.readyForAsk && a.capabilities?.readOnly && (a.capabilities?.nativeStructuredOutput || a.capabilities?.approvalRequests))
          .map((a) => ({
            kind: a.kind,
            displayName: a.name,
            models: Array.isArray(a.models) ? a.models : [],
            modelsUnavailableReason: a.modelsUnavailableReason ?? null,
          }))
        const codeOptions = [...installed, ...writeAdditional]
        const reviewOptions = [...installed, ...reviewAdditional]
        setProviders(codeOptions)
        setReviewProviders(reviewOptions)

        const defaultCodeOption = defaults
          ? codeOptions.find((p) => p.kind === defaults.codeProvider && !p.needsSignIn)
          : undefined
        const fallbackCodeOption = installed.find((p) => !p.needsSignIn)
        const resolvedCode = defaultCodeOption?.kind ?? fallbackCodeOption?.kind ?? ''

        if (!userPickedCodeRef.current && resolvedCode) {
          setCode(resolvedCode)
          setPermissionMode(defaultSetupPermissionMode(resolvedCode))

          if (defaultCodeOption && defaults?.codeProfileId) {
            setCodeProfileId(defaults.codeProfileId)
          }
        }

        if (!userPickedReviewRef.current && defaults?.reviewProvider) {
          const validReview = reviewOptions.find((p) => p.kind === defaults.reviewProvider && !p.needsSignIn)

          if (validReview) {
            setReview(validReview.kind)

            if (defaults.reviewProfileId) {
              setReviewProfileId(defaults.reviewProfileId)
            }
          }
        }

        if (compact && !resolvedCode && !userToggledAgentOptionsRef.current) {
          setAgentOptionsOpen(true)
        }
      })
      .catch(() => {
        if (!cancelled) {
          setProviders([])
          setReviewProviders([])

          if (compact && !userToggledAgentOptionsRef.current) {
            setAgentOptionsOpen(true)
          }
        }
      })

    return () => {
      cancelled = true
    }
  }, [projectId, compact])

  const refreshProviderModels = async (kind: ProviderKind) => {
    if (refreshingKind !== null || busy) {
      return
    }

    setRefreshingKind(kind)

    try {
      if (kind === 'geminiCli') {
        const updated = await checkAdditionalProviders()
        const gemini = (Array.isArray(updated) ? updated : []).find((entry) => entry.kind === 'geminiCli')

        if (gemini) {
          const updateList = (prev: ProviderOption[]) =>
            prev.map((p) =>
              p.kind === 'geminiCli'
                ? {
                    ...p,
                    models: Array.isArray(gemini.models) ? gemini.models : [],
                    modelsUnavailableReason: gemini.modelsUnavailableReason ?? null,
                  }
                : p,
            )
          setProviders(updateList)
          setReviewProviders(updateList)
        }
      } else {
        const updated = await refreshProvider(kind)
        const updateList = (prev: ProviderOption[]) =>
          prev.map((p) => (p.kind === updated.kind ? { ...p, models: Array.isArray(updated.models) ? updated.models : [] } : p))
        setProviders(updateList)
        setReviewProviders(updateList)
      }
    } catch {
      // Keep current list on transient refresh failure; user can retry.
    } finally {
      setRefreshingKind(null)
    }
  }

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

  const [lastPreviewBase, setLastPreviewBase] = useState<string | null>(null)
  const branchesRecommendedBase = useMemo(() => resolveRecommendedBase(branches), [branches])
  const recommendedBase = branchesRecommendedBase ?? lastPreviewBase
  const displayedBaseBranch = baseEdited ? baseBranch : (recommendedBase ?? '')
  const effectiveBaseParam = reuse
    ? undefined
    : baseEdited
      ? baseBranch.trim() || undefined
      : branchesRecommendedBase || undefined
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
          baseBranch: effectiveBaseParam,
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

          if (!baseEdited && p.baseBranch) {
            setLastPreviewBase(p.baseBranch)
          }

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
  }, [ticketId, mode, effectiveBaseParam, baseEdited, effectiveBranchParam, reuse, fetching, previewRefreshKey])

  const problems = previewError ? [previewError] : (preview?.problems ?? [])
  const autoReused = useRef(false)

  // A ticket that already has its worktree (moved back to Backlog earlier) just continues in it.
  useEffect(() => {
    if (preview?.canReuse && !reuse && !autoReused.current) {
      autoReused.current = true
      modeBeforeReuse.current = mode
      setPreview(null)
      setReuse(true)
    }
  }, [preview, reuse, mode])

  const switchToWorktree = () => {
    setPreview(null)
    setPreviewError(null)
    setMode('worktree')

    if (reuse && mode === 'localBranch') {
      setReuse(false)
      setBranchName('')
      setBranchEdited(false)
    }

    onClearStartError?.()
  }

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
      modeBeforeReuse.current = mode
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

    setMode(modeBeforeReuse.current)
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

  const handleBaseBranchChange = (nextValue: string) => {
    setPreview(null)

    if (recommendedBase && nextValue.trim() === recommendedBase) {
      setBaseBranch('')
      setBaseEdited(false)
      return
    }

    setBaseBranch(nextValue)
    setBaseEdited(true)
  }

  const handleCodeProviderChange = (nextKind: ProviderKind) => {
    userPickedCodeRef.current = true
    setCode(nextKind)
    setCodeProfileId(null)
    setCodeChoice(DEFAULT_CHOICE)

    if (!review) {
      setReviewChoice(DEFAULT_CHOICE)
    }

    if (nextKind === 'claudeCode' || nextKind === 'codex') {
      setPermissionMode(defaultSetupPermissionMode(nextKind))
    }
  }

  const submit = (e: FormEvent) => {
    e.preventDefault()

    if (!code || !preview || problems.length > 0 || fetching || busy) {
      return
    }

    const launchLiveTerminal = showTerminalToggle && openTerminal && canOpenInteractiveTerminal
    const submittedBase = reuse ? undefined : (displayedBaseBranch.trim() || undefined)

    void onStart({
      workspaceMode: mode,
      baseBranch: submittedBase,
      branchName: effectiveBranchParam,
      reuseExisting: reuse,
      codeProvider: code,
      codeProfileId: codeProfileId ?? undefined,
      reviewProvider: review || undefined,
      reviewProfileId: review ? (reviewProfileId ?? undefined) : undefined,
      codeModel: codeChoice.model || undefined,
      codeEffort: codeChoice.effort || undefined,
      reviewModel: reviewChoice.model || undefined,
      reviewEffort: reviewChoice.effort || undefined,
      openTerminal: launchLiveTerminal ? true : undefined,
      permissionMode: canOpenInteractiveTerminal ? permissionMode : undefined,
      targetColumn: launchLiveTerminal ? (targetColumn ?? 'explain') : undefined,
    })
  }

  const codeProviderEntry = providers.find((p) => p.kind === code)
  const effectiveReviewKind = (review || code) as ProviderKind | ''
  const reviewProviderEntry =
    reviewProviders.find((p) => p.kind === effectiveReviewKind) ?? providers.find((p) => p.kind === effectiveReviewKind)
  const modelSummary =
    codeChoice.model || codeChoice.effort || reviewChoice.model || reviewChoice.effort
      ? 'Custom'
      : 'Defaults (adjust next to Filter later)'
  const permissionOptions = canOpenInteractiveTerminal ? permissionModesForProvider(code) : []
  const selectedPermissionOption = permissionOptions.find((opt) => opt.value === permissionMode) ?? permissionOptions[0]

  const workspaceSummary = reuse ? 'Uses current branch' : `${displayedBaseBranch || preview?.baseBranch || 'Default base'}`
  const worktreeHint =
    mode === 'worktree' && preview?.path
      ? preview.path
      : `<repo>.worktrees\\${ticketKey ?? 'TICKET-KEY'}`
  const currentFolderHint =
    mode === 'localBranch' && preview?.path ? preview.path : 'Works directly in your current repo folder'
  const agentOptionsSummary = (() => {
    if (!code) {
      return 'Select agent'
    }

    const codeLabel = codeProviderEntry?.displayName ?? code
    const reviewLabel = review && review !== code ? (reviewProviderEntry?.displayName ?? review) : null
    const parts = [reviewLabel ? `${codeLabel} → ${reviewLabel}` : codeLabel]

    if (codeChoice.model) {
      parts.push(codeChoice.model)
    }

    return parts.join(' · ')
  })()
  const compactSubmitLabel =
    targetColumn && targetColumn !== 'explain' ? `Start ${columnLabel(targetColumn)}` : 'Start Explain'

  const renderAgentControls = (nestedModelPickers: boolean) => (
    <div className="flex flex-col gap-2">
      <label className="flex items-center justify-between gap-3">
        <span>Code agent</span>
        <select
          value={code}
          onChange={(e) => handleCodeProviderChange(e.target.value as ProviderKind)}
          className="h-9 min-w-44 rounded-input border border-input bg-card px-3 text-[13px] text-foreground"
        >
          {!code && <option value="">No agent ready</option>}
          {providers.map((p) => (
            <option key={p.kind} value={p.kind} disabled={p.needsSignIn}>
              {p.displayName}{p.needsSignIn && ' · Not signed in'}
            </option>
          ))}
        </select>
      </label>
      {providers.filter((p) => p.needsSignIn).map((p) => (
        <ProviderSignIn
          key={p.kind}
          kind={p.kind}
          label={p.displayName}
          onSignedIn={(status) => {
            const updateList = (prev: ProviderOption[]) =>
              prev.map((entry) => (entry.kind === status.kind ? { ...entry, needsSignIn: false, models: status.models } : entry))
            setProviders(updateList)
            setReviewProviders(updateList)

            if (!code) {
              handleCodeProviderChange(status.kind)
            }
          }}
        />
      ))}
      <label className="flex items-center justify-between gap-3">
        <span>Review agent</span>
        <select
          value={review}
          onChange={(e) => {
            userPickedReviewRef.current = true
            setReview(e.target.value as ProviderKind | '')
            setReviewProfileId(null)
            setReviewChoice(DEFAULT_CHOICE)
          }}
          className="h-9 min-w-44 rounded-input border border-input bg-card px-3 text-[13px] text-foreground"
        >
          <option value="">Same as code agent</option>
          {reviewProviders.map((p) => (
            <option key={p.kind} value={p.kind} disabled={p.needsSignIn}>
              {p.displayName}{p.needsSignIn && ' · Not signed in'}
            </option>
          ))}
        </select>
      </label>
      {(code || effectiveReviewKind) &&
        (nestedModelPickers ? (
          <Disclosure title="Model & reasoning" summary={modelSummary}>
            <div className="flex flex-col gap-2.5">
              {code && (
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="text-[12px] text-muted-foreground">Code agent</span>
                  <div className="flex flex-wrap items-center gap-2">
                    <ModelEffortPicker
                      idPrefix={`start-${ticketId}-code`}
                      providerKind={code}
                      models={codeProviderEntry?.models ?? []}
                      unavailableReason={codeProviderEntry?.modelsUnavailableReason}
                      value={codeChoice}
                      disabled={busy}
                      refreshing={refreshingKind === code}
                      onRefresh={() => void refreshProviderModels(code)}
                      onChange={setCodeChoice}
                    />
                  </div>
                </div>
              )}
              {effectiveReviewKind && (
                <div className="flex flex-wrap items-center justify-between gap-2">
                  <span className="text-[12px] text-muted-foreground">Review agent</span>
                  <div className="flex flex-wrap items-center gap-2">
                    <ModelEffortPicker
                      idPrefix={`start-${ticketId}-review`}
                      providerKind={effectiveReviewKind}
                      models={reviewProviderEntry?.models ?? []}
                      unavailableReason={reviewProviderEntry?.modelsUnavailableReason}
                      value={reviewChoice}
                      disabled={busy}
                      refreshing={refreshingKind === effectiveReviewKind}
                      onRefresh={() => void refreshProviderModels(effectiveReviewKind)}
                      onChange={setReviewChoice}
                    />
                  </div>
                </div>
              )}
            </div>
          </Disclosure>
        ) : (
          <div className="flex flex-col gap-2 border-t border-border/60 pt-2">
            {code && (
              <div className="flex flex-col gap-1.5">
                <span className="text-[12px] font-medium text-muted-foreground">Code model</span>
                <div className="flex flex-wrap items-center gap-2">
                  <ModelEffortPicker
                    idPrefix={`start-${ticketId}-code`}
                    providerKind={code}
                    models={codeProviderEntry?.models ?? []}
                    unavailableReason={codeProviderEntry?.modelsUnavailableReason}
                    value={codeChoice}
                    disabled={busy}
                    refreshing={refreshingKind === code}
                    onRefresh={() => void refreshProviderModels(code)}
                    onChange={setCodeChoice}
                  />
                </div>
              </div>
            )}
            {effectiveReviewKind && (
              <div className="flex flex-col gap-1.5">
                <span className="text-[12px] font-medium text-muted-foreground">Review model</span>
                <div className="flex flex-wrap items-center gap-2">
                  <ModelEffortPicker
                    idPrefix={`start-${ticketId}-review`}
                    providerKind={effectiveReviewKind}
                    models={reviewProviderEntry?.models ?? []}
                    unavailableReason={reviewProviderEntry?.modelsUnavailableReason}
                    value={reviewChoice}
                    disabled={busy}
                    refreshing={refreshingKind === effectiveReviewKind}
                    onRefresh={() => void refreshProviderModels(effectiveReviewKind)}
                    onChange={setReviewChoice}
                  />
                </div>
              </div>
            )}
          </div>
        ))}

      {canOpenInteractiveTerminal && permissionOptions.length > 0 && (
        <div className="mt-1 flex flex-col gap-1 border-t border-border/60 pt-2">
          <label htmlFor={`start-${ticketId}-permission`} className="flex items-center justify-between gap-3">
            <span>CLI permission mode</span>
            <select
              id={`start-${ticketId}-permission`}
              value={permissionMode}
              disabled={busy}
              onChange={(e) => setPermissionMode(e.target.value as TerminalPermissionMode)}
              className="h-9 min-w-44 rounded-input border border-input bg-card px-3 text-[13px] text-foreground disabled:opacity-50"
            >
              {permissionOptions.map((opt) => (
                <option key={opt.value} value={opt.value}>
                  {opt.label}
                </option>
              ))}
            </select>
          </label>
          {selectedPermissionOption && (
            <p className="text-right text-[12px] text-muted-foreground">{selectedPermissionOption.hint}</p>
          )}
        </div>
      )}
    </div>
  )

  const compactFormContent = (
    <form onSubmit={submit} aria-label="Start ticket" className="flex flex-col gap-3 text-[13px]">
      {startError && (
        <div role="alert" className="flex flex-wrap items-center gap-2 text-[12.5px] text-danger">
          <p className="flex min-w-0 flex-1 items-start gap-1.5">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>
              <InlineCodeText text={startError} />
            </span>
          </p>
          {needsWorktreeEscapeHatch(startError) && (
            <Button variant="secondary" disabled={busy} onClick={switchToWorktree} className="h-7 shrink-0 px-2.5 text-[12px]">
              Use a worktree instead
            </Button>
          )}
        </div>
      )}

      {/* 1. Compact Workspace selector: Worktree vs Local branch */}
      <fieldset className="flex flex-col gap-1.5">
        <legend className="mb-1 text-[12.5px] font-semibold text-muted-foreground">Workspace</legend>
        <div className="grid grid-cols-2 gap-2">
          <button
            type="button"
            disabled={busy}
            aria-pressed={mode === 'worktree'}
            onClick={() => handleModeChange('worktree')}
            className={`flex cursor-pointer flex-col items-start gap-0.5 rounded-card border px-3 py-2 text-left transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-50 ${
              mode === 'worktree'
                ? 'border-primary bg-surface text-foreground ring-1 ring-primary/30'
                : 'border-border bg-card text-foreground hover:bg-muted/50'
            }`}
          >
            <span className="inline-flex items-center gap-1.5 text-[13px] font-medium">
              <FolderGit2 aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
              <span>Worktree</span>
            </span>
            <span className="text-[12px] text-muted-foreground">Isolated folder · recommended</span>
          </button>

          <button
            type="button"
            disabled={busy}
            aria-pressed={mode === 'localBranch'}
            onClick={() => handleModeChange('localBranch')}
            className={`flex cursor-pointer flex-col items-start gap-0.5 rounded-card border px-3 py-2 text-left transition-colors duration-150 disabled:cursor-not-allowed disabled:opacity-50 ${
              mode === 'localBranch'
                ? 'border-primary bg-surface text-foreground ring-1 ring-primary/30'
                : 'border-border bg-card text-foreground hover:bg-muted/50'
            }`}
          >
            <span className="inline-flex items-center gap-1.5 text-[13px] font-medium">
              <Folder aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
              <span>Local branch</span>
            </span>
            <span className="text-[12px] text-muted-foreground">Current repo folder</span>
          </button>
        </div>

        {mode === 'localBranch' && (
          <p className="flex items-center gap-1.5 text-[12px] text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Writes directly in your current repo folder.</span>
          </p>
        )}
      </fieldset>

      {/* 2. Compact Branch selector: Base branch (or Existing local branch) + Branch name + Use existing branch */}
      <div aria-label="Branch options" className="flex flex-col gap-2.5 rounded-card border border-border bg-surface p-3">
        {reuse ? (
          <label className="flex flex-col gap-1 text-[12px] font-medium text-muted-foreground">
            <span>Existing local branch</span>
            <select
              aria-label="Existing local branch"
              value={localBranchNames.includes(displayedBranch) ? displayedBranch : ''}
              disabled={busy}
              onChange={(e) => handleLocalBranchSelect(e.target.value)}
              className={`${FIELD_INPUT_CLASS} h-8 w-full font-mono text-[12px]`}
            >
              <option value="">Choose a local branch…</option>
              {localBranchNames.map((name) => (
                <option key={name} value={name}>
                  {name === currentRepoBranch ? `${name} (current)` : name}
                </option>
              ))}
            </select>
          </label>
        ) : (
          <BaseBranchCombobox
            id={`start-${ticketId}-base`}
            label="Base branch"
            compact
            value={displayedBaseBranch}
            recommendedBase={recommendedBase}
            branches={branches}
            disabled={busy}
            fetching={fetching}
            error={branchError}
            onChange={handleBaseBranchChange}
            onFetch={fetchBranches}
          />
        )}

        <div className="flex flex-col gap-1">
          <div className="flex items-center justify-between gap-2">
            <label htmlFor={`start-${ticketId}-branch`} className="inline-flex items-center gap-1.5 text-[12px] font-medium text-muted-foreground">
              <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Branch name</span>
            </label>
            <div className="flex items-center gap-2 text-[12px]">
              {preview?.branchExists && <span className="rounded-pill bg-muted px-2 py-0.5 text-muted-foreground">exists</span>}
              {!preview && !previewError && <span className="text-muted-foreground">Checking…</span>}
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
            placeholder={recommendedBranch || 'Recommended branch name'}
            onChange={(e) => {
              setPreview(null)
              setBranchName(e.target.value)
              setBranchEdited(true)
            }}
            className={`${FIELD_INPUT_CLASS} h-8 font-mono text-[12px]`}
          />
        </div>

        <label className="flex cursor-pointer items-center gap-2 text-[12.5px] text-foreground">
          <input
            type="checkbox"
            checked={reuse}
            disabled={busy}
            onChange={(e) => handleReuseChange(e.target.checked)}
          />
          <span>Use existing branch</span>
        </label>
      </div>

      {/* 3. Collapsed 1-line Agent & options disclosure (auto-expands if no ready provider) */}
      <Disclosure
        title="Agent & options"
        summary={agentOptionsSummary}
        open={agentOptionsOpen}
        onOpenChange={(next) => {
          userToggledAgentOptionsRef.current = true
          setAgentOptionsOpen(next)
        }}
      >
        <div className="flex flex-col gap-3">
          {renderAgentControls(false)}
          {showTerminalToggle && (
            <label className="flex cursor-pointer items-start gap-2 border-t border-border/60 pt-2 text-[12.5px]">
              <input
                type="checkbox"
                checked={openTerminal && canOpenInteractiveTerminal}
                disabled={busy || !canOpenInteractiveTerminal}
                onChange={(e) => setOpenTerminal(e.target.checked)}
                className="mt-0.5 shrink-0"
              />
              <span className="inline-flex items-center gap-1.5 font-medium text-foreground">
                <Terminal aria-hidden="true" className="size-3.5 text-primary" />
                <span>Open live interactive terminal</span>
              </span>
            </label>
          )}
        </div>
      </Disclosure>

      {problems.length > 0 && (
        <ul role="alert" className="flex flex-col gap-1.5 text-[12px] text-warning">
          {problems.map((p) => (
            <li key={p} className="flex flex-wrap items-center gap-2">
              <span className="flex min-w-0 flex-1 items-start gap-1.5">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
                <span>{p}</span>
              </span>
              {needsWorktreeEscapeHatch(p) && (
                <Button variant="secondary" disabled={busy} onClick={switchToWorktree} className="h-7 shrink-0 px-2.5 text-[12px]">
                  Use a worktree instead
                </Button>
              )}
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
          {compactSubmitLabel}
        </Button>
      </div>
    </form>
  )

  const formContent = compact ? compactFormContent : (
    <form onSubmit={submit} aria-label="Start ticket" className="flex flex-col gap-3.5 text-[13px]">
      {startError && (
        <div role="alert" className="flex flex-wrap items-center gap-2 text-[12.5px] text-danger">
          <p className="flex min-w-0 flex-1 items-start gap-1.5">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>
              <InlineCodeText text={startError} />
            </span>
          </p>
          {needsWorktreeEscapeHatch(startError) && (
            <Button variant="secondary" disabled={busy} onClick={switchToWorktree} className="h-7 shrink-0 px-2.5 text-[12px]">
              Use a worktree instead
            </Button>
          )}
        </div>
      )}
      <p className="text-muted-foreground">Choose the agent, workspace, and branch. Nothing is committed or pushed until you click.</p>

      <fieldset className="flex flex-col gap-2">
        <legend className="mb-1 text-[13px] font-semibold text-muted-foreground">Agents</legend>
        {renderAgentControls(true)}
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
          {reuse ? (
            <p className="rounded-card border border-border bg-surface px-3 py-2 text-[12.5px] text-muted-foreground">
              Uses the branch as it is
            </p>
          ) : (
            <BaseBranchCombobox
              id={`start-${ticketId}-base`}
              label="Base branch"
              value={displayedBaseBranch}
              recommendedBase={recommendedBase}
              branches={branches}
              disabled={busy}
              fetching={fetching}
              error={branchError}
              onChange={handleBaseBranchChange}
              onFetch={fetchBranches}
            />
          )}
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
        <ul role="alert" className="flex flex-col gap-1.5 text-[12px] text-warning">
          {problems.map((p) => (
            <li key={p} className="flex flex-wrap items-center gap-2">
              <span className="flex min-w-0 flex-1 items-start gap-1.5">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
                <span>{p}</span>
              </span>
              {needsWorktreeEscapeHatch(p) && (
                <Button variant="secondary" disabled={busy} onClick={switchToWorktree} className="h-7 shrink-0 px-2.5 text-[12px]">
                  Use a worktree instead
                </Button>
              )}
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
