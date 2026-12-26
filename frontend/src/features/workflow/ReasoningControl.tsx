import { SegmentedToggle } from './SegmentedToggle'
import { formatReasoningLabel } from './teamState'

interface SegmentedProps {
  label?: string
  ariaLabel?: string
  efforts: readonly string[]
  value: string
  disabled?: boolean
  onChange: (next: string) => void
}

/**
 * Reasoning segmented control for a primary agent.
 * Displays only the efforts supported by the chosen model, or "Default" when the model lists none.
 */
export function ReasoningSegmented({
  label = 'Reasoning',
  ariaLabel = 'Reasoning',
  efforts,
  value,
  disabled = false,
  onChange,
}: SegmentedProps) {
  if (efforts.length === 0) {
    return (
      <div className="flex flex-col gap-1.5">
        <span className="text-meta font-medium text-muted-foreground">{label}</span>
        <div role="radiogroup" aria-label={ariaLabel} className="inline-flex flex-wrap items-center gap-1">
          <button
            type="button"
            role="radio"
            aria-checked={true}
            disabled
            className="h-8 rounded-control bg-muted px-3 text-meta font-semibold text-muted-foreground opacity-80"
          >
            Default
          </button>
        </div>
      </div>
    )
  }

  const effectiveValue = efforts.includes(value) ? value : efforts[0]!
  const options = efforts.map((effort) => ({ value: effort, label: formatReasoningLabel(effort) }))

  return (
    <div className="flex flex-col gap-1.5">
      <span className="text-meta font-medium text-muted-foreground">{label}</span>
      <SegmentedToggle
        label={ariaLabel}
        options={options}
        value={effectiveValue}
        disabled={disabled}
        onChange={onChange}
      />
    </div>
  )
}

interface SelectProps {
  id: string
  ariaLabel?: string
  efforts: readonly string[]
  value: string
  disabled?: boolean
  onChange: (next: string) => void
}

/** Compact reasoning select for manual worker rows. Shows "Default" only when the model lists no efforts. */
export function ReasoningSelect({ id, ariaLabel, efforts, value, disabled = false, onChange }: SelectProps) {
  const effectiveValue = efforts.includes(value) ? value : (efforts[0] ?? '')

  return (
    <div className="flex items-center justify-between gap-2">
      <label htmlFor={id} className="text-meta text-muted-foreground">
        Reasoning
      </label>
      {efforts.length > 0 ? (
        <select
          id={id}
          aria-label={ariaLabel}
          value={effectiveValue}
          disabled={disabled}
          onChange={(e) => onChange(e.target.value)}
          className="h-8 rounded-control border border-input bg-card px-3 text-meta text-foreground disabled:opacity-50"
        >
          {efforts.map((effort) => (
            <option key={effort} value={effort}>
              {formatReasoningLabel(effort)}
            </option>
          ))}
        </select>
      ) : (
        <select
          id={id}
          aria-label={ariaLabel ?? 'Reasoning'}
          value=""
          disabled
          className="h-8 rounded-control border border-input bg-card px-3 text-meta text-muted-foreground opacity-70"
        >
          <option value="">Default</option>
        </select>
      )}
    </div>
  )
}
