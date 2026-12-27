import { Loader2, RefreshCw } from 'lucide-react'
import type { ProviderKind, ProviderModel } from './providerApi'

/** '' means "the CLI's default" for both fields. */
export interface ModelChoice {
  model: string
  effort: string
}

export const DEFAULT_CHOICE: ModelChoice = { model: '', effort: '' }

const EFFORT_LABEL: Record<string, string> = {
  minimal: 'Minimal',
  low: 'Low',
  medium: 'Medium',
  high: 'High',
  xhigh: 'Extra high',
  max: 'Max',
  ultra: 'Ultra',
  persistent: 'Persistent',
}

export const effortLabel = (effort: string) => EFFORT_LABEL[effort] ?? effort

/** Detects synthetic CLI "default" alias entries that duplicate the picker's own Default option. */
export function isSyntheticDefaultModel(model: ProviderModel): boolean {
  const id = model.id.trim().toLowerCase()
  const name = model.displayName.trim().toLowerCase()

  if (id === 'default') {
    return true
  }

  return name === 'default' || /^default\s*\(/.test(name)
}

/** Include supported earlier Claude and Codex models alongside their current defaults. */
export function filterVisibleModels(models: readonly ProviderModel[], kind?: ProviderKind | ''): ProviderModel[] {
  const includeOlder = kind === 'claudeCode' || kind === 'codex'
  return models.filter((m) => (includeOlder || !m.older) && !isSyntheticDefaultModel(m))
}

/** A CLI can report a concrete model ID for a choice the catalog lists under an alias. */
export function findCatalogModel(models: readonly ProviderModel[], id: string | null | undefined): ProviderModel | undefined {
  const normalized = id?.trim().toLowerCase()
  if (!normalized) {
    return undefined
  }

  return models.find((m) => m.id.toLowerCase() === normalized) ?? models.find((m) => m.resolvedId?.toLowerCase() === normalized)
}

/** Formats a concrete model option with its full versioned name and ID when not already included. */
export function formatModelOptionLabel(model: ProviderModel): string {
  const name = model.displayName.trim()
  const id = model.id.trim()

  if (!name) {
    return id
  }

  if (!id || name.toLowerCase().includes(id.toLowerCase())) {
    return name
  }

  return `${name} (${id})`
}

/** The name alone, for narrow pickers. The id belongs into the title. */
export function formatModelName(model: ProviderModel): string {
  return model.displayName.replace(/\s*\([a-z0-9.:[\]-]*\d[a-z0-9.:[\]-]*\)$/, '').trim() || model.id
}

/** Formats the picker's Default option cleanly without ever doubling "Default". */
export function formatDefaultModelOption(defaultModel: ProviderModel | undefined): string {
  if (!defaultModel) {
    return 'Default'
  }

  const label = formatModelOptionLabel(defaultModel).replace(/^default\s*(?:·|:|-)\s*/i, '').trim()

  if (!label || label.toLowerCase() === 'default' || /^default\s*\(/i.test(label)) {
    return 'Default'
  }

  return `Default · ${label}`
}

/** The model a choice runs on: the picked one, else the CLI's default model. */
export function effectiveModel(models: readonly ProviderModel[], choice: ModelChoice, kind?: ProviderKind | ''): ProviderModel | undefined {
  const visible = filterVisibleModels(models, kind)
  const pool = visible.length > 0 ? visible : models
  return findCatalogModel(pool, choice.model) ?? pool.find((m) => m.isDefault) ?? pool[0]
}

const GEMINI_THINKING_TOOLTIP =
  'Thinking for Gemini CLI is configured in Gemini CLI settings via modelConfigs.customOverrides (thinkingLevel).'

/**
 * Model and reasoning-effort pickers filled from what the CLI itself reports.
 * Never vanishes silently: shows "Models unavailable" with an inline Refresh action when empty,
 * and a disabled reasoning control when a model has no adjustable effort levels.
 */
export function ModelEffortPicker({
  models,
  value,
  onChange,
  disabled = false,
  idPrefix,
  providerKind,
  unavailableReason,
  refreshing = false,
  onRefresh,
}: {
  models: readonly ProviderModel[]
  value: ModelChoice
  onChange: (next: ModelChoice) => void
  disabled?: boolean
  idPrefix: string
  providerKind?: ProviderKind | ''
  unavailableReason?: string | null
  refreshing?: boolean
  onRefresh?: () => void
}) {
  const visible = filterVisibleModels(models, providerKind)
  const modelSelectClass = 'h-8 min-w-0 max-w-full rounded-control border border-field bg-surface px-2.5 text-meta text-foreground disabled:opacity-50'
  const effortSelectClass = 'h-8 min-w-0 max-w-full rounded-control border border-field bg-surface px-2.5 text-meta text-foreground disabled:opacity-60'

  if (visible.length === 0) {
    return (
      <div className="flex flex-wrap items-center gap-2 text-meta text-muted-foreground" title={unavailableReason ?? undefined}>
        <span>Models unavailable</span>
        {unavailableReason && <span>{unavailableReason}</span>}
        <button
          type="button"
          disabled={disabled || refreshing || !onRefresh}
          onClick={() => onRefresh?.()}
          className="inline-flex h-7 cursor-pointer items-center gap-1 rounded-control border border-border bg-surface px-2.5 text-meta font-medium text-foreground transition-colors duration-150 hover:bg-muted disabled:cursor-not-allowed disabled:opacity-50"
        >
          {refreshing ? (
            <Loader2 aria-hidden="true" className="size-3 animate-spin motion-reduce:animate-none" />
          ) : (
            <RefreshCw aria-hidden="true" className="size-3" />
          )}
          <span>{refreshing ? 'Refreshing…' : 'Refresh'}</span>
        </button>
      </div>
    )
  }

  const current = effectiveModel(visible, value, providerKind)
  const efforts = current?.efforts ?? []
  const defaultModel = visible.find((m) => m.isDefault) ?? visible[0]
  const defaultLabel = formatDefaultModelOption(defaultModel)
  const selectedModel = visible.find((m) => m.id === value.model)
  const selectedLabel = selectedModel ? formatModelOptionLabel(selectedModel) : defaultLabel
  const activeDescription = (selectedModel ?? current)?.description?.trim()
  const selectedModelTitle = activeDescription ? `${selectedLabel} — ${activeDescription}` : selectedLabel
  const isGemini = providerKind === 'geminiCli'
  const disabledEffortText = isGemini ? 'Set by Gemini CLI' : 'Not adjustable for this model'
  const disabledEffortTitle = isGemini ? GEMINI_THINKING_TOOLTIP : 'This model does not accept a reasoning effort override.'

  return (
    <>
      <label htmlFor={`${idPrefix}-model`} className="flex min-w-0 max-w-full items-center gap-1.5 text-meta text-muted-foreground">
        <span>Model</span>
        <select
          id={`${idPrefix}-model`}
          value={selectedModel ? value.model : ''}
          title={selectedModelTitle}
          disabled={disabled}
          onChange={(e) => {
            const next = visible.find((m) => m.id === e.target.value) ?? defaultModel
            const keepEffort = value.effort !== '' && (next?.efforts ?? []).includes(value.effort)
            onChange({ model: e.target.value, effort: keepEffort ? value.effort : '' })
          }}
          className={modelSelectClass}
        >
          <option value="" title={defaultModel?.description ?? undefined}>
            {defaultLabel}
          </option>
          {visible.map((m) => (
            <option key={m.id} value={m.id} title={m.description ?? undefined}>
              {formatModelOptionLabel(m)}
            </option>
          ))}
        </select>
      </label>
      <label htmlFor={`${idPrefix}-effort`} className="flex min-w-0 max-w-full items-center gap-1.5 text-meta text-muted-foreground">
        <span>Reasoning</span>
        {efforts.length > 0 ? (
          <select
            id={`${idPrefix}-effort`}
            value={value.effort}
            disabled={disabled}
            onChange={(e) => onChange({ ...value, effort: e.target.value })}
            className={effortSelectClass}
          >
            <option value="">Default{current?.defaultEffort ? ` · ${effortLabel(current.defaultEffort)}` : ''}</option>
            {efforts.map((effort) => (
              <option key={effort} value={effort}>
                {effortLabel(effort)}
              </option>
            ))}
          </select>
        ) : (
          <select
            id={`${idPrefix}-effort`}
            value=""
            disabled
            title={disabledEffortTitle}
            aria-label="Reasoning"
            className={effortSelectClass}
          >
            <option value="">{disabledEffortText}</option>
          </select>
        )}
      </label>
    </>
  )
}
