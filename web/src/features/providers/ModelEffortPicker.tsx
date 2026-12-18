import type { ProviderModel } from '../../lib/providers'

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

/** Filters out redundant synthetic "default" entries reported by CLIs. */
export function filterVisibleModels(models: readonly ProviderModel[]): ProviderModel[] {
  return models.filter((m) => !isSyntheticDefaultModel(m))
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
export function effectiveModel(models: readonly ProviderModel[], choice: ModelChoice): ProviderModel | undefined {
  const visible = filterVisibleModels(models)
  const pool = visible.length > 0 ? visible : models
  return pool.find((m) => m.id === choice.model) ?? pool.find((m) => m.isDefault) ?? pool[0]
}

/**
 * Model and reasoning-effort pickers filled from what the CLI itself reports (Settings → Providers → Refresh reloads it).
 * Renders nothing when the CLI reported no models.
 */
export function ModelEffortPicker({
  models,
  value,
  onChange,
  disabled = false,
  idPrefix,
}: {
  models: readonly ProviderModel[]
  value: ModelChoice
  onChange: (next: ModelChoice) => void
  disabled?: boolean
  idPrefix: string
}) {
  const visible = filterVisibleModels(models)

  if (visible.length === 0) {
    return null
  }

  const current = effectiveModel(visible, value)
  const efforts = current?.efforts ?? []
  const defaultModel = visible.find((m) => m.isDefault) ?? visible[0]
  const defaultLabel = formatDefaultModelOption(defaultModel)
  const selectedModel = visible.find((m) => m.id === value.model)
  const selectedModelTitle = selectedModel ? formatModelOptionLabel(selectedModel) : defaultLabel
  const modelSelectClass = 'h-8 max-w-[260px] rounded-pill border border-input bg-surface px-2.5 text-[12px] text-foreground disabled:opacity-50'
  const effortSelectClass = 'h-8 max-w-[180px] rounded-pill border border-input bg-surface px-2.5 text-[12px] text-foreground disabled:opacity-50'

  return (
    <>
      <label htmlFor={`${idPrefix}-model`} className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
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
          <option value="">{defaultLabel}</option>
          {visible.map((m) => (
            <option key={m.id} value={m.id}>
              {formatModelOptionLabel(m)}
            </option>
          ))}
        </select>
      </label>
      {efforts.length > 0 && (
        <label htmlFor={`${idPrefix}-effort`} className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
          <span>Reasoning</span>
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
        </label>
      )}
    </>
  )
}
