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

/** The model a choice runs on: the picked one, else the CLI's default model. */
export function effectiveModel(models: readonly ProviderModel[], choice: ModelChoice): ProviderModel | undefined {
  return models.find((m) => m.id === choice.model) ?? models.find((m) => m.isDefault) ?? models[0]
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
  if (models.length === 0) {
    return null
  }

  const current = effectiveModel(models, value)
  const efforts = current?.efforts ?? []
  const defaultModel = models.find((m) => m.isDefault) ?? models[0]
  const selectClass = 'h-8 max-w-[180px] rounded-pill border border-input bg-surface px-2.5 text-[12px] text-foreground disabled:opacity-50'

  return (
    <>
      <label htmlFor={`${idPrefix}-model`} className="flex items-center gap-1.5 text-[12px] text-muted-foreground">
        <span>Model</span>
        <select
          id={`${idPrefix}-model`}
          value={value.model}
          disabled={disabled}
          onChange={(e) => {
            const next = models.find((m) => m.id === e.target.value) ?? defaultModel
            const keepEffort = value.effort !== '' && (next?.efforts ?? []).includes(value.effort)
            onChange({ model: e.target.value, effort: keepEffort ? value.effort : '' })
          }}
          className={selectClass}
        >
          <option value="">Default{defaultModel ? ` (${defaultModel.displayName})` : ''}</option>
          {models.map((m) => (
            <option key={m.id} value={m.id}>
              {m.displayName}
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
            className={selectClass}
          >
            <option value="">Default{current?.defaultEffort ? ` (${effortLabel(current.defaultEffort)})` : ''}</option>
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
