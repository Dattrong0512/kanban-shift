import {
  isProviderReady,
  listAdditionalProviders,
  listProviders,
  type ProviderKind,
  type ProviderModel,
} from '../providers/providerApi'
import { filterVisibleModels, type ModelChoice } from '../providers/ModelEffortPicker'
import type { AgentChoice, StepTeam, Team } from './workflowApi'

export interface ProviderOption {
  kind: ProviderKind
  displayName: string
  models: ProviderModel[]
  modelsUnavailableReason?: string | null
  modelNotice?: string | null
  needsSignIn?: boolean
}

export const MAX_WORKERS = 10
export const DEFAULT_MAX_WORKERS = 2

const EFFORT_ORDER = ['minimal', 'low', 'medium', 'high', 'xhigh', 'max', 'ultra', 'persistent'] as const

const EFFORT_LABELS: Record<string, string> = {
  minimal: 'Minimal',
  low: 'Low',
  medium: 'Medium',
  high: 'High',
  xhigh: 'Extra High',
  max: 'Max',
  ultra: 'Ultra',
  persistent: 'Persistent',
}

export function formatReasoningLabel(effort: string): string {
  return EFFORT_LABELS[effort] ?? effort
}

export function createDefaultStepTeam(): StepTeam {
  return {
    mode: 'single',
    selection: 'auto',
    maxWorkers: DEFAULT_MAX_WORKERS,
    workers: [],
  }
}

export function createDefaultTeam(): Team {
  return {
    implementation: createDefaultStepTeam(),
    codeReview: createDefaultStepTeam(),
  }
}

export function normalizeStepTeam(step: Partial<StepTeam> | null | undefined): StepTeam {
  const mode = step?.mode === 'multi' ? 'multi' : 'single'
  const selection = step?.selection === 'manual' ? 'manual' : 'auto'
  const rawMax = typeof step?.maxWorkers === 'number' && Number.isFinite(step.maxWorkers) ? Math.round(step.maxWorkers) : DEFAULT_MAX_WORKERS
  const maxWorkers = Math.max(1, Math.min(MAX_WORKERS, rawMax))
  const workers = Array.isArray(step?.workers)
    ? step.workers
        .filter((w): w is AgentChoice => Boolean(w && typeof w === 'object' && typeof w.provider === 'string'))
        .slice(0, MAX_WORKERS)
        .map((w) => ({
          provider: w.provider,
          profileId: w.profileId ?? null,
          model: w.model ?? null,
          effort: w.effort ?? null,
        }))
    : []

  return { mode, selection, maxWorkers, workers }
}

export function normalizeTeam(team: Partial<Team> | null | undefined): Team {
  return {
    implementation: normalizeStepTeam(team?.implementation),
    codeReview: normalizeStepTeam(team?.codeReview),
  }
}

/** Resolves the active model: the selected ID when visible, else the provider's default model, else the first visible model. */
export function resolveEffectiveModel(entry: ProviderOption | undefined, modelId: string | null | undefined): ProviderModel | undefined {
  const models = entry?.models ?? []
  const visible = filterVisibleModels(models, entry?.kind)
  const pool = visible.length > 0 ? visible : models
  return (modelId ? pool.find((m) => m.id === modelId) ?? pool.find((m) => m.resolvedId === modelId) : undefined)
    ?? pool.find((m) => m.isDefault) ?? pool[0]
}

/** Returns only the reasoning efforts listed by the chosen model, in canonical order while preserving any extra values such as `max`. */
export function effortsForModel(model: ProviderModel | undefined): string[] {
  const raw = model?.efforts

  if (!Array.isArray(raw) || raw.length === 0) {
    return []
  }

  const seen = new Set<string>()
  const unique: string[] = []

  for (const item of raw) {
    if (typeof item === 'string' && item.trim().length > 0 && !seen.has(item)) {
      seen.add(item)
      unique.push(item)
    }
  }

  unique.sort((a, b) => {
    const ai = EFFORT_ORDER.indexOf(a as (typeof EFFORT_ORDER)[number])
    const bi = EFFORT_ORDER.indexOf(b as (typeof EFFORT_ORDER)[number])

    if (ai >= 0 && bi >= 0) {
      return ai - bi
    }

    if (ai >= 0) {
      return -1
    }

    if (bi >= 0) {
      return 1
    }

    return 0
  })

  return unique
}

