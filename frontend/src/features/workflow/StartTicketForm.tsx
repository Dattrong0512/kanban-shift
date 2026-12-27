import { useEffect, useRef, useState, type FormEvent } from 'react'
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
import { DEFAULT_CHOICE, formatModelName, type ModelChoice } from '../providers/ModelEffortPicker'
import { ProviderSignIn } from '../providers/ProviderSignIn'
import { VerificationSettingsDialog } from '../testing/VerificationSettingsDialog'
import { useFormalState } from '../testing/verificationState'
import { StepTeamSection } from './StepTeamSection'
import {
  agentCountSummary,
  createDefaultTeam,
  defaultEffortForModel,
  loadTeamProviders,
  normalizeTeam,
  resolveEffectiveModel,
  resolveEffortForModel,
  savedChoice,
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
  defaultOpenTerminal = true,
  targetColumn,
  onStart,
  onCancel,
  onClearStartError,
}: Props) {
  const [providers, setProviders] = useState<ProviderOption[]>([])
  const [reviewProviders, setReviewProviders] = useState<ProviderOption[]>([])
  const [refreshingKind, setRefreshingKind] = useState<ProviderKind | null>(null)
  const [modelRefreshError, setModelRefreshError] = useState<string | null>(null)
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
  const [openTerminal, setOpenTerminal] = useState(defaultOpenTerminal)
  const [preview, setPreview] = useState<StartPreview | null>(null)
  const [previewError, setPreviewError] = useState<string | null>(null)
  const [agentOptionsOpen, setAgentOptionsOpen] = useState(embedded)
  const [advancedOpen, setAdvancedOpen] = useState(false)
  const [verificationSettings, setVerificationSettings] = useState<'formal' | 'evidence' | null>(null)
  const userToggledAgentOptionsRef = useRef(false)
  const userPickedCodeRef = useRef(false)
  const userPickedReviewRef = useRef(false)
  const userEditedTeamRef = useRef(false)

  const canOpenInteractiveTerminal = code === 'claudeCode' || code === 'codex'
  const formalState = useFormalState(projectId, ticketId, null, null, verificationSettings === 'formal')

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

          if (defaultCodeOption) {
            setCodeChoice(savedChoice(defaultCodeOption, defaults?.codeModel, defaults?.codeEffort))
            setCodeProfileId(defaults?.codeProfileId ?? null)
          } else {
            setCodeChoice(savedChoice(fallbackCodeOption))
          }
        }

        if (!userPickedReviewRef.current) {
          const validReview = defaults?.reviewProvider
            ? reviewList.find((p) => p.kind === defaults.reviewProvider && !p.needsSignIn)
            : undefined

          if (validReview) {
            setReview(validReview.kind)
            setReviewChoice(savedChoice(validReview, defaults?.reviewModel, defaults?.reviewEffort))
            setReviewProfileId(defaults?.reviewProfileId ?? null)
          } else if (resolvedCode) {
            const sameAgent =
              reviewList.find((p) => p.kind === resolvedCode) ?? codeProviders.find((p) => p.kind === resolvedCode)
            // Saved without a review provider: the values belong to the provider of the implementation.
            const saved = defaultCodeOption && !defaults?.reviewProvider ? defaults : null
            setReviewChoice(savedChoice(sameAgent, saved?.reviewModel, saved?.reviewEffort))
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
    setModelRefreshError(null)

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
        } else {
          setModelRefreshError('Could not refresh the Gemini model list.')
        }
      } else {
        const updated = await refreshProvider(kind)
        const updateList = (prev: ProviderOption[]) =>
          prev.map((p) =>
            p.kind === updated.kind
              ? { ...p, models: Array.isArray(updated.models) ? updated.models : [], modelNotice: updated.modelNotice ?? null }
              : p,
          )
        setProviders(updateList)
        setReviewProviders(updateList)
      }
    } catch (e) {
      setModelRefreshError(apiErrorMessage(e, 'Could not refresh the model list.'))
    } finally {
      setRefreshingKind(null)
    }
  }

  const currentRepoBranch = branches?.current ?? branches?.local?.find((b) => b.isCurrent)?.name ?? ''
  const localBranchNames = branches?.local?.map((b) => b.name) ?? []

  const fetchBranches = async () => {
    setFetching(true)
    setBranchError(null)
    setPreview(null)

    try {
      await gitFetch(projectId)
    } catch (e) {
      setBranchError(e instanceof Error ? e.message : 'Fetch failed.')
    }

    try {
      setBranches(await gitBranches(projectId))
    } catch (e) {
      setBranchError(apiErrorMessage(e, 'Could not list branches.'))
    } finally {
      setFetching(false)
    }
  }

  const branchesRecommendedBase = resolveRecommendedBase(branches)
  const recommendedBase = !baseEdited && preview ? preview.baseBranch : branchesRecommendedBase
  const displayedBaseBranch = baseEdited ? baseBranch : (recommendedBase ?? '')
  const effectiveBaseParam = !reuse && baseEdited ? baseBranch.trim() || undefined : undefined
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
  }, [ticketId, mode, baseBranch, baseEdited, branchName, effectiveBaseParam, effectiveBranchParam, reuse, fetching, previewRefreshKey])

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
    if (nextValue === displayedBaseBranch) {
      return
    }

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
    const nextModel = nextEntry ? resolveEffectiveModel(nextEntry, '') : undefined
    const nextEffort = defaultEffortForModel(nextModel)
    setCodeChoice({ model: '', effort: nextEffort })

    if (!review) {
      const reviewEntry = reviewProviders.find((p) => p.kind === nextKind) ?? nextEntry
      const reviewDefaultModel = reviewEntry ? resolveEffectiveModel(reviewEntry, '') : undefined
      setReviewChoice({ model: '', effort: defaultEffortForModel(reviewDefaultModel) })
    }
  }

  const handleReviewProviderChange = (nextKind: ProviderKind) => {
    userPickedReviewRef.current = true
    setReview(nextKind)
    setReviewProfileId(null)

    const nextEntry = reviewProviders.find((p) => p.kind === nextKind) ?? providers.find((p) => p.kind === nextKind)
    const nextModel = nextEntry ? resolveEffectiveModel(nextEntry, '') : undefined
    setReviewChoice({ model: '', effort: defaultEffortForModel(nextModel) })
  }

  const codeProviderEntry = providers.find((p) => p.kind === code)
  const effectiveReviewKind = (review || code) as ProviderKind | ''
  const reviewProviderEntry =
    reviewProviders.find((p) => p.kind === effectiveReviewKind) ?? providers.find((p) => p.kind === effectiveReviewKind)

  const resolvedCodeModel = resolveEffectiveModel(codeProviderEntry, codeChoice.model)
  const resolvedReviewModel = resolveEffectiveModel(reviewProviderEntry, reviewChoice.model)
  const resolvedCodeEffort = resolveEffortForModel(resolvedCodeModel, codeChoice.effort)
  const resolvedReviewEffort = resolveEffortForModel(resolvedReviewModel, reviewChoice.effort)

  const skipped = targetColumn ? stepsBetween('backlog', targetColumn) : []

  const approvalLevels = code ? supportedApprovalModesFor(code, approvals).filter((level) => level !== 'readOnly') : []
  const approvalLevel = startApprovalLevel(code, pickedLevel, approvals, approvalLevels)
  const canStart = Boolean(code && preview && problems.length === 0 && !fetching && !busy && refreshingKind === null)

  const submit = (e: FormEvent) => {
    e.preventDefault()
    if (!canStart) {
      return
    }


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
    if (!code || !preview || !canStart) {
      return
    }

    const launchLiveTerminal = openTerminal && canOpenInteractiveTerminal
    const submittedBase = preview.unborn || reuse ? undefined : (effectiveBaseParam ?? preview.baseBranch ?? undefined)

    void onStart({
      workspaceMode: mode,
      baseBranch: submittedBase,
      branchName: effectiveBranchParam,
      reuseExisting: reuse,
      codeProvider: code,
      codeProfileId: codeProfileId ?? undefined,
      reviewProvider: review || undefined,
      reviewProfileId: review ? (reviewProfileId ?? undefined) : undefined,
      codeModel: resolvedCodeModel?.id,
      codeEffort: resolvedCodeEffort || undefined,
      reviewModel: resolvedReviewModel?.id,
      reviewEffort: resolvedReviewEffort || undefined,
      openTerminal: launchLiveTerminal ? true : undefined,
      permissionMode: canOpenInteractiveTerminal && approvalLevel ? terminalPermissionFor(code, approvalLevel) : undefined,
      approvalMode: approvalLevel ?? undefined,
      targetColumn: launchLiveTerminal || skipped.length > 0 ? (targetColumn ?? 'explain') : undefined,
      skip: skipped.length > 0 ? true : undefined,
      team,
    })
  }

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
    } else if (resolvedCodeModel) {
      parts.push(formatModelName(resolvedCodeModel))
    }

    return parts.join(' · ')
  })()

  const submitLabel =
    targetColumn && targetColumn !== 'explain' ? `Start ${columnLabel(targetColumn)}` : 'Start Explain'

  const fields = (
    <>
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
            placeholder={preview?.unborn ? 'No commits yet' : undefined}
            onChange={handleBaseBranchChange}
            onFetch={fetchBranches}
          />
        )}
        {preview?.unborn && (
          <p className="text-meta text-muted-foreground">This branch starts without a base. Your first commit will establish its history.</p>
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

      <label className="flex items-center gap-2 rounded-card border border-border bg-surface px-3 py-2.5 text-ui font-medium text-foreground">
        <input
          type="checkbox"
          checked={openTerminal && canOpenInteractiveTerminal}
          disabled={busy || !canOpenInteractiveTerminal}
          onChange={(e) => setOpenTerminal(e.target.checked)}
        />
        <Terminal aria-hidden="true" className="size-4 shrink-0 text-muted-foreground" />
        <span>Open live interactive terminal</span>
      </label>

      <Disclosure
        title="Agent & options"
        summary={agentOptionsSummary}
        open={agentOptionsOpen}
        onOpenChange={(next) => {
          userToggledAgentOptionsRef.current = true
          setAgentOptionsOpen(next)
        }}
        className="@container bg-card"
      >
        <div className="flex flex-col gap-4">
          <div className="grid grid-cols-1 items-start gap-3 @[660px]:grid-cols-2">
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

          {modelRefreshError && <p role="alert" className="text-meta text-danger">{modelRefreshError}</p>}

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
            <VerificationSummary disabled={busy} onConfigure={setVerificationSettings} />
          </div>

          {approvalLevel && (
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
                        className="h-9 w-full rounded-control border border-field bg-card px-3 text-ui text-foreground disabled:opacity-50"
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
    </>
  )

  const formContent = (
    <form onSubmit={submit} aria-label="Start ticket" className="flex min-h-0 flex-col text-ui">
      <div className={`flex flex-col gap-3 ${embedded ? 'min-h-0 overflow-y-auto px-5 py-4' : ''}`}>
        {fields}
      </div>
      <FullAccessConfirmDialog
        open={confirmingAccess}
        busy={savingAccess}
        onCancel={declineFullAccess}
        onConfirm={() => void enableFullAccess()}
      />

      <div className={`flex shrink-0 items-center justify-end gap-2 ${embedded ? 'border-t border-border px-5 py-3' : 'mt-3'}`}>
        {onCancel && (
          <Button variant="ghost" disabled={busy} onClick={onCancel}>
            Cancel
          </Button>
        )}
        <Button variant="primary" type="submit" disabled={!canStart}>
          {busy ? <Loader2 aria-hidden="true" className="size-4 animate-spin motion-reduce:animate-none" /> : <Play aria-hidden="true" className="size-4" />}
          {submitLabel}
        </Button>
      </div>
    </form>
  )

  const verificationDialog = verificationSettings && (
    <VerificationSettingsDialog
      kind={verificationSettings}
      projectId={projectId}
      automaticFormal={formalState.formal?.automatic ?? null}
      formalError={formalState.error}
      onChangeAutomaticFormal={(next) => void formalState.setAutomatic(next)}
      onClose={() => setVerificationSettings(null)}
    />
  )

  if (embedded) {
    return (
      <>
        {formContent}
        {verificationDialog}
      </>
    )
  }

  return (
    <Card as="div" padding="md">
      {formContent}
      {verificationDialog}
    </Card>
  )
}
