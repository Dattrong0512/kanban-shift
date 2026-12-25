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
  refreshProvider,
  type ProviderKind,
} from '../providers/providerApi'
import {
  APPROVAL_MODES,
  listProjectApprovalModes,
  setProjectApprovalMode,
  supportedApprovalModesFor,
  type ApprovalMode,
  type ProjectApprovalModes,
} from '../agents/approvals'
import { FullAccessConfirmDialog } from '../../shared/ui/FullAccessConfirmDialog'
import { apiErrorMessage } from '../../lib/api'
import {
  columnLabel,
  getProjectTeam,
  getProjectWorkflowDefaults,
  previewStart,
  type Column,
  type StartPreview,
  type StartTicketBody,
  type Team,
  type WorkspaceMode,
  stepsBetween,
} from './workflowApi'
import { terminalPermissionFor } from '../agents/terminalPermissions'
import { BaseBranchCombobox, resolveRecommendedBase } from '../git/BaseBranchCombobox'
import { DEFAULT_CHOICE, type ModelChoice } from '../providers/ModelEffortPicker'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { StepTeamSection } from './StepTeamSection'
import {
  agentCountSummary,
  createDefaultTeam,
  defaultEffortForModel,
  loadTeamProviders,
  normalizeTeam,
  resolveEffectiveModel,
  resolveEffortForModel,
  type ProviderOption,
} from './teamState'
import { TeamSummaryFooter, VerificationSummary } from './TeamSummary'

/** Returns true when a preview/start warning can be immediately resolved by switching to a worktree. */
export function needsWorktreeEscapeHatch(message: string): boolean {
  const lower = message.toLowerCase()
  return lower.includes('main working tree has uncommitted changes') || lower.includes('is already working on a local branch')
}

/** Implementation starts with Full access, unless the project saved another level for the provider (D15). */
function startApprovalLevel(
  provider: ProviderKind | '',
  picked: ApprovalMode | null,
  saved: ProjectApprovalModes | null,
  levels: readonly ApprovalMode[],
): ApprovalMode | null {
  const row = saved?.providers?.find((p) => p.provider === provider)
  const wanted = picked ?? (row?.updatedAt ? row.approvalMode : 'fullAccess')
  return levels.includes(wanted) ? wanted : (levels[0] ?? null)
}

interface Props {
  projectId: string
  ticketId: string
  busy: boolean
  embedded?: boolean
  previewRefreshKey?: number
  startError?: string | null
  defaultOpenTerminal?: boolean
  targetColumn?: Column
  onStart: (body: StartTicketBody) => Promise<boolean>
  onCancel?: () => void
  onClearStartError?: () => void
}

/**
 * Start form: workspace mode, branch options, and Agent & options (Implementation & Code Review
 * single/multi-agent teams, Verification summary, collapsed Advanced options, and agent count summary).
 */