/** Preselects `medium` when supported, else the model's default effort, else its first supported effort, else `''`. */
export function defaultEffortForModel(model: ProviderModel | undefined): string {
  const efforts = effortsForModel(model)

  if (efforts.length === 0) {
    return ''
  }

  if (efforts.includes('medium')) {
    return 'medium'
  }

  if (model?.defaultEffort && efforts.includes(model.defaultEffort)) {
    return model.defaultEffort
  }

  return efforts[0] ?? ''
}

export function resolveEffortForModel(model: ProviderModel | undefined, current: string | null | undefined): string {
  const efforts = effortsForModel(model)

  if (efforts.length === 0) {
    return ''
  }

  if (current && efforts.includes(current)) {
    return current
  }

  return defaultEffortForModel(model)
}

/** A saved model and effort as the pickers show them. A model that the provider no longer lists becomes its default. */
export function savedChoice(entry: ProviderOption | undefined, model?: string | null, effort?: string | null): ModelChoice {
  const models = filterVisibleModels(entry?.models ?? [], entry?.kind)
  const known = models.find((m) => m.id === model || (model && m.resolvedId === model))?.id ?? ''
  return { model: known, effort: resolveEffortForModel(resolveEffectiveModel(entry, known), effort) }
}

export function createDefaultWorker(providers: readonly ProviderOption[], preferred?: Partial<AgentChoice> | null): AgentChoice {
  const ready = providers.filter((p) => !p.needsSignIn)
  const pool = ready.length > 0 ? ready : providers
  const chosenProvider =
    (preferred?.provider ? pool.find((p) => p.kind === preferred.provider) : undefined) ??
    pool[0]
  const providerKind: ProviderKind = chosenProvider?.kind ?? preferred?.provider ?? 'claudeCode'
  const effectiveModel = chosenProvider ? resolveEffectiveModel(chosenProvider, preferred?.model) : undefined
  const effort = resolveEffortForModel(effectiveModel, preferred?.effort)

  return {
    provider: providerKind,
    profileId: preferred?.profileId ?? null,
    model: effectiveModel?.id ?? (preferred?.model || null),
    effort: effort || null,
  }
}

/** Footer summary label including the Lead: e.g. "1 code agent", "Up to 3 code agents", "1 reviewer", "Up to 3 reviewers". */
export function agentCountSummary(step: StepTeam, role: 'code' | 'review'): string {
  if (step.mode !== 'multi') {
    return role === 'code' ? '1 code agent' : '1 reviewer'
  }

  const workerCount = step.selection === 'manual' ? step.workers.length : step.maxWorkers
  const total = 1 + workerCount

  if (total <= 1) {
    return role === 'code' ? '1 code agent' : '1 reviewer'
  }

  return role === 'code' ? `Up to ${total} code agents` : `Up to ${total} reviewers`
}

/** Loads installed primary and ready additional providers split by write (implementation) and read-only (review) roles. */
export async function loadTeamProviders(): Promise<{
  codeProviders: ProviderOption[]
  reviewProviders: ProviderOption[]
}> {
  const [primary, additional] = await Promise.all([
    listProviders().catch(() => []),
    listAdditionalProviders().catch(() => []),
  ])

  const installed: ProviderOption[] = (Array.isArray(primary) ? primary : [])
    .filter((p) => p.installed)
    .map((p) => ({
      kind: p.kind,
      displayName: p.displayName,
      needsSignIn: !isProviderReady(p),
      models: Array.isArray(p.models) ? p.models : [],
      modelNotice: p.modelNotice ?? null,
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

  return {
    codeProviders: [...installed, ...writeAdditional],
    reviewProviders: [...installed, ...reviewAdditional],
  }
}