export function StartTicketForm({
  projectId,
  ticketId,
  busy,
  embedded = false,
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
  const [team, setTeam] = useState<Team>(() => createDefaultTeam())
  const [approvals, setApprovals] = useState<ProjectApprovalModes | null>(null)
  const [pickedLevel, setPickedLevel] = useState<ApprovalMode | null>(null)
  const [confirmingAccess, setConfirmingAccess] = useState(false)
  const [savingAccess, setSavingAccess] = useState(false)
  const [accessError, setAccessError] = useState<string | null>(null)
  const [openTerminal, setOpenTerminal] = useState<boolean>(defaultOpenTerminal ?? false)
  const [preview, setPreview] = useState<StartPreview | null>(null)
  const [previewError, setPreviewError] = useState<string | null>(null)
  const [agentOptionsOpen, setAgentOptionsOpen] = useState(false)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const userToggledAgentOptionsRef = useRef(false)
  const userPickedCodeRef = useRef(false)
  const userPickedReviewRef = useRef(false)
  const userEditedTeamRef = useRef(false)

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
      loadTeamProviders(),
      getProjectWorkflowDefaults(projectId).catch(() => null),
      getProjectTeam(projectId).catch(() => null),
      listProjectApprovalModes(projectId).catch(() => null),
    ])
      .then(([{ codeProviders, reviewProviders: reviewList }, defaults, projectTeam, savedApprovals]) => {
        if (cancelled) {
          return
        }

        setApprovals(Array.isArray(savedApprovals?.providers) ? savedApprovals : null)
        setProviders(codeProviders)
        setReviewProviders(reviewList)

        if (!userEditedTeamRef.current && projectTeam) {
          setTeam(normalizeTeam(projectTeam))
        }

        const defaultCodeOption = defaults
          ? codeProviders.find((p) => p.kind === defaults.codeProvider && !p.needsSignIn)
          : undefined
        const fallbackCodeOption = codeProviders.find((p) => !p.needsSignIn)
        const resolvedCode = defaultCodeOption?.kind ?? fallbackCodeOption?.kind ?? ''

        if (!userPickedCodeRef.current && resolvedCode) {
          setCode(resolvedCode)

          const resolvedEntry = codeProviders.find((p) => p.kind === resolvedCode)
          const defaultModel = resolvedEntry ? resolveEffectiveModel(resolvedEntry.models, '') : undefined
          setCodeChoice({ model: '', effort: defaultEffortForModel(defaultModel) })

          if (defaultCodeOption && defaults?.codeProfileId) {
            setCodeProfileId(defaults.codeProfileId)
          }
        }

        if (!userPickedReviewRef.current) {
          const validReview = defaults?.reviewProvider
            ? reviewList.find((p) => p.kind === defaults.reviewProvider && !p.needsSignIn)
            : undefined

          if (validReview) {
            setReview(validReview.kind)
            const defaultModel = resolveEffectiveModel(validReview.models, '')
            setReviewChoice({ model: '', effort: defaultEffortForModel(defaultModel) })

            if (defaults?.reviewProfileId) {
              setReviewProfileId(defaults.reviewProfileId)
            }
          } else if (resolvedCode) {
            const fallbackReview =
              reviewList.find((p) => p.kind === resolvedCode) ?? codeProviders.find((p) => p.kind === resolvedCode)
            const defaultModel = fallbackReview ? resolveEffectiveModel(fallbackReview.models, '') : undefined
            setReviewChoice({ model: '', effort: defaultEffortForModel(defaultModel) })
          }
        }

        if (!resolvedCode && !userToggledAgentOptionsRef.current) {
          setAgentOptionsOpen(true)
        }
      })
      .catch(() => {
        if (!cancelled) {
          setProviders([])
          setReviewProviders([])

          if (!userToggledAgentOptionsRef.current) {
            setAgentOptionsOpen(true)
          }
        }
      })

    return () => {
      cancelled = true
    }
  }, [projectId])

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

    const nextEntry = providers.find((p) => p.kind === nextKind)
    const nextModel = nextEntry ? resolveEffectiveModel(nextEntry.models, '') : undefined
    const nextEffort = defaultEffortForModel(nextModel)
    setCodeChoice({ model: '', effort: nextEffort })

    if (!review) {
      const reviewEntry = reviewProviders.find((p) => p.kind === nextKind) ?? nextEntry
      const reviewDefaultModel = reviewEntry ? resolveEffectiveModel(reviewEntry.models, '') : undefined
      setReviewChoice({ model: '', effort: defaultEffortForModel(reviewDefaultModel) })
    }
  }

  const handleReviewProviderChange = (nextKind: ProviderKind) => {
    userPickedReviewRef.current = true
    setReview(nextKind)
    setReviewProfileId(null)

    const nextEntry = reviewProviders.find((p) => p.kind === nextKind) ?? providers.find((p) => p.kind === nextKind)
    const nextModel = nextEntry ? resolveEffectiveModel(nextEntry.models, '') : undefined
    setReviewChoice({ model: '', effort: defaultEffortForModel(nextModel) })
  }

  const codeProviderEntry = providers.find((p) => p.kind === code)
  const effectiveReviewKind = (review || code) as ProviderKind | ''
  const reviewProviderEntry =
    reviewProviders.find((p) => p.kind === effectiveReviewKind) ?? providers.find((p) => p.kind === effectiveReviewKind)

  const resolvedCodeEffort = resolveEffortForModel(
    codeProviderEntry ? resolveEffectiveModel(codeProviderEntry.models, codeChoice.model) : undefined,
    codeChoice.effort,
  )
  const resolvedReviewEffort = resolveEffortForModel(
    reviewProviderEntry ? resolveEffectiveModel(reviewProviderEntry.models, reviewChoice.model) : undefined,
    reviewChoice.effort,
  )

  const skipped = targetColumn ? stepsBetween('backlog', targetColumn) : []

  const approvalLevels = code ? supportedApprovalModesFor(code, approvals).filter((level) => level !== 'readOnly') : []
  const approvalLevel = startApprovalLevel(code, pickedLevel, approvals, approvalLevels)

  const submit = (e: FormEvent) => {
    e.preventDefault()

    if (approvalLevel === 'fullAccess' && !approvals?.fullAccessConfirmed) {
      setAccessError(null)
      setConfirmingAccess(true)
      return
    }

    start()
  }

  const enableFullAccess = async () => {
    if (!code) {
      return
    }

    setSavingAccess(true)

    try {
      setApprovals(await setProjectApprovalMode(projectId, code, 'fullAccess', true))
      setConfirmingAccess(false)
      start()
    } catch (e) {
      setConfirmingAccess(false)
      setAccessError(apiErrorMessage(e, 'Could not enable Full access.'))
    } finally {
      setSavingAccess(false)
    }
  }

  // Without Full access, the user picks another level before the ticket starts.
  const declineFullAccess = () => {
    setConfirmingAccess(false)
    setAgentOptionsOpen(true)
    setAdvancedOpen(true)
  }

  const start = () => {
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
      codeEffort: resolvedCodeEffort || undefined,
      reviewModel: reviewChoice.model || undefined,
      reviewEffort: resolvedReviewEffort || undefined,
      openTerminal: launchLiveTerminal ? true : undefined,
      permissionMode: canOpenInteractiveTerminal && approvalLevel ? terminalPermissionFor(code, approvalLevel) : undefined,
      approvalMode: approvalLevel ?? undefined,
      targetColumn: launchLiveTerminal || skipped.length > 0 ? (targetColumn ?? 'explain') : undefined,
      skip: skipped.length > 0 ? true : undefined,
      team,
    })
  }

  const hasAdvancedOptions = approvalLevel !== null || showTerminalToggle

  const agentOptionsSummary = (() => {
    if (!code) {
      return 'Select agent'
    }

    const codeLabel = codeProviderEntry?.displayName ?? code
    const reviewLabel = review && review !== code ? (reviewProviderEntry?.displayName ?? review) : null
    const parts = [reviewLabel ? `${codeLabel} → ${reviewLabel}` : codeLabel]

    if (team.implementation.mode === 'multi' || team.codeReview.mode === 'multi') {
      parts.push(agentCountSummary(team.implementation, 'code'))
      parts.push(agentCountSummary(team.codeReview, 'review'))
    } else if (codeChoice.model) {
      parts.push(codeChoice.model)
    }

    return parts.join(' · ')
  })()

  const submitLabel =
    targetColumn && targetColumn !== 'explain' ? `Start ${columnLabel(targetColumn)}` : 'Start Explain'

  const formContent = (
    <form onSubmit={submit} aria-label="Start ticket" className="flex flex-col gap-3 text-ui">
      {startError && (
        <div role="alert" className="flex flex-wrap items-center gap-2 text-meta text-danger">
          <p className="flex min-w-0 flex-1 items-start gap-1.5">
            <XCircle aria-hidden="true" className="mt-0.5 size-4 shrink-0" />
            <span>
              <InlineCodeText text={startError} />
            </span>
          </p>
          {needsWorktreeEscapeHatch(startError) && (
            <Button variant="secondary" disabled={busy} onClick={switchToWorktree} className="h-7 shrink-0 px-2.5 text-meta">
              Use a worktree instead
            </Button>
          )}
        </div>
      )}

      {/* 1. Workspace: Worktree or Local branch */}
      <fieldset className="flex flex-col gap-1.5">
        <legend className="mb-1 text-meta font-semibold text-muted-foreground">Workspace</legend>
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
            <span className="inline-flex items-center gap-1.5 text-ui font-medium">
              <FolderGit2 aria-hidden="true" className="size-3.5 shrink-0 text-primary" />
              <span>Worktree</span>
            </span>
            <span className="text-meta text-muted-foreground">Isolated folder · recommended</span>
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
            <span className="inline-flex items-center gap-1.5 text-ui font-medium">
              <Folder aria-hidden="true" className="size-3.5 shrink-0 text-muted-foreground" />
              <span>Local branch</span>
            </span>
            <span className="text-meta text-muted-foreground">Current repo folder</span>
          </button>
        </div>

        {mode === 'localBranch' && (
          <p className="flex items-center gap-1.5 text-meta text-warning">
            <AlertTriangle aria-hidden="true" className="size-3.5 shrink-0" />
            <span>Writes directly in your current repo folder.</span>
          </p>
        )}
      </fieldset>

      {/* 2. Branch: Base branch (or Existing local branch) + Branch name + Use existing branch */}
      <div aria-label="Branch options" className="flex flex-col gap-2.5 rounded-card border border-border bg-surface p-3">
        {reuse ? (
          <label className="flex flex-col gap-1 text-meta font-medium text-muted-foreground">
            <span>Existing local branch</span>
            <select
              aria-label="Existing local branch"
              value={localBranchNames.includes(displayedBranch) ? displayedBranch : ''}
              disabled={busy}
              onChange={(e) => handleLocalBranchSelect(e.target.value)}
              className={`${FIELD_INPUT_CLASS} h-8 w-full font-mono text-code`}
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
            <label htmlFor={`start-${ticketId}-branch`} className="inline-flex items-center gap-1.5 text-meta font-medium text-muted-foreground">
              <GitBranch aria-hidden="true" className="size-3.5 shrink-0" />
              <span>Branch name</span>
            </label>
            <div className="flex items-center gap-2 text-meta">
              {preview?.branchExists && <span className="rounded-pill bg-muted px-2 py-0.5 text-muted-foreground">exists</span>}
              {!preview && !previewError && <span className="text-muted-foreground">Checking…</span>}
              {branchEdited && recommendedBranch && branchName !== recommendedBranch && (
                <button
                  type="button"
                  onClick={resetBranchToRecommended}
                  className="inline-flex cursor-pointer items-center gap-1 text-meta text-link hover:underline"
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
            className={`${FIELD_INPUT_CLASS} h-8 font-mono text-code`}
          />
        </div>

        <label className="flex cursor-pointer items-center gap-2 text-meta text-foreground">
          <input
            type="checkbox"
            checked={reuse}
            disabled={busy}
            onChange={(e) => handleReuseChange(e.target.checked)}
          />
          <span>Use existing branch</span>
        </label>
      </div>

      {/* 3. Collapsed Agent & options disclosure (auto-expands if no ready provider) */}
      <Disclosure
        title="Agent & options"
        summary={agentOptionsSummary}
        open={agentOptionsOpen}
        onOpenChange={(next) => {
          userToggledAgentOptionsRef.current = true
          setAgentOptionsOpen(next)
        }}
        className="bg-card"
      >
        <div className="flex flex-col gap-4">
          <StepTeamSection
            kind="implementation"
            idPrefix={`start-${ticketId}-impl`}
            team={team.implementation}
            providers={providers}
            disabled={busy}
            onTeamChange={(implementation) => {
              userEditedTeamRef.current = true
              setTeam((prev) => ({ ...prev, implementation }))
            }}
            primary={{
              provider: code,
              model: codeChoice.model,
              effort: resolvedCodeEffort,
              refreshing: refreshingKind === code,
              onRefreshModels: (kind) => void refreshProviderModels(kind),
              onProviderChange: handleCodeProviderChange,
              onModelChange: (model, effort) => setCodeChoice({ model, effort }),
              onEffortChange: (effort) => setCodeChoice((prev) => ({ ...prev, effort })),
            }}
          />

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

          <div className="border-t border-border pt-4">
            <StepTeamSection
              kind="codeReview"
              idPrefix={`start-${ticketId}-review`}
              team={team.codeReview}
              providers={reviewProviders}
              disabled={busy}
              onTeamChange={(codeReview) => {
                userEditedTeamRef.current = true
                setTeam((prev) => ({ ...prev, codeReview }))
              }}
              primary={{
                provider: effectiveReviewKind,
                model: reviewChoice.model,
                effort: resolvedReviewEffort,
                refreshing: refreshingKind === effectiveReviewKind,
                onRefreshModels: (kind) => void refreshProviderModels(kind),
                onProviderChange: handleReviewProviderChange,
                onModelChange: (model, effort) => setReviewChoice({ model, effort }),
                onEffortChange: (effort) => setReviewChoice((prev) => ({ ...prev, effort })),
              }}
            />
          </div>

          <div className="border-t border-border pt-4">
            <VerificationSummary />
          </div>

          {hasAdvancedOptions && (
            <div className="border-t border-border pt-3">
              <Disclosure
                title="Advanced options"
                open={advancedOpen}
                onOpenChange={setAdvancedOpen}
                className="border-0 bg-transparent"
              >
                <div className="flex flex-col gap-3">
                  {approvalLevel && (
                    <div className="flex flex-col gap-1">
                      <label htmlFor={`start-${ticketId}-permission`} className="text-meta font-medium text-muted-foreground">
                        Implementation permissions
                      </label>
                      <select
                        id={`start-${ticketId}-permission`}
                        value={approvalLevel}
                        disabled={busy}
                        onChange={(e) => setPickedLevel(e.target.value as ApprovalMode)}
                        className="h-9 w-full rounded-pill border border-input bg-card px-3 text-ui text-foreground disabled:opacity-50"
                      >
                        {approvalLevels.map((level) => (
                          <option key={level} value={level}>
                            {APPROVAL_MODES[level].label}
                          </option>
                        ))}
                      </select>
                      <p className="text-meta text-muted-foreground">
                        {APPROVAL_MODES[approvalLevel].help} Explain, Plan and Code Review are read-only.
                      </p>
                    </div>
                  )}

                  {showTerminalToggle && (
                    <label className="flex cursor-pointer items-start gap-2 text-meta">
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
            </div>
          )}

          <TeamSummaryFooter team={team} />
        </div>
      </Disclosure>

      {problems.length > 0 && (
        <ul role="alert" className="flex flex-col gap-1.5 text-meta text-warning">
          {problems.map((p) => (
            <li key={p} className="flex flex-wrap items-center gap-2">
              <span className="flex min-w-0 flex-1 items-start gap-1.5">
                <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
                <span>{p}</span>
              </span>
              {needsWorktreeEscapeHatch(p) && (
                <Button variant="secondary" disabled={busy} onClick={switchToWorktree} className="h-7 shrink-0 px-2.5 text-meta">
                  Use a worktree instead
                </Button>
              )}
            </li>
          ))}
        </ul>
      )}

      {skipped.length > 0 && (
        <p className="flex items-start gap-1.5 text-meta text-warning">
          <AlertTriangle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
          <span>This skips {skipped.map(columnLabel).join(', ')}.</span>
        </p>
      )}

      {accessError && (
        <p role="alert" className="flex items-start gap-1.5 text-meta text-danger">
          <XCircle aria-hidden="true" className="mt-0.5 size-3.5 shrink-0" />
          <span>{accessError}</span>
        </p>
      )}

      <FullAccessConfirmDialog
        open={confirmingAccess}
        busy={savingAccess}
        onCancel={declineFullAccess}
        onConfirm={() => void enableFullAccess()}
      />

      <div className="flex items-center justify-end gap-2 pt-1">
        {onCancel && (
          <Button variant="ghost" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
        )}
        <Button variant="primary" type="submit" disabled={busy || !code || !preview || fetching || problems.length > 0}>
          {busy ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <Play aria-hidden="true" className="size-4" />}
          {submitLabel}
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
